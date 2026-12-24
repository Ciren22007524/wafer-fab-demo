using Mes.Api;

namespace Mes.Tests;

public sealed class QTimeTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    private const string LotId = "LOT-QTIME";

    private static void FinishFirstOperation(LotService lots)
    {
        var (created, _) = lots.CreateLot(new(LotId, "FOUP-QTIME", null, 3, null, null));
        Assert.Null(created.QTimeDueAt);
        lots.TrackIn(LotId, "1100-MAIN-ETCH", "API");
        Assert.True(lots.ApplyEapEvent("first-finished", "PROCESS_COMPLETED", LotId));
    }

    [Fact]
    public void Waiting_window_survives_restart_and_release_is_an_override_for_this_step()
    {
        using var database = new TempDatabase();
        var clock = new ManualClock(Start);
        var lots = new LotService(database.Path, clock, qTimeSeconds: 120);
        FinishFirstOperation(lots);
        var waiting = lots.GetLot(LotId)!;
        Assert.Equal("2026-12-10T10:02:00.000Z", waiting.QTimeDueAt);
        Assert.Equal("OPEN", lots.QTimeStatus(waiting));
        Assert.Contains(lots.History(LotId), row => row.Action == "QTIME_WINDOW" && row.Operation == "1200-OVER-ETCH");

        clock.Advance(TimeSpan.FromMinutes(1));
        lots = new LotService(database.Path, clock);
        Assert.Equal("DUE_SOON", lots.QTimeStatus(lots.GetLot(LotId)!));
        Assert.Equal(0, lots.ExpireQTime());
        clock.Advance(TimeSpan.FromMinutes(1));

        // API 在下一次定時巡檢之前收到開工請求，也要建立持久的 hold。
        var denied = Assert.Throws<MesException>(() => lots.CheckTrackIn(LotId));
        Assert.Equal("lot_on_hold", denied.Error);
        var hold = Assert.Single(lots.Holds(LotId, activeOnly: true));
        Assert.Equal(LotService.QTimeHoldReason, hold.ReasonCode);
        Assert.Equal(0, lots.ExpireQTime());

        lots.ReleaseHold(LotId, hold.HoldId, "operator", "verified");
        Assert.Equal("RELEASED", lots.QTimeStatus(lots.CheckTrackIn(LotId).Lot));
        Assert.Equal(0, lots.ExpireQTime());
        Assert.Single(lots.Holds(LotId));
        lots.TrackIn(LotId, "1200-OVER-ETCH", "API");
        Assert.True(lots.ApplyEapEvent("second-finished", "PROCESS_COMPLETED", LotId));
        Assert.Null(lots.GetLot(LotId)!.QTimeDueAt);
    }

    [Fact]
    public void Sweep_places_one_hold_even_with_another_hold_active()
    {
        using var database = new TempDatabase();
        var clock = new ManualClock(Start);
        var lots = new LotService(database.Path, clock, qTimeSeconds: 5);
        FinishFirstOperation(lots);
        var fdc = lots.PlaceHold(LotId, LotService.FdcHoldReason, "FDC").Hold;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, lots.ExpireQTime());
        var qtime = Assert.Single(lots.Holds(LotId, activeOnly: true), h => h.ReasonCode == LotService.QTimeHoldReason);
        lots.ReleaseHold(LotId, qtime.HoldId, "operator", null);
        Assert.Equal(fdc.HoldId, Assert.Single(lots.Holds(LotId, activeOnly: true)).HoldId);
        Assert.Throws<MesException>(() => lots.CheckTrackIn(LotId));
        Assert.Equal(0, lots.ExpireQTime());
    }

    [Fact]
    public void Late_equipment_start_during_expiry_places_the_hold_and_requests_pause()
    {
        using var database = new TempDatabase();
        var clock = new ManualClock(Start);
        var lots = new LotService(database.Path, clock, qTimeSeconds: 5);
        FinishFirstOperation(lots);
        lots.ReserveTool(LotId, "1200-OVER-ETCH", "ETCH-DEMO-01");
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(lots.ApplyEapEvent("second-started", "PROCESS_STARTED", LotId, "ETCH-DEMO-01", "ET-DEMO-B"));
        Assert.Equal(LotState.Running, lots.GetLot(LotId)!.State);
        Assert.Equal(LotService.QTimeHoldReason, Assert.Single(lots.Holds(LotId, activeOnly: true)).ReasonCode);
        Assert.Contains(lots.Outbox(), item => item.Command == OutboxCommand.Pause);
    }

    [Fact]
    public void Existing_lots_can_be_read_after_the_q_time_schema_upgrade()
    {
        using var database = new TempDatabase();
        var original = database.Open();
        FinishFirstOperation(original);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP INDEX lots_q_time_due;
                ALTER TABLE lots DROP COLUMN q_time_due_at;
                ALTER TABLE lots DROP COLUMN q_time_released;
                """;
            command.ExecuteNonQuery();
        }

        var upgraded = new LotService(database.Path, qTimeSeconds: 5);
        var waiting = upgraded.CheckTrackIn(LotId).Lot;
        Assert.Null(waiting.QTimeDueAt);
        Assert.Equal("1200-OVER-ETCH", waiting.Step?.Operation);
    }
}
