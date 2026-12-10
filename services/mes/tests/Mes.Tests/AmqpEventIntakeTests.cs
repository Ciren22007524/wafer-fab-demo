using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mes.Api;
using RabbitMQ.Client;

namespace Mes.Tests;

/// <summary>
/// 需要載入 infra/rabbitmq/definitions.json 的 RabbitMQ（127.0.0.1:5672，或環境變數 FAB_AMQP_HOST）；連不上就略過。
/// 啟動方式見 infra/rabbitmq/README.md。測試會清空 mes.eap-events，不要對正在跑的模擬廠執行。
/// </summary>
public sealed class AmqpFactAttribute : FactAttribute
{
    public static readonly string Host = Environment.GetEnvironmentVariable("FAB_AMQP_HOST") ?? "127.0.0.1";
    private static readonly Lazy<bool> Reachable = new(() =>
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(Host, 5672).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    });

    public AmqpFactAttribute()
    {
        if (!Reachable.Value)
            Skip = $"RabbitMQ not reachable at {Host}:5672";
    }

    /// <summary>展示用帳號：密碼是 {帳號}-demo-password（infra/rabbitmq/build_definitions.py）。</summary>
    public static string Url(string user) => $"amqp://{user}:{user}-demo-password@{Host}:5672/%2Ffab";
}

public sealed class AmqpEventIntakeTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly LotService lots;
    private readonly List<string> logged = [];

    public AmqpEventIntakeTests()
    {
        lots = database.Open();
        lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
    }

    public void Dispose() => database.Dispose();

    private void Log(string name, Dictionary<string, object?> _)
    {
        lock (logged)
            logged.Add(name);
    }

    [Fact]
    public void Routing_key_maps_to_the_mqtt_topic()
    {
        Assert.Equal("fab/etch/ETCH-DEMO-01/events", AmqpEventIntake.TopicFor("eap.etch.ETCH-DEMO-01"));
        Assert.Null(AmqpEventIntake.TopicFor("fdc.etch.ETCH-DEMO-01"));
        Assert.Null(AmqpEventIntake.TopicFor("eap.etch"));
        Assert.Null(AmqpEventIntake.TopicFor("eap..ETCH-DEMO-01"));
    }

    [Fact]
    public void Attempts_reads_either_header()
    {
        Assert.Equal(0, AmqpEventIntake.Attempts(null));
        Assert.Equal(3, AmqpEventIntake.Attempts(new Dictionary<string, object?> { ["x-acquired-count"] = 3L }));
        Assert.Equal(2, AmqpEventIntake.Attempts(new Dictionary<string, object?> { ["x-acquired-count"] = 1, ["x-delivery-count"] = 2L }));
    }

    [AmqpFact]
    public async Task Applies_eap_events_from_rabbitmq_including_ones_sent_while_offline()
    {
        var factory = new ConnectionFactory { Uri = new Uri(AmqpFactAttribute.Url("fab-admin")) };
        await using (var admin = await factory.CreateConnectionAsync(CancellationToken.None))
        await using (var channel = await admin.CreateChannelAsync(new CreateChannelOptions(false, false, null, null), CancellationToken.None))
            await channel.QueuePurgeAsync("mes.eap-events", CancellationToken.None);

        // MES 還沒啟動時 EAP 發的事件：留在 mes.eap-events，MES 上線後補收
        var eap = new ConnectionFactory { Uri = new Uri(AmqpFactAttribute.Url("eap")) };
        await using var publisher = await eap.CreateConnectionAsync(CancellationToken.None);
        await using var events = await publisher.CreateChannelAsync(new CreateChannelOptions(true, true, null, null), CancellationToken.None);
        var payload = JsonSerializer.Serialize(new
        {
            eventId = $"e-{Guid.NewGuid():N}", epoch = "e", seq = 1, equipmentId = "ETCH-DEMO-01", kind = "PROCESS_STARTED",
            lotId = "LOT-0001", ppid = "ET-DEMO-A",
        });
        var properties = new BasicProperties { ContentType = "application/json", DeliveryMode = DeliveryModes.Persistent, UserId = "eap" };
        await events.BasicPublishAsync("fab.events", "eap.etch.ETCH-DEMO-01", false, properties, Encoding.UTF8.GetBytes(payload), CancellationToken.None);
        // 格式錯誤的訊息：記錄後 ack，不重送
        await events.BasicPublishAsync("fab.events", "eap.etch.ETCH-DEMO-01", false, properties, Encoding.UTF8.GetBytes("{oops"), CancellationToken.None);

        var intake = new AmqpEventIntake(new EventIntake(lots, "", 0, Log), new Uri(AmqpFactAttribute.Url("mes")), Log);
        using var stop = new CancellationTokenSource();
        var running = intake.RunAsync(stop.Token);
        try
        {
            await Until(() => lots.GetLot("LOT-0001")!.State == LotState.Running);
            Assert.Equal(1, intake.Applied);
            await Until(() => logged.Contains("mes.bad_message"));
            Assert.True(intake.Connected);
            Assert.Contains("mes.amqp_connected", logged);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException();
            await Task.Delay(25);
        }
    }
}
