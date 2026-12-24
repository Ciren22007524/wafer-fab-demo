using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Eap.Tests;

/// <summary>模擬機台 ⇄ HSMS ⇄ EAP → RabbitMQ→ 訂閱端。</summary>
public sealed class AmqpHsmsIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly int hsmsPort = FreePort();
    private readonly SecsLog eapLog = new("eap", TextWriter.Null, capture: true);
    private readonly SecsLog equipmentLog = new("equipment", TextWriter.Null);
    private readonly CancellationTokenSource stopping = new();
    private const string Tool = "ETCH-DEMO-02";
    private readonly ConcurrentQueue<(string Exchange, string Payload)> received = new();
    private IConnection connection = null!;
    private IChannel subscriber = null!;
    private EquipmentServer equipment = null!;
    private AmqpEventSink sink = null!;
    private EventSequencer sequencer = null!;
    private Task running = Task.CompletedTask;

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var value = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return value;
    }

    public async Task InitializeAsync()
    {
        var factory = new ConnectionFactory { Uri = new Uri(AmqpFactAttribute.Url("fab-admin")) };
        connection = await factory.CreateConnectionAsync();
        subscriber = await connection.CreateChannelAsync();
        var queue = (await subscriber.QueueDeclareAsync("", false, true, true)).QueueName;
        await subscriber.QueueBindAsync(queue, AmqpEventSink.EventsExchange, $"eap.etch.{Tool}");
        await subscriber.QueueBindAsync(queue, AmqpEventSink.StatusExchange, $"eap.{Tool}");
        var consumer = new AsyncEventingBasicConsumer(subscriber);
        consumer.ReceivedAsync += (_, message) =>
        {
            received.Enqueue((message.Exchange, System.Text.Encoding.UTF8.GetString(message.Body.Span)));
            return Task.CompletedTask;
        };
        await subscriber.BasicConsumeAsync(queue, true, consumer);

        equipment = new EquipmentServer(hsmsPort, equipmentLog, "127.0.0.1", tick: TimeSpan.FromMilliseconds(50));
        equipment.Start();
        sequencer = new EventSequencer();
        sink = new AmqpEventSink(new Uri(AmqpFactAttribute.Url("eap")), Tool, sequencer.Epoch, eapLog);
        var link = new EquipmentLink(new EapOptions
        {
            EquipmentHost = "127.0.0.1", EquipmentPort = hsmsPort, EquipmentId = Tool, HeartbeatInterval = TimeSpan.FromMilliseconds(200),
            ReconnectInitial = TimeSpan.FromMilliseconds(100), ReconnectMax = TimeSpan.FromMilliseconds(400),
        }, eapLog, sink, sequencer);
        running = Task.Run(() => link.RunAsync(stopping.Token));
        await link.WaitOnlineAsync().WaitAsync(Wait);
    }

    private JsonElement[] Events() => received.Where(m => m.Exchange == AmqpEventSink.EventsExchange)
        .Select(m => JsonDocument.Parse(m.Payload).RootElement).ToArray();

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what);
            await Task.Delay(50);
        }
    }

    [AmqpFact]
    public async Task Lot_events_arrive_on_rabbitmq_in_order_with_epoch_and_seq()
    {
        await Until(() => received.Any(m => m.Exchange == AmqpEventSink.StatusExchange), "status published");
        var status = JsonDocument.Parse(received.First(m => m.Exchange == AmqpEventSink.StatusExchange).Payload).RootElement;
        Assert.Equal("ONLINE", status.GetProperty("state").GetString());
        Assert.Equal(sequencer.Epoch, status.GetProperty("epoch").GetString());

        await equipment.StartLotAsync("SIM-AMQP", "ET-DEMO-A");
        await Until(() => Events().Any(e => e.GetProperty("kind").GetString() == EventKind.ProcessCompleted), "lot completed");

        var events = Events();
        Assert.Equal(EventKind.Connection, events[0].GetProperty("kind").GetString());
        Assert.True(events[0].GetProperty("connected").GetBoolean());
        var seqs = events.Select(e => e.GetProperty("seq").GetInt64()).ToArray();
        Assert.Equal(seqs.Order(), seqs);
        Assert.Equal(seqs.Length, seqs.Distinct().Count());
        Assert.All(events, e => Assert.Equal(sequencer.Epoch, e.GetProperty("epoch").GetString()));
        Assert.Equal(events.Length, events.Select(e => e.GetProperty("eventId").GetString()).Distinct().Count());

        var lot = events.Where(e => e.TryGetProperty("lotId", out var id) && id.GetString() == "SIM-AMQP").ToArray();
        Assert.Equal(EventKind.ProcessStarted, lot[0].GetProperty("kind").GetString());
        // 3 片 × 4 次搬送（LP1→TM→PM→TM→LP1）× 離開／到達
        Assert.Equal(12, lot.Count(e => e.GetProperty("kind").GetString() == EventKind.WaferArrived));
        Assert.Equal(12, lot.Count(e => e.GetProperty("kind").GetString() == EventKind.WaferDeparted));
        Assert.Equal(3, lot.Count(e => e.GetProperty("kind").GetString() == EventKind.Measurement));
        var arrived = lot.First(e => e.GetProperty("kind").GetString() == EventKind.WaferArrived);
        Assert.Equal(6, arrived.GetProperty("secs").GetProperty("stream").GetInt32());
        Assert.Equal(Ceid.WaferArrived, arrived.GetProperty("secs").GetProperty("ceid").GetUInt32());
        Assert.Equal(("TM", 1), (arrived.GetProperty("location").GetString(), arrived.GetProperty("slot").GetInt32()));
        Assert.True(arrived.TryGetProperty("equipmentTime", out _));
        await Until(() => Events().Any(e => e.GetProperty("kind").GetString() == EventKind.Heartbeat), "heartbeat published");
    }

    [AmqpFact]
    public async Task Jam_alarm_and_graceful_offline()
    {
        await equipment.StartLotAsync("SIM-JAM", "ET-DEMO-A");
        equipment.Process.Fault = "jam";
        await Until(() => Events().Any(e => e.GetProperty("kind").GetString() == EventKind.AlarmSet), "alarm set");
        var alarm = Events().First(e => e.GetProperty("kind").GetString() == EventKind.AlarmSet);
        Assert.Equal("ROBOT_WAFER_JAM", alarm.GetProperty("alarmText").GetString());
        Assert.Equal(5, alarm.GetProperty("secs").GetProperty("stream").GetInt32());
        equipment.Process.Fault = null;
        await Until(() => Events().Any(e => e.GetProperty("kind").GetString() == EventKind.AlarmClear), "alarm clear");

        await stopping.CancelAsync();
        await running.WaitAsync(Wait);
        await sink.DisposeAsync();
        await Until(() => received.Any(m => m.Exchange == AmqpEventSink.StatusExchange && m.Payload.Contains("OFFLINE")), "OFFLINE status");
        // 停止前的 CONNECTION 斷線事件也有送出。
        Assert.Contains(Events(), e => e.GetProperty("kind").GetString() == EventKind.Connection && !e.GetProperty("connected").GetBoolean());
    }

    public async Task DisposeAsync()
    {
        await stopping.CancelAsync();
        await running.WaitAsync(Wait);
        if (sink is not null)
            await sink.DisposeAsync();
        if (equipment is not null)
            await equipment.DisposeAsync();
        if (subscriber is not null)
            await subscriber.DisposeAsync();
        if (connection is not null)
            await connection.DisposeAsync();
        stopping.Dispose();
    }
}
