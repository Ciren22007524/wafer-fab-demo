using Mes.Api;
using Microsoft.Data.Sqlite;

namespace Mes.Tests;

/// <summary>派工用的欄位：優先順序、交期、開始等待的時間。</summary>
public sealed class PriorityTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
    private readonly LotService lots;

    public PriorityTests() => lots = database.Open(clock);

    public void Dispose() => database.Dispose();

    private Lot Create(string lotId = "LOT-0001", int? priority = null, string? dueAt = null) =>
        lots.CreateLot(new CreateLotRequest(lotId, "FOUP-" + lotId, null, 3, null, null, priority, dueAt)).Lot;

    [Fact]
    public void Create_stores_priority_due_date_and_waiting_since()
    {
        var normal = Create("LOT-0001");
        Assert.Equal((3, null, "2026-12-05T08:00:00.000Z"), (normal.Priority, normal.DueAt, normal.WaitingSince));
        var hot = Create("LOT-0002", priority: 1, dueAt: "2026-12-05T18:30:00+08:00");
        Assert.Equal((1, "2026-12-05T10:30:00.000Z"), (hot.Priority, hot.DueAt));
        Assert.Contains("priority 1, due 2026-12-05T10:30:00.000Z", lots.History("LOT-0002")[0].Detail);
        // 同樣的內容重送是冪等；優先順序不同就是不同的批次內容
        Assert.False(lots.CreateLot(new CreateLotRequest("LOT-0002", "FOUP-LOT-0002", null, 3, null, null, 1, "2026-12-05T10:30:00Z")).Created);
        var conflict = Assert.Throws<MesException>(() => Create("LOT-0002", priority: 2, dueAt: "2026-12-05T10:30:00Z"));
        Assert.Equal("lot_exists", conflict.Error);
    }

    [Theory]
    [InlineData(0, null, "invalid_priority")]
    [InlineData(6, null, "invalid_priority")]
    [InlineData(null, "tomorrow", "invalid_due_at")]
    public void Invalid_priority_or_due_date_is_rejected(int? priority, string? dueAt, string error) =>
        Assert.Equal(error, Assert.Throws<MesException>(() => Create(priority: priority, dueAt: dueAt)).Error);

    [Fact]
    public void Waiting_since_restarts_when_the_lot_reaches_the_next_step()
    {
        Create();
        clock.Advance(TimeSpan.FromMinutes(5));
        lots.TrackIn("LOT-0001", "1100-MAIN-ETCH", "API");
        Assert.Equal("2026-12-05T08:00:00.000Z", lots.GetLot("LOT-0001")!.WaitingSince);
        clock.Advance(TimeSpan.FromMinutes(20));
        lots.ApplyEapEvent("e1", "PROCESS_COMPLETED", "LOT-0001");
        var lot = lots.GetLot("LOT-0001")!;
        Assert.Equal(("1200-OVER-ETCH", "2026-12-05T08:25:00.000Z"), (lot.Step!.Operation, lot.WaitingSince));
    }

    [Fact]
    public void Priority_can_be_raised_and_is_recorded()
    {
        Create();
        var lot = lots.ChangePriority("LOT-0001", new PriorityRequest(1, null, "planner.a", "customer escalation"));
        Assert.Equal((1, null), (lot.Priority, lot.DueAt));
        lot = lots.ChangePriority("LOT-0001", new PriorityRequest(null, "2026-12-06T00:00:00Z", "planner.a", null));
        Assert.Equal((1, "2026-12-06T00:00:00.000Z"), (lot.Priority, lot.DueAt));
        var entry = lots.History("LOT-0001").Where(h => h.Action == "PRIORITY").ToList();
        Assert.Equal(2, entry.Count);
        Assert.Equal("priority 1 by planner.a: customer escalation", entry[0].Detail);
        // 沒有變化不記履歷；兩個都沒給是錯誤
        lots.ChangePriority("LOT-0001", new PriorityRequest(1, null, "planner.a", null));
        Assert.Equal(2, lots.History("LOT-0001").Count(h => h.Action == "PRIORITY"));
        Assert.Equal("invalid_priority", Assert.Throws<MesException>(() => lots.ChangePriority("LOT-0001", new PriorityRequest(null, null, null, null))).Error);
    }

    [Fact]
    public void Database_created_before_the_dispatch_fields_is_migrated()
    {
        SqliteConnection.ClearAllPools();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mes-old-{Guid.NewGuid():N}.db");
        try
        {
            using (var db = new SqliteConnection($"Data Source={path}"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE lots (lot_id TEXT PRIMARY KEY, carrier_id TEXT NOT NULL, product TEXT NOT NULL, route_id TEXT NOT NULL,
                        step_index INTEGER NOT NULL, state TEXT NOT NULL, wafer_ids TEXT NOT NULL, pause_requested INTEGER NOT NULL,
                        created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                    INSERT INTO lots VALUES ('LOT-OLD', 'FOUP-OLD', 'DEMO-PRODUCT', 'ETCH-DEMO', 0, 'WAITING', '["LOT-OLD-01"]', 0,
                        '2026-12-01T00:00:00.000Z', '2026-12-01T01:00:00.000Z');
                    """;
                command.ExecuteNonQuery();
            }
            var migrated = new LotService(path).GetLot("LOT-OLD")!;
            Assert.Equal((3, null, "2026-12-01T01:00:00.000Z"), (migrated.Priority, migrated.DueAt, migrated.WaitingSince));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch (IOException) { }
        }
    }
}
