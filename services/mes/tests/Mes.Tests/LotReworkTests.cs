using Mes.Api;

namespace Mes.Tests;

public sealed class LotReworkTests
{
    private static void RunStep(LotService lots, string lotId, string completion)
    {
        var (lot, step) = lots.CheckTrackIn(lotId);
        lots.TrackIn(lot.LotId, step.Operation, "API");
        Assert.True(lots.ApplyEapEvent(completion, "PROCESS_COMPLETED", lotId, ppid: step.Ppid));
    }

    [Fact]
    public void Rework_is_idempotent_preserves_holds_and_restarts_qtime_for_the_repeated_visit()
    {
        using var db = new TempDatabase();
        var clock = new ManualClock(new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var lots = new LotService(db.Path, clock, qTimeSeconds: 5);
        const string lotId = "LOT-1";
        lots.CreateLot(new(lotId, "FOUP-1", null, 2, null, null));
        RunStep(lots, lotId, "first-original");
        var quality = lots.PlaceHold(lotId, "ENGINEER_HOLD", "API").Hold;
        // 工程師先於 Q-time 背景巡檢送出重工，逾時也要留下 hold。
        clock.Advance(TimeSpan.FromSeconds(5));
        var request = new ReworkLotRequest("1100-MAIN-ETCH", "engineer", "Repeat the first operation",
            Guid.NewGuid(), 1, 0);
        var moved = lots.ReworkLot(lotId, request);
        Assert.Equal((0, 1, null), (moved.StepIndex, moved.ReworkCount, moved.QTimeDueAt));
        Assert.Equal(2, lots.Holds(lotId, activeOnly: true).Count);
        var oldQTime = Assert.Single(lots.Holds(lotId, activeOnly: true), hold => hold.ReasonCode == LotService.QTimeHoldReason);
        Assert.Equal("lot_on_hold", Assert.Throws<MesException>(() => lots.CheckTrackIn(lotId)).Error);
        Assert.Single(lots.Outbox(OutboxStatus.Pending));
        Assert.Equal(1, lots.ReworkLot(lotId, request).ReworkCount);
        Assert.Single(lots.History(lotId), row => row.Action == "REWORK");
        Assert.Equal("rework_request_conflict", Assert.Throws<MesException>(() =>
            lots.ReworkLot(lotId, request with { Reason = "different" })).Error);

        lots.ReleaseHold(lotId, oldQTime.HoldId, "engineer", "Reviewed");
        lots.ReleaseHold(lotId, quality.HoldId, "engineer", "Reviewed");
        RunStep(lots, lotId, "first-reworked");
        lots = new LotService(db.Path, clock, qTimeSeconds: 5);
        Assert.Equal(1, lots.GetLot(lotId)!.ReworkCount);
        Assert.Equal("rework_state_changed", Assert.Throws<MesException>(() =>
            lots.ReworkLot(lotId, request with { RequestId = Guid.NewGuid() })).Error);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, lots.ExpireQTime());
        var repeat = Assert.Single(lots.Holds(lotId, activeOnly: true));
        Assert.NotEqual(oldQTime.RefId, repeat.RefId);
        Assert.Equal(0, lots.ExpireQTime());
    }

    [Fact]
    public void Completed_lot_can_rework_a_prior_step_if_its_carrier_is_available()
    {
        using var db = new TempDatabase();
        var lots = db.Open();
        const string lotId = "LOT-1";
        lots.CreateLot(new(lotId, "FOUP-1", null, 2, null, null));
        RunStep(lots, lotId, "first");
        var request = new ReworkLotRequest("1100-MAIN-ETCH", "engineer", "Repeat", Guid.NewGuid(), 1, 0);
        lots.ReserveTool(lotId, "1200-OVER-ETCH", "ETCH-DEMO-01");
        Assert.Equal("rework_lot_busy", Assert.Throws<MesException>(() => lots.ReworkLot(lotId, request)).Error);
        RunStep(lots, lotId, "last");
        request = request with { ExpectedStepIndex = 2, Operation = "1200-OVER-ETCH" };
        var reopened = lots.ReworkLot(lotId, request);
        Assert.Equal(("WAITING", 1), (reopened.State, reopened.StepIndex));
        RunStep(lots, lotId, "reworked-last");
        lots.CreateLot(new("LOT-2", "FOUP-1", null, 2, null, null));
        Assert.Equal("carrier_in_use", Assert.Throws<MesException>(() => lots.ReworkLot(lotId,
            request with { ExpectedReworkCount = 1, RequestId = Guid.NewGuid() })).Error);
    }
}
