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
        var next = lots.GetLot(created.LotId)!;
        Assert.Equal("1200-OVER-ETCH", next.Step!.Operation);
        Assert.Equal(["ETCH-DEMO-01", "ETCH-DEMO-02"], lots.EligibleEquipment(next));
    }
}
