using System.Net.Sockets;
using System.Text.Json;
using Eap.Contracts;
using Eap.Host;
using RabbitMQ.Client;

namespace Eap.Tests;

/// <summary>
/// 需要載入 infra/rabbitmq/definitions.json 的 RabbitMQ（127.0.0.1:5672，或環境變數 FAB_AMQP_HOST）；連不上就略過。
/// 啟動方式見 infra/rabbitmq/README.md。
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

public sealed class AmqpEventSinkTests
{
    private static async Task<List<BasicGetResult>> DrainAsync(IChannel channel, string queue, Func<List<BasicGetResult>, bool> done)
    {
        var got = new List<BasicGetResult>();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!done(got) && DateTime.UtcNow < deadline)
        {
            if (await channel.BasicGetAsync(queue, true, CancellationToken.None) is { } message)
                got.Add(message);
            else
                await Task.Delay(50);
        }
        return got;
    }

    private static string? State(BasicGetResult message) =>
        JsonDocument.Parse(message.Body).RootElement.GetProperty("state").GetString();

    [AmqpFact]
    public async Task Publishes_events_and_heartbeats_to_rabbitmq()
    {
        var factory = new ConnectionFactory { Uri = new Uri(AmqpFactAttribute.Url("fab-admin")) };
        await using var connection = await factory.CreateConnectionAsync(CancellationToken.None);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, null, null), CancellationToken.None);
        // 只給這個測試看的 queue：EAP 的事件與心跳各綁一份
        var queue = (await channel.QueueDeclareAsync("", false, true, true, null, false, CancellationToken.None)).QueueName;
        await channel.QueueBindAsync(queue, AmqpEventSink.EventsExchange, "eap.etch.ETCH-DEMO-01", null, false, CancellationToken.None);
        await channel.QueueBindAsync(queue, AmqpEventSink.StatusExchange, "eap.ETCH-DEMO-01", null, false, CancellationToken.None);

        var log = new SecsLog("eap", TextWriter.Null);
        var sink = new AmqpEventSink(new Uri(AmqpFactAttribute.Url("eap")), "ETCH-DEMO-01", "epoch-test", log);
        var eventId = $"test-{Guid.NewGuid():N}";
        sink.Publish(new EapEvent
        {
            EventId = eventId, Epoch = "epoch-test", Seq = 1, EquipmentId = "ETCH-DEMO-01", Kind = EventKind.ProcessStarted,
            ReceivedAt = "2026-12-10T00:00:00.000Z", LotId = "LOT-0001",
        });

        var got = await DrainAsync(channel, queue, list =>
            list.Any(m => m.Exchange == AmqpEventSink.EventsExchange) && list.Any(m => m.Exchange == AmqpEventSink.StatusExchange));
        var published = Assert.Single(got, m => m.Exchange == AmqpEventSink.EventsExchange);
        Assert.Equal("eap.etch.ETCH-DEMO-01", published.RoutingKey);
        Assert.Equal(eventId, published.BasicProperties.MessageId);
        Assert.Equal(EventKind.ProcessStarted, published.BasicProperties.Type);
        Assert.Equal("eap", published.BasicProperties.UserId);
        Assert.Equal(eventId, JsonDocument.Parse(published.Body).RootElement.GetProperty("eventId").GetString());
        var heartbeat = got.First(m => m.Exchange == AmqpEventSink.StatusExchange);
        Assert.Equal("eap.ETCH-DEMO-01", heartbeat.RoutingKey);
        Assert.Equal("ONLINE", State(heartbeat));

        // 正常結束：發 OFFLINE
        await sink.DisposeAsync();
        var after = await DrainAsync(channel, queue, list => list.Any(m => State(m) == "OFFLINE"));
        Assert.Contains(after, m => m.RoutingKey == "eap.ETCH-DEMO-01" && State(m) == "OFFLINE");
    }

    [Fact]
    public async Task Composite_sink_publishes_to_every_sink()
    {
        var first = new MemorySink();
        var second = new MemorySink();
        await using var sink = new CompositeEventSink(new IEventSink[] { first, second });
        var value = new EapEvent
        {
            EventId = "e1", Epoch = "e", Seq = 1, EquipmentId = "ETCH-DEMO-01", Kind = EventKind.ProcessStarted,
            ReceivedAt = "2026-12-10T00:00:00.000Z",
        };
        sink.Publish(value);
        Assert.Equal(new[] { value }, first.Events);
        Assert.Equal(new[] { value }, second.Events);
    }
}
