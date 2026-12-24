using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Tests;

/// <summary>GEM 動態事件報告、警報設定、加工事件與 EAP 端轉換（不經 socket）。</summary>
public class EventReportTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 30, 1, 2, 3, 450, TimeSpan.Zero);

    private static byte Ack(HandlerResult result) => result.Reply!.SecsItem!.FirstValue<byte>();

    /// <summary>依 EAP 實際送出的順序設定機台。</summary>
    private static EquipmentHandler Configured()
    {
        var handler = new EquipmentHandler(new EquipmentState { Communicating = true, Clock = () => Clock });
        foreach (var message in new[]
        {
            EventReports.DisableAllEvents(), EventReports.DeleteAllReports(), EventReports.DefineReports(),
            EventReports.LinkEvents(), EventReports.EnableAllEvents(), EventReports.EnableAllAlarms(),
        })
            Assert.Equal(Eap.Contracts.Ack.Accepted, Ack(handler.Handle(message, 1, 0)));
        return handler;
    }

    [Fact]
    public void Eap_plan_is_accepted_and_stored_on_the_equipment()
    {
        var state = Configured().State;
        Assert.Equal(EventReports.Reports.Keys.Order(), state.Reports.Keys.Order());
        Assert.Equal(Ceid.All.Order(), state.EnabledEvents.Order());
        Assert.Equal(Alid.Text.Keys.Order(), state.EnabledAlarms.Order());
        Assert.Equal([10u], state.Links[Ceid.WaferArrived]);
    }

    [Fact]
    public void Maintenance_uses_the_connected_equipment_and_preserves_unicode()
    {
        var handler = Configured();
        var translator = new EventTranslator("ETCH-DEMO-02", new EventSequencer("test-epoch"));
        var report = new MaintenanceReport("M-1", "WO-1", "PM2", "2026-11-29T07:30:00+08:00",
            "2026-11-29T08:00:00+08:00", "更換聚焦環", "壓力校驗通過", "聚焦環");
        using var message = handler.EventReport(Ceid.MaintenanceRecorded, new Dictionary<uint, Item>
        {
            [Dvid.MaintenanceRecord] = B(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(report, EapEvent.Json)),
        })!;
        var translated = translator.FromEventReport(message, Clock);
        Assert.Equal(("ETCH-DEMO-02", EventKind.MaintenanceRecorded, "更換聚焦環", "2026-11-29T00:00:00.0000000Z"),
            (translated.EquipmentId, translated.Kind, translated.Maintenance?.Action, translated.Maintenance?.CompletedAt));
        using var malformed = handler.EventReport(Ceid.MaintenanceRecorded, new Dictionary<uint, Item>
        {
            [Dvid.MaintenanceRecord] = B(0xff),
        })!;
        Assert.Throws<FormatException>(() => translator.FromEventReport(malformed, Clock));
        Assert.Null((report with { CompletedAt = "2026-11-29T08:00:00" }).Normalize());
        Assert.Null((report with { CompletedAt = "2026-11-28T08:00:00Z" }).Normalize());
    }

    [Fact]
    public void Report_definition_errors_use_E5_codes()
    {
        var handler = Configured();
        Assert.Equal(3, Ack(handler.Handle(new SecsMessage(2, 33, true) { SecsItem = L(U4(1), L(L(U4(10), L(U4(Svid.LotId))))) }, 2, 0)));
        Assert.Equal(4, Ack(handler.Handle(new SecsMessage(2, 33, true) { SecsItem = L(U4(1), L(L(U4(99), L(U4(9999))))) }, 3, 0)));
        Assert.Equal(2, Ack(handler.Handle(new SecsMessage(2, 33, true) { SecsItem = U4(1) }, 4, 0)));
        Assert.Equal(4, Ack(handler.Handle(new SecsMessage(2, 35, true) { SecsItem = L(U4(1), L(L(U4(999), L(U4(10))))) }, 5, 0)));
        Assert.Equal(3, Ack(handler.Handle(new SecsMessage(2, 35, true) { SecsItem = L(U4(1), L(L(U4(Ceid.WaferArrived), L(U4(10))))) }, 6, 0)));
        Assert.Equal(1, Ack(handler.Handle(new SecsMessage(2, 37, true) { SecsItem = L(Boolean(true), L(U4(999))) }, 7, 0)));

        // 刪除全部報告也會清除連結與啟用，事件就不再送出。
        Assert.Equal(0, Ack(handler.Handle(EventReports.DeleteAllReports(), 8, 0)));
        Assert.Empty(handler.State.Links);
        Assert.Null(handler.EventReport(Ceid.ProcessStarted));
        Assert.Equal(5, Ack(handler.Handle(EventReports.LinkEvents(), 9, 0)));
    }

    [Fact]
    public void Disabled_event_or_alarm_is_not_sent()
    {
        var handler = Configured();
        Assert.NotNull(handler.EventReport(Ceid.ProcessStarted));
        handler.Handle(new SecsMessage(2, 37, true) { SecsItem = L(Boolean(false), L(U4(Ceid.ProcessStarted))) }, 2, 0);
        Assert.Null(handler.EventReport(Ceid.ProcessStarted));
        Assert.NotNull(handler.EventReport(Ceid.ProcessCompleted));

        handler.Handle(new SecsMessage(5, 3, true) { SecsItem = L(B(0x00), U4(Alid.WaferJam)) }, 3, 0);
        Assert.Null(handler.AlarmReport(Alid.WaferJam, true));
        Assert.NotNull(handler.AlarmReport(Alid.ChuckTempSensorFail, true));
    }

    [Fact]
    public void S5F5_lists_alarms_with_current_state()
    {
        var handler = Configured();
        handler.State.ActiveAlarms.Add(Alid.WaferJam);
        var rows = handler.Handle(new SecsMessage(5, 5, true) { SecsItem = U4() }, 2, 0).Reply!.SecsItem!.Items;
        Assert.Equal(2, rows.Length);
        Assert.Equal(0x84, rows[0][0].FirstValue<byte>());
        Assert.Equal(Alid.WaferJam, rows[0][1].FirstValue<uint>());
        Assert.Equal("ROBOT_WAFER_JAM", rows[0][2].GetString());
        Assert.Equal(0x04, rows[1][0].FirstValue<byte>());
    }

    [Fact]
    public void Lot_produces_events_that_the_eap_translates()
    {
        var handler = Configured();
        var process = new EquipmentProcess(handler);
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("test-epoch"));
        var events = new List<EapEvent>();
        void Take(List<SecsMessage> messages)
        {
            foreach (var message in messages)
                events.Add(message.S == 6 ? translator.FromEventReport(message, Clock) : translator.FromAlarm(message, Clock));
        }

        Take(process.StartLot("SIM-UNIT", "ET-DEMO-A", 0));
        Assert.Throws<InvalidOperationException>(() => process.StartLot("SIM-OTHER", "ET-DEMO-A", 0));
        for (var tick = 1; tick <= 40 && process.Run is not null; tick++)
            Take(process.Tick(tick * 2));

        Assert.Equal([EventKind.ProcessStarted, EventKind.ProcessState], events.Take(2).Select(e => e.Kind));
        Assert.Equal("ET-DEMO-A", events[0].Ppid);
        Assert.Equal("EXECUTING", events[1].ProcessState);
        Assert.Equal([EventKind.ProcessCompleted, EventKind.ProcessState], events.TakeLast(2).Select(e => e.Kind));
        Assert.Equal("IDLE", events[^1].ProcessState);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Seq));
        Assert.All(events, e => Assert.Equal("2026-11-30T01:02:03.45Z", e.EquipmentTime));

        // 每片的路徑：LP1 → TM → PMx → TM → LP1，回到原本的 slot。
        var moves = events.Where(e => e.Kind is EventKind.WaferArrived or EventKind.WaferDeparted).ToArray();
        Assert.Equal(24, moves.Length); // 3 片 × 4 次搬送 × 離開／到達
        var first = moves.Where(e => e.WaferId == "SIM-UNIT-01").Select(e => (e.Kind, e.Location)).ToArray();
        Assert.Equal(
        [
            (EventKind.WaferDeparted, "LP1"), (EventKind.WaferArrived, "TM"), (EventKind.WaferDeparted, "TM"), (EventKind.WaferArrived, "PM1"),
            (EventKind.WaferDeparted, "PM1"), (EventKind.WaferArrived, "TM"), (EventKind.WaferDeparted, "TM"), (EventKind.WaferArrived, "LP1"),
        ], first);
        Assert.All(moves.Where(e => e.WaferId == "SIM-UNIT-02"), e => Assert.Equal(2, e.Slot));
        // 兩個 chamber 輪流使用。
        Assert.Contains(moves, e => e is { WaferId: "SIM-UNIT-02", Kind: EventKind.WaferArrived, Location: "PM2" });

        var measurements = events.Where(e => e.Kind == EventKind.Measurement).ToArray();
        Assert.Equal(["SIM-UNIT-01", "SIM-UNIT-02", "SIM-UNIT-03"], measurements.Select(m => m.WaferId));
        Assert.All(measurements, m => Assert.InRange(m.Value!.Value, 30.0, 30.8));
        Assert.All(measurements, m => Assert.Equal("mTorr", m.Unit));
        Assert.All(measurements, m => Assert.StartsWith("PM", m.Location));
        // 量測在晶圓離開 chamber 之前。
        var measured = events.FindIndex(e => e is { Kind: EventKind.Measurement, WaferId: "SIM-UNIT-01" });
        var left = events.FindIndex(e => e is { Kind: EventKind.WaferDeparted, WaferId: "SIM-UNIT-01", Location: "PM1" });
        Assert.True(measured < left);
    }

    [Fact]
    public void Measurement_fault_reports_value_without_alarm()
    {
        var process = new EquipmentProcess(Configured());
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        process.StartLot("SIM-UNIT", "ET-DEMO-A", 0);
        process.Fault = "measurement";
        var messages = new List<SecsMessage>();
        for (var tick = 1; tick <= 40 && process.Run is not null; tick++)
            messages.AddRange(process.Tick(tick));
        var values = messages.Where(m => m is { S: 6 } && m.SecsItem![1].FirstValue<uint>() == Ceid.MeasurementCollected)
            .Select(m => translator.FromEventReport(m, Clock).Value).ToArray();
        Assert.Equal([45.0, 45.0, 45.0], values);
        // 超限是 FDC 的判斷：機台不送警報。
        Assert.DoesNotContain(messages, m => m.S == 5);
    }

    [Fact]
    public void Drift_fault_raises_pressure_a_little_more_each_wafer()
    {
        var process = new EquipmentProcess(Configured());
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        process.StartLot("SIM-UNIT", "ET-DEMO-A", 0);
        process.Fault = "drift";
        var messages = new List<SecsMessage>();
        for (var tick = 1; tick <= 40 && process.Run is not null; tick++)
            messages.AddRange(process.Tick(tick));
        var events = messages.Where(m => m is { S: 6 } && m.SecsItem![1].FirstValue<uint>() == Ceid.MeasurementCollected)
            .Select(m => translator.FromEventReport(m, Clock)).ToArray();
        var offsets = events.Select(e => Math.Round(e.Value!.Value - EquipmentProcess.NormalReading(e.WaferId!), 2));
        Assert.Equal([0.1, 0.2, 0.3], offsets);
        Assert.DoesNotContain(messages, m => m.S == 5);
    }

    [Fact]
    public void Focus_ring_fault_marks_only_one_chamber_and_keeps_pressure_normal()
    {
        var handler = Configured();
        var process = new EquipmentProcess(handler);
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        process.StartLot("SIM-UNIT", "ET-DEMO-A", 0);
        process.Fault = "focus-ring";
        var messages = new List<SecsMessage>();
        for (var tick = 1; tick <= 100 && process.Run is not null; tick++)
            messages.AddRange(process.Tick(tick));
        var measured = messages.Where(m => m is { S: 6 } && m.SecsItem![1].FirstValue<uint>() == Ceid.MeasurementCollected)
            .Select(m => translator.FromEventReport(m, Clock)).ToArray();
        Assert.Contains(measured, e => e.Location == EquipmentProcess.FocusRingChamber);
        Assert.Contains(measured, e => e.Location != EquipmentProcess.FocusRingChamber);
        foreach (var e in measured)
        {
            Assert.Equal(EquipmentProcess.NormalReading(e.WaferId!), e.Value!.Value, 3);
            var expected = e.Location == EquipmentProcess.FocusRingChamber ? "Edge-Ring" : null;
            Assert.Equal(expected, handler.State.WaferMaps[e.WaferId!].Pattern);
        }
        Assert.DoesNotContain(messages, m => m.S == 5);
    }

    [Fact]
    public void Normal_reading_is_repeatable_and_varies_between_wafers()
    {
        var values = Enumerable.Range(1, 200).Select(i => EquipmentProcess.NormalReading($"LOT-0001-{i:000}")).ToArray();
        Assert.All(values, v => Assert.InRange(v, 30.0f, 30.8f));
        Assert.Equal(values[7], EquipmentProcess.NormalReading("LOT-0001-008"));
        // 有變化、平均接近 30.4，讓 FDC 的管制界限有意義。
        Assert.True(values.Distinct().Count() > 100);
        Assert.InRange(values.Average(), 30.35, 30.45);
    }

    [Fact]
    public void Robot_jam_sets_and_clears_alarm_and_process_state()
    {
        var handler = Configured();
        var process = new EquipmentProcess(handler);
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        process.StartLot("SIM-UNIT", "ET-DEMO-A", 0);
        process.Fault = "jam";
        var events = new List<EapEvent>();
        for (var tick = 1; tick <= 12; tick++)
            events.AddRange(process.Tick(tick).Select(m => m.S == 6 ? translator.FromEventReport(m, Clock) : translator.FromAlarm(m, Clock)));
        var set = Assert.Single(events, e => e.Kind == EventKind.AlarmSet);
        Assert.Equal((Alid.WaferJam, "ROBOT_WAFER_JAM"), (set.Alid!.Value, set.AlarmText));
        Assert.Equal(ProcessState.Alarm, handler.State.ProcessState);
        Assert.Contains(events, e => e is { Kind: EventKind.ProcessState, ProcessState: "ALARM" });
        // 第一片停在手臂上不動。
        Assert.Equal(WaferStage.ToChamber, process.Run!.Wafers[0].Stage);
        Assert.Equal(process.Run.Wafers[0], process.Run.OnRobot);

        process.Fault = null;
        var cleared = process.Tick(13).Select(m => m.S == 6 ? translator.FromEventReport(m, Clock) : translator.FromAlarm(m, Clock)).ToArray();
        Assert.Equal(EventKind.AlarmClear, cleared[0].Kind);
        Assert.Contains(cleared, e => e is { Kind: EventKind.ProcessState, ProcessState: "EXECUTING" });
        Assert.Equal(ProcessState.Executing, handler.State.ProcessState);
    }

    [Fact]
    public void Translator_rejects_reports_that_do_not_match_the_definition()
    {
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        Assert.Throws<FormatException>(() => translator.FromEventReport(new SecsMessage(6, 11, true)
        {
            SecsItem = L(U4(0), U4(Ceid.ProcessStarted), L(L(U4(20), L(A("only one value"))))),
        }, Clock));
        Assert.Throws<FormatException>(() => translator.FromEventReport(new SecsMessage(6, 11, true) { SecsItem = L(U4(0)) }, Clock));
        Assert.Null(EventTranslator.ParseClock("bad"));
        Assert.Equal("2026-11-30T01:02:03.45Z", EventTranslator.ParseClock("2026113001020345"));
    }
}
