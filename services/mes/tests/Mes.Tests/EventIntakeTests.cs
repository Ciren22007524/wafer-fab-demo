using System.Net;
using System.Text.Json;
using Mes.Api;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace Mes.Tests;

public sealed class EventIntakeTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly LotService lots;
    private readonly List<string> logged = [];

    public EventIntakeTests()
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

    private EventIntake Intake(int port = 1883) => new(lots, "127.0.0.1", port, Log, $"mes-test-{port}", new LotSignalIntake(lots, Signals.Sources, Log));

    private static string EapEvent(string id, string kind) =>
        JsonSerializer.Serialize(new { eventId = id, epoch = "e", seq = 1, equipmentId = "ETCH-DEMO-01", kind, lotId = "LOT-0001", ppid = "ET-DEMO-A" });

    [Fact]
    public void Routes_eap_events_and_lot_signals_by_topic()
    {
        var intake = Intake();
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/events", EapEvent("e1", "PROCESS_STARTED")));
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
        Assert.True(intake.Apply("fab/mes/fdc/lot-signal", Signals.Json("f1", "FDC", "FDC_OOC", summary: "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)")));
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal(("FDC_OOC", "FDC", "f1", "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)"), (hold.ReasonCode, hold.Source, hold.RefId, hold.Comment));
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], lots.Outbox().Select(o => o.Command));
    }

    [Fact]
    public void Mqtt_sender_is_the_topic_and_must_match_the_source()
    {
        var intake = Intake();
        intake.Apply("fab/etch/ETCH-DEMO-01/events", EapEvent("e1", "PROCESS_STARTED"));
        // yield 的 topic 送 FDC 的訊號：來源不符
        Assert.False(intake.Apply("fab/mes/yield/lot-signal", Signals.Json("f1", "FDC", "FDC_OOC")));
        Assert.Contains("mes.signal_rejected", logged);
        Assert.Empty(lots.Holds("LOT-0001"));
        // 舊的 FDC／良率／R2R topic 不再處理
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/fdc", Signals.Json("f2", "FDC", "FDC_OOC")));
        Assert.True(intake.Apply("fab/mes/yield/lot-signal", Signals.Json("y1", "YIELD", "YIELD_PATTERN")));
        Assert.False(intake.Apply("fab/mes/yield/lot-signal", Signals.Json("y1", "YIELD", "YIELD_PATTERN"))); // 重送
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal(("YIELD_PATTERN", "YIELD"), (hold.ReasonCode, hold.Source));
    }

    [Fact]
    public void Without_a_signal_intake_lot_signal_topics_are_ignored()
    {
        var intake = new EventIntake(lots, "127.0.0.1", 1883, Log);
        Assert.False(intake.Apply("fab/mes/fdc/lot-signal", Signals.Json("f1", "FDC", "FDC_OOC")));
        Assert.Empty(lots.Holds("LOT-0001"));
    }

    [Fact]
    public void Bad_messages_are_skipped()
    {
        var intake = Intake();
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/events", "{oops"));
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/events", "[1,2]"));
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/events", """{"kind":"PROCESS_STARTED"}"""));
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/status", EapEvent("e1", "PROCESS_STARTED")));
        Assert.Contains("mes.bad_message", logged);
        Assert.Equal(LotState.Waiting, lots.GetLot("LOT-0001")!.State);
    }

    [Fact]
    public async Task Receives_over_mqtt_including_messages_sent_while_offline()
    {
        var port = Ports.Free();
        var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None)
            .WithDefaultEndpointPort(port).WithPersistentSessions().Build());
        await broker.StartAsync();
        try
        {
            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("eap").Build());
            Task Publish(string topic, string payload) => publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());

            var intake = Intake(port);
            using (var stop = new CancellationTokenSource())
            {
                var running = intake.RunAsync(stop.Token);
                await Until(() => intake.Connected);
                await Publish("fab/etch/ETCH-DEMO-01/events", EapEvent("e1", "PROCESS_STARTED"));
                await Until(() => lots.GetLot("LOT-0001")!.State == LotState.Running);
                await stop.CancelAsync();
                await running;
            }

            // MES 停機期間發布的 FDC 批次訊號：重新連線後由 broker 補送（persistent session）
            await Publish("fab/mes/fdc/lot-signal", Signals.Json("f1", "FDC", "FDC_OOC"));
            var again = Intake(port);
            using var stop2 = new CancellationTokenSource();
            var running2 = again.RunAsync(stop2.Token);
            await Until(() => lots.Holds("LOT-0001").Count == 1);
            await stop2.CancelAsync();
            await running2;
            Assert.Contains("mes.mqtt_connected", logged);
        }
        finally
        {
            await broker.StopAsync();
            broker.Dispose();
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException();
            await Task.Delay(25);
        }
    }
}
