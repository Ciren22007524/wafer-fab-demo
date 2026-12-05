using System.Text.Json;
using Mes.Api;

namespace Mes.Tests;

public sealed class LotServiceTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
    private readonly LotService lots;
    private int events;

    public LotServiceTests() => lots = database.Open(clock);

    public void Dispose() => database.Dispose();

    private Lot Create(string lotId = "LOT-0001", string carrier = "FOUP-0001", int wafers = 3) =>
        lots.CreateLot(new CreateLotRequest(lotId, carrier, null, wafers, null, null)).Lot;

    private bool Eap(string kind, string lotId = "LOT-0001", string? eventId = null) =>
        lots.ApplyEapEvent(eventId ?? $"eap-{++events}", kind, lotId);

    private static HoldSignal Fdc(string id, string? action = "HOLD_LOT", string kind = "FDC_ALARM", string lotId = "LOT-0001") =>
        new("FDC", LotService.FdcHoldReason, id, kind, action, lotId, $"{lotId}-02", "ETCH-DEMO-01", "PM1", "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA");

    private static HoldSignal Yield(string id, string lotId = "LOT-0001") =>
        new("YIELD", LotService.YieldHoldReason, id, "YIELD_ALARM", "HOLD_LOT", lotId, $"{lotId}-03", "ETCH-DEMO-01", "PM2", "PM2 Edge-Ring 3/5 wafers");

    private Lot Running(string lotId = "LOT-0001")
    {
        Create(lotId, "FOUP-" + lotId);
        return lots.TrackIn(lotId, Routes.EtchDemo.Steps[0].Operation, "API");
    }

    private string[] Commands(string lotId = "LOT-0001") => [.. lots.Outbox().Where(o => o.LotId == lotId).Select(o => o.Command)];
    private string[] Actions(string lotId = "LOT-0001") => [.. lots.History(lotId).Select(h => h.Action)];

    [Fact]
    public void Create_puts_lot_at_first_step_and_queues_register()
    {
        var lot = Create();
        Assert.Equal((LotState.Waiting, 0, "1100-MAIN-ETCH"), (lot.State, lot.StepIndex, lot.Step!.Operation));
        Assert.Equal(["LOT-0001-01", "LOT-0001-02", "LOT-0001-03"], lot.WaferIds);
        var register = Assert.Single(lots.Outbox());
        Assert.Equal(OutboxCommand.Register, register.Command);
        var payload = JsonDocument.Parse(register.Payload!).RootElement;
        Assert.Equal(("FOUP-0001", "ET-DEMO-A", 3), (payload.GetProperty("carrierId").GetString(), payload.GetProperty("ppid").GetString(),
            payload.GetProperty("waferIds").GetArrayLength()));
        Assert.Equal(["CREATE"], Actions());
    }

    [Fact]
    public void Create_is_idempotent_and_rejects_conflicts()
    {
        Create();
        var (_, created) = lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
        Assert.False(created);
        Assert.Single(lots.Outbox());
        Assert.Equal("lot_exists", Assert.Throws<MesException>(() => Create(wafers: 5)).Error);
        Assert.Equal("carrier_in_use", Assert.Throws<MesException>(() => Create("LOT-0002")).Error);
        Assert.Equal("invalid_lot", Assert.Throws<MesException>(() => Create("bad id", "FOUP-0009")).Error);
        Assert.Equal("invalid_lot", Assert.Throws<MesException>(() => Create("LOT-0003", "FOUP-0003", 26)).Error);
        Assert.Equal("invalid_lot", Assert.Throws<MesException>(() =>
            lots.CreateLot(new CreateLotRequest("LOT-0004", "FOUP-0004", ["W1", "W1"], null, null, null))).Error);
        Assert.Equal("unknown_route", Assert.Throws<MesException>(() =>
            lots.CreateLot(new CreateLotRequest("LOT-0005", "FOUP-0005", null, 1, null, "NOPE"))).Error);
    }

    [Fact]
    public void Lot_moves_through_the_route_on_process_completed()
    {
        Running();
        Assert.True(Eap("PROCESS_COMPLETED"));
        var lot = lots.GetLot("LOT-0001")!;
        Assert.Equal((LotState.Waiting, "1200-OVER-ETCH", "ET-DEMO-B"), (lot.State, lot.Step!.Operation, lot.Step.Ppid));
        // 下一站的配方不同，重新登記給 EAP
        var register = lots.Outbox().Last();
        Assert.Equal("ET-DEMO-B", JsonDocument.Parse(register.Payload!).RootElement.GetProperty("ppid").GetString());

        Eap("PROCESS_STARTED");
        Eap("PROCESS_COMPLETED");
        lot = lots.GetLot("LOT-0001")!;
        Assert.Equal((LotState.Completed, 2, null), (lot.State, lot.StepIndex, lot.Step));
        Assert.Equal(["CREATE", "TRACK_IN", "TRACK_OUT", "TRACK_IN", "TRACK_OUT"], Actions());
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Register], Commands());
        // 跑完的 FOUP 可以給新批次
        Create("LOT-0002");
    }

    [Fact]
    public void Duplicate_events_are_applied_once()
    {
        Running();
        Assert.True(Eap("PROCESS_COMPLETED", eventId: "same"));
        Assert.False(Eap("PROCESS_COMPLETED", eventId: "same"));
        Assert.Equal(1, lots.GetLot("LOT-0001")!.StepIndex);
        Assert.Single(Actions(), "TRACK_OUT");
    }

    [Fact]
    public void Events_for_unknown_lots_and_other_kinds_are_ignored()
    {
        Create();
        Assert.False(Eap("PROCESS_STARTED", "SIM-AUTO-0001"));
        Assert.False(Eap("MEASUREMENT"));
        Assert.False(lots.ApplyHoldSignal(Fdc("f1", lotId: "SIM-AUTO-0001")));
        Assert.Equal(["CREATE"], Actions());
    }

    [Fact]
    public void Completed_event_for_a_waiting_lot_is_recorded_but_does_not_move_it()
    {
        Create();
        Assert.True(Eap("PROCESS_COMPLETED"));
        Assert.Equal(0, lots.GetLot("LOT-0001")!.StepIndex);
        Assert.Equal("IGNORED_EVENT", Actions().Last());
    }

    [Fact]
    public void Fdc_hold_on_running_lot_queues_pause_in_the_same_transaction()
    {
        Running();
        Assert.True(lots.ApplyHoldSignal(Fdc("fdc-1")));
        var hold = Assert.Single(lots.Holds("LOT-0001", activeOnly: true));
        Assert.Equal(("FDC_OOC", "FDC", "LOT-0001-02", "fdc-1", "1100-MAIN-ETCH"), (hold.ReasonCode, hold.Source, hold.WaferId, hold.RefId, hold.Operation));
        Assert.Contains("BEYOND_3_SIGMA", hold.Comment);
        Assert.True(lots.GetLot("LOT-0001")!.PauseRequested);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());

        // 同一筆 FDC 事件重送：不再套用；同一段異常的下一片 ALARM：只記履歷，不重複 hold、不重複 PAUSE
        Assert.False(lots.ApplyHoldSignal(Fdc("fdc-1")));
        Assert.True(lots.ApplyHoldSignal(Fdc("fdc-2")));
        Assert.Single(lots.Holds("LOT-0001", activeOnly: true));
        Assert.Contains("already on hold #", lots.History("LOT-0001").Last().Detail);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());
    }

    [Fact]
    public void New_fdc_alarm_after_release_holds_again()
    {
        Running();
        lots.ApplyHoldSignal(Fdc("fdc-1"));
        lots.ReleaseHold("LOT-0001", lots.Holds("LOT-0001").Single().HoldId, "alice", "checked");
        Assert.True(lots.ApplyHoldSignal(Fdc("fdc-9")));
        Assert.Equal(["fdc-1", "fdc-9"], lots.Holds("LOT-0001").Select(h => h.RefId));
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause, OutboxCommand.Resume, OutboxCommand.Pause], Commands());
    }

    [Fact]
    public void Engineer_hold_does_not_hide_a_new_fdc_hold()
    {
        Running();
        lots.PlaceHold("LOT-0001", "ENGINEER_HOLD", "API");
        lots.ApplyHoldSignal(Fdc("fdc-1"));
        Assert.Equal(["ENGINEER_HOLD", "FDC_OOC"], lots.Holds("LOT-0001", activeOnly: true).Select(h => h.ReasonCode));
        // 已經要求過 PAUSE，第二筆 hold 不再排一次
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());
    }

    [Fact]
    public void Yield_and_fdc_holds_are_deduplicated_separately()
    {
        Running();
        Assert.True(lots.ApplyHoldSignal(Fdc("fdc-1")));
        // FDC hold 還在：良率監控的 hold 是另一個原因，照樣建立；PAUSE 已要求過，不再排。
        Assert.True(lots.ApplyHoldSignal(Yield("y-1")));
        Assert.True(lots.ApplyHoldSignal(Yield("y-2")));
        Assert.False(lots.ApplyHoldSignal(Yield("y-1")));
        var holds = lots.Holds("LOT-0001", activeOnly: true);
        Assert.Equal([("FDC_OOC", "FDC"), ("YIELD_PATTERN", "YIELD")], holds.Select(h => (h.ReasonCode, h.Source)));
        Assert.Contains("already on hold #", lots.History("LOT-0001").Last().Detail);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());

        // 只解除 FDC hold 不會 RESUME：良率 hold 還在。
        lots.ReleaseHold("LOT-0001", holds[0].HoldId, "alice", "pressure ok");
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());
        lots.ReleaseHold("LOT-0001", holds[1].HoldId, "alice", "focus ring replaced");
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause, OutboxCommand.Resume], Commands());
    }

    [Fact]
    public void Fdc_warning_and_alarm_without_action_only_go_to_history()
    {
        Running();
        Assert.True(lots.ApplyHoldSignal(Fdc("w1", null, "FDC_WARNING")));
        Assert.True(lots.ApplyHoldSignal(Fdc("a2", null)));
        Assert.Empty(lots.Holds("LOT-0001"));
        Assert.Equal(["CREATE", "TRACK_IN", "FDC_WARNING", "FDC_ALARM"], Actions());
    }

    [Fact]
    public void Hold_blocks_track_in_and_hold_on_waiting_lot_does_not_pause()
    {
        Create();
        var (hold, created) = lots.PlaceHold("LOT-0001", "ENGINEER_HOLD", "API", "check chamber");
        Assert.True(created);
        Assert.Equal([OutboxCommand.Register], Commands());
        Assert.Equal("lot_on_hold", Assert.Throws<MesException>(() => lots.CheckTrackIn("LOT-0001")).Error);
        lots.ReleaseHold("LOT-0001", hold.HoldId, "alice", "ok");
        Assert.Equal("1100-MAIN-ETCH", lots.CheckTrackIn("LOT-0001").Step.Operation);
        Assert.Equal([OutboxCommand.Register], Commands());
    }

    [Fact]
    public void Resume_is_queued_only_after_the_last_hold_is_released()
    {
        Running();
        var first = lots.PlaceHold("LOT-0001", "FDC_OOC", "FDC", refId: "f1").Hold;
        var second = lots.PlaceHold("LOT-0001", "ENGINEER_HOLD", "API").Hold;
        lots.ReleaseHold("LOT-0001", first.HoldId, "alice", null);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());
        var released = lots.ReleaseHold("LOT-0001", second.HoldId, "bob", "chamber cleaned");
        Assert.Equal(("bob", "chamber cleaned"), (released.ReleasedBy, released.ReleaseComment));
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause, OutboxCommand.Resume], Commands());
        Assert.False(lots.GetLot("LOT-0001")!.PauseRequested);
        // 冪等：再解除一次不會再排 RESUME
        lots.ReleaseHold("LOT-0001", second.HoldId, "bob", null);
        Assert.Equal(3, Commands().Length);
        Assert.Equal("invalid_release", Assert.Throws<MesException>(() => lots.ReleaseHold("LOT-0001", first.HoldId, " ", null)).Error);
        Assert.Equal("unknown_hold", Assert.Throws<MesException>(() => lots.ReleaseHold("LOT-0001", 999, "bob", null)).Error);
    }

    [Fact]
    public void Processing_that_starts_while_on_hold_is_paused()
    {
        Create();
        lots.PlaceHold("LOT-0001", "ENGINEER_HOLD", "API");
        // 例如操作員直接在機台上開工，或檢查與開工之間剛好被 hold
        Assert.True(Eap("PROCESS_STARTED"));
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
        Assert.Equal([OutboxCommand.Register, OutboxCommand.Pause], Commands());
        Assert.Contains("PAUSE_REQUESTED", Actions());
    }

    [Fact]
    public void Track_in_from_api_and_from_event_are_the_same()
    {
        Create();
        lots.TrackIn("LOT-0001", "1100-MAIN-ETCH", "API");
        Eap("PROCESS_STARTED");
        Assert.Equal(["CREATE", "TRACK_IN", "PROCESS_STARTED"], Actions());
        // 已經在下一站時，舊站的 track-in 不做事
        Eap("PROCESS_COMPLETED");
        lots.TrackIn("LOT-0001", "1100-MAIN-ETCH", "API");
        Assert.Equal(LotState.Waiting, lots.GetLot("LOT-0001")!.State);
    }

    [Fact]
    public void Track_in_checks_state()
    {
        Running();
        Assert.Equal("not_waiting", Assert.Throws<MesException>(() => lots.CheckTrackIn("LOT-0001")).Error);
        Assert.Equal("unknown_lot", Assert.Throws<MesException>(() => lots.CheckTrackIn("NOPE")).Error);
    }

    [Fact]
    public void Completed_lot_cannot_be_held()
    {
        Running();
        Eap("PROCESS_COMPLETED");
        Eap("PROCESS_STARTED");
        Eap("PROCESS_COMPLETED");
        Assert.Equal("lot_completed", Assert.Throws<MesException>(() => lots.PlaceHold("LOT-0001", "LATE", "API")).Error);
        Assert.True(lots.ApplyHoldSignal(Fdc("late")));
        Assert.Empty(lots.Holds("LOT-0001"));
    }

    [Fact]
    public void State_survives_a_restart()
    {
        Running();
        lots.ApplyHoldSignal(Fdc("fdc-1"));
        var reopened = database.Open(clock);
        Assert.Equal(LotState.Running, reopened.GetLot("LOT-0001")!.State);
        Assert.Single(reopened.Holds("LOT-0001", activeOnly: true));
        Assert.Equal(2, reopened.Outbox(OutboxStatus.Pending).Count);
        // 去重紀錄也留著：重啟後 broker 重送同一筆不會再套用
        Assert.False(reopened.ApplyHoldSignal(Fdc("fdc-1")));
    }

    [Fact]
    public void Due_outbox_returns_the_oldest_pending_item_per_lot()
    {
        Running();
        Running("LOT-0002");
        lots.ApplyHoldSignal(Fdc("f1"));
        var due = lots.DueOutbox();
        Assert.Equal([("LOT-0001", OutboxCommand.Register), ("LOT-0002", OutboxCommand.Register)], due.Select(d => (d.LotId, d.Command)));
        lots.RetryOutbox(due[0].Id, "503", TimeSpan.FromSeconds(4));
        Assert.Equal(["LOT-0002"], lots.DueOutbox().Select(d => d.LotId));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, lots.DueOutbox().Count);
        lots.CompleteOutbox(due[0].Id, OutboxStatus.Done, "ok");
        Assert.Equal(OutboxCommand.Pause, lots.DueOutbox().Single(d => d.LotId == "LOT-0001").Command);
        Assert.Contains("EAP_REGISTER", Actions());
    }
}
