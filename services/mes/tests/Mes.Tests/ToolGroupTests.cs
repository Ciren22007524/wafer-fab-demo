using Mes.Api;

namespace Mes.Tests;

public sealed class ToolGroupTests
{
    [Fact]
    public void Secondary_assignment_survives_restart_and_routes_holds_to_the_running_tool()
    {
        using var database = new TempDatabase();
        var lots = new LotService(database.Path, dualTools: true);
        var (created, _) = lots.CreateLot(new("LOT-DUAL", "FOUP-DUAL", null, 3, null, null));
        Assert.Equal(["ETCH-DEMO-01", "ETCH-DEMO-02"], lots.EligibleEquipment(created));
        lots.ReserveTool(created.LotId, "1100-MAIN-ETCH", "ETCH-DEMO-02");

        lots = new LotService(database.Path, dualTools: true);
        Assert.Equal(["ETCH-DEMO-02"], lots.EligibleEquipment(lots.GetLot(created.LotId)!));
        Assert.True(lots.ApplyEapEvent("started", "PROCESS_STARTED", created.LotId, "ETCH-DEMO-02", "ET-DEMO-A"));
        Assert.False(lots.ApplyEapEvent("wrong-tool", "PROCESS_COMPLETED", created.LotId, "ETCH-DEMO-01", "ET-DEMO-A"));
        lots.PlaceHold(created.LotId, "FDC_OOC", "FDC");
        var pause = Assert.Single(lots.DueOutbox());
        Assert.Equal(OutboxCommand.Pause, pause.Command);
        Assert.Equal("ETCH-DEMO-02", pause.EquipmentId);
        Assert.True(lots.ApplyEapEvent("finished", "PROCESS_COMPLETED", created.LotId, "ETCH-DEMO-02", "ET-DEMO-A"));
        var tracks = lots.History(created.LotId).Where(h => h.Action is "TRACK_IN" or "TRACK_OUT").ToArray();
        Assert.Equal(2, tracks.Length);
        Assert.All(tracks, h => Assert.Equal(("1100-MAIN-ETCH", "ETCH-DEMO-02", "ET-DEMO-A"),
            (h.Operation, h.EquipmentId, h.Ppid)));
        var next = lots.GetLot(created.LotId)!;
        Assert.Equal("1200-OVER-ETCH", next.Step!.Operation);
        Assert.Equal(["ETCH-DEMO-01", "ETCH-DEMO-02"], lots.EligibleEquipment(next));
    }

    [Fact]
    public void Existing_history_rows_survive_the_metadata_migration()
    {
        using var database = new TempDatabase();
        var original = database.Open();
        original.CreateLot(new("LOT-LEGACY", "FOUP-LEGACY", null, 3, null, null));
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE history DROP COLUMN equipment_id; ALTER TABLE history DROP COLUMN ppid;";
            command.ExecuteNonQuery();
        }
        var upgraded = database.Open();
        var legacy = Assert.Single(upgraded.History("LOT-LEGACY"));
        Assert.Equal("CREATE", legacy.Action);
        Assert.Null(legacy.EquipmentId);
        upgraded.TrackIn("LOT-LEGACY", "1100-MAIN-ETCH", "API");
        var started = Assert.Single(upgraded.History("LOT-LEGACY"), entry => entry.Action == "TRACK_IN");
        Assert.Equal(("ETCH-DEMO-01", "ET-DEMO-A"), (started.EquipmentId, started.Ppid));
    }

}
