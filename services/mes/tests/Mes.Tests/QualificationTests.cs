using Eap.Contracts;
using Mes.Api;

namespace Mes.Tests;

public sealed class QualificationTests : IDisposable
{
    private readonly TempDatabase db = new();

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task Automatic_particle_qualification_uses_only_the_repaired_chamber()
    {
        const string tool = "ETCH-DEMO-01";
        var lots = db.Open();
        lots.ImportMaintenance(tool, new MaintenanceReport("M-1", "WO-1", "PM2",
            "2026-12-01T01:00:00Z", "2026-12-01T02:00:00Z", "repair", "checked").Normalize()!);
        var check = lots.OpenEquipmentQualification(new(tool, "M-1", "worker"));
        var trackIn = new TrackInService(lots, new FakeEap(), null, null);

        async Task<QualificationResult> Complete(string lotId, Dictionary<string, uint> counts)
        {
            var lot = lots.PlanEquipmentQualification(check.Id, new(lotId, $"FOUP-{lotId}", "ET-DEMO-B", 2, "worker", 5));
            var started = await trackIn.RunAsync(lot.LotId, CancellationToken.None, tool);
            Assert.Equal(LotState.Running, started.Lot!.State);
            var message = $"completion-{lotId}";
            Assert.True(lots.ApplyEapEvent(message, "PROCESS_COMPLETED", lotId, tool, particleCountsByChamber: counts));
            Assert.False(lots.ApplyEapEvent(message, "PROCESS_COMPLETED", lotId, tool, particleCountsByChamber: counts));
            var result = db.Open().Qualifications(true).Single().Attempts.Last().Result!;
            Assert.Equal(message, result.SourceEventId);
            return result;
        }

        var missing = await Complete("QA-MISSING", new() { ["PM1"] = 0 });
        Assert.False(missing.Passed);
        Assert.Null(missing.Value);
        Assert.Equal("qualification_not_passed", Assert.Throws<MesException>(() =>
            lots.ReleaseEquipmentQualification(check.Id, new("engineer", "reviewed"))).Error);

        var passed = await Complete("QA-PASS", new() { ["PM1"] = 99, ["PM2"] = 5 });
        Assert.True(passed.Passed);
        Assert.Equal(5.0, passed.Value);
        Assert.Single(lots.History("QA-PASS"), entry => entry.Action == "QUALIFICATION_PARTICLE_RESULT");
        Assert.Equal("engineer", lots.ReleaseEquipmentQualification(check.Id, new("engineer", "reviewed")).ReleasedBy);
    }

    [Fact]
    public async Task Gates_only_the_affected_tool_and_keeps_verification_manual()
    {
        const string primary = "ETCH-DEMO-01";
        const string secondary = LotService.SecondaryEquipment;
        var lots = db.Open(dualTools: true);
        lots.ImportMaintenance(secondary, new MaintenanceReport("M-1", "WO-1", "PM2",
            "2026-12-01T01:00:00Z", "2026-12-01T02:00:00Z", "repair", "checked").Normalize()!);
        var production = lots.CreateLot(new("PROD", "FOUP-PROD", null, 2, null, null)).Lot;
        Assert.Equal([primary, secondary], lots.EligibleEquipment(production));
        var check = lots.OpenEquipmentQualification(new(secondary, "M-1", "worker"));
        Assert.Equal([primary], db.Open(dualTools: true).EligibleEquipment(production));
        Assert.Equal("equipment_not_eligible", Assert.Throws<MesException>(() =>
            lots.ReserveTool(production.LotId, production.Step!.Operation, secondary)).Error);

        var plan = new PlanQualification("QA1", "FOUP-QA1", "ET-DEMO-B", 2, "worker");
        var lot = lots.PlanEquipmentQualification(check.Id, plan);
        Assert.Equal(lot.LotId, lots.PlanEquipmentQualification(check.Id, plan).LotId);
        Assert.True(lot.IsQualification);
        Assert.Equal([secondary], lots.EligibleEquipment(lot));
        var eap = new FakeEap();
        var trackIn = new TrackInService(lots, eap, null, null);
        var rpc = await Assert.ThrowsAsync<MesException>(() => trackIn.RunAsync(lot.LotId, CancellationToken.None, secondary));
        Assert.Equal("qualification_manual_only", rpc.Error);
        Assert.Empty(eap.Paths);

        var started = await trackIn.RunAsync(lot.LotId, CancellationToken.None, secondary, manual: true);
        Assert.Equal(LotState.Running, started.Lot!.State);
        Assert.True(lots.ApplyEapEvent("end", "PROCESS_COMPLETED", lot.LotId, secondary));
        var evidence = new QualificationResult("worker", "pressure", 31.1, 30, 31.1, "mTorr", "checked");
        Assert.True(lots.SaveQualificationResult(check.Id, lot.LotId, evidence).Attempts.Single().Result!.Passed);
        Assert.Equal([primary], lots.EligibleEquipment(production));
        Assert.Equal("qualification_result_unavailable", Assert.Throws<MesException>(() =>
            lots.SaveQualificationResult(check.Id, lot.LotId, evidence with { Value = 32 })).Error);

        lots.ReleaseEquipmentQualification(check.Id, new("engineer", "verified"));
        Assert.Equal([primary, secondary], lots.EligibleEquipment(production));
        Assert.Equal("engineer", db.Open().Qualifications(false).Single().ReleasedBy);
    }
}
