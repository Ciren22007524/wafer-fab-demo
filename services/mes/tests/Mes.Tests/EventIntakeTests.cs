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

    private EventIntake Intake(int port = 1883) => new(lots, "127.0.0.1", port, (name, _) => { lock (logged) logged.Add(name); }, $"mes-test-{port}");

    private static string EapEvent(string id, string kind) =>
        JsonSerializer.Serialize(new { eventId = id, epoch = "e", seq = 1, equipmentId = "ETCH-DEMO-01", kind, lotId = "LOT-0001", ppid = "ET-DEMO-A" });

    private static string FdcEvent(string id, string? action) => JsonSerializer.Serialize(new
    {
        fdcEventId = id, kind = "FDC_ALARM", severity = "ALARM", equipmentId = "ETCH-DEMO-01", chamber = "PM1", ppid = "ET-DEMO-A",
        lotId = "LOT-0001", waferId = "LOT-0001-02", parameter = "chamberPressure", value = 45.0, unit = "mTorr",
        rules = new[] { new { rule = "BEYOND_3_SIGMA", description = "…" } },
        limits = new { center = 30.4, sigma = 0.1, ucl = 30.7, lcl = 30.1 }, action,
    });

    [Fact]
    public void Routes_eap_and_fdc_messages_by_topic()
    {
        var intake = Intake();
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/events", EapEvent("e1", "PROCESS_STARTED")));
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/fdc", FdcEvent("f1", "HOLD_LOT")));
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal("PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)", hold.Comment);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], lots.Outbox().Select(o => o.Command));
    }

    [Fact]
    public void Yield_alarm_places_a_yield_pattern_hold()
    {
        var intake = Intake();
        intake.Apply("fab/etch/ETCH-DEMO-01/events", EapEvent("e1", "PROCESS_STARTED"));
        var alarm = JsonSerializer.Serialize(new
        {
            yieldEventId = "y1", kind = "YIELD_ALARM", severity = "ALARM", equipmentId = "ETCH-DEMO-01", chamber = "PM2",
            lotId = "LOT-0001", waferId = "LOT-0001-06", pattern = "Edge-Ring", confidence = 0.912, defectDies = 140,
            window = new { size = 5, seen = 5, hits = 3, minHits = 3, wafers = new[] { "LOT-0001-02", "LOT-0001-04", "LOT-0001-06" } },
            action = "HOLD_LOT",
        });
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/yield", alarm));
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/yield", alarm)); // 重送
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal(("YIELD_PATTERN", "YIELD", "LOT-0001-06"), (hold.ReasonCode, hold.Source, hold.WaferId));
        Assert.Equal("PM2 Edge-Ring 3/5 wafers (LOT-0001-02,LOT-0001-04,LOT-0001-06) confidence 0.91", hold.Comment);
        // fdcEventId 走 yield topic 不算數：每個 topic 只認自己的 ID 欄位。
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/yield", FdcEvent("f1", "HOLD_LOT")));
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

            // MES 停機期間發布的 FDC hold：重新連線後由 broker 補送（persistent session）
            await Publish("fab/etch/ETCH-DEMO-01/fdc", FdcEvent("f1", "HOLD_LOT"));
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
