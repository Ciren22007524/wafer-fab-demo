namespace Mes.Api;

internal sealed record TrackInResult(Lot? Lot, EapReply Eap)
{
    public int Status => Lot is not null ? 200 : Eap.Transient ? 502 : 409;
}

// HTTP 與 RPC 共用過站流程；R2R 沒回應時用配方標稱值。
internal sealed class TrackInService(LotService lots, IEapCommands eap, IR2rAdvisor? r2r,
    Action<string, Dictionary<string, object?>>? log)
{
    private readonly SemaphoreSlim trackInGate = new(1, 1);

    public async Task<EapReply> PrepareAsync(string lotId, string equipmentId, CancellationToken cancellation)
    {
        var (lot, step) = lots.CheckTrackIn(lotId);
        if (lot.IsQualification && !lots.IsAutomaticQualification(lot))
            throw new MesException(409, "qualification_manual_only", "an operator must start the verification lot");
        var selected = lots.SelectTool(lot, step, equipmentId);
        return await eap.RegisterAsync(LotService.RegisterPayload(lot), cancellation, equipmentId: selected.EquipmentId);
    }

    public async Task<TrackInResult> RunAsync(string lotId, CancellationToken cancellation, string? equipmentId = null, bool manual = false)
    {
        await trackInGate.WaitAsync(cancellation);
        try { return await StartAsync(lotId, equipmentId, manual, cancellation); }
        finally { trackInGate.Release(); }
    }

    private async Task<TrackInResult> StartAsync(string lotId, string? equipmentId, bool manual, CancellationToken cancellation)
    {
        var (lot, routeStep) = lots.CheckTrackIn(lotId);
        if (lot.IsQualification && !manual && !lots.IsAutomaticQualification(lot))
            throw new MesException(409, "qualification_manual_only", "an operator must start the verification lot");
        var step = lots.SelectTool(lot, routeStep, equipmentId);
        var advice = r2r is null || lot.IsQualification ? null : await r2r.RecommendAsync(lot, step, cancellation);
        var registered = await eap.RegisterAsync(LotService.RegisterPayload(lot, advice?.Parameters), cancellation,
            equipmentId: step.EquipmentId);
        if (!registered.Ok)
            return new(null, registered);
        lots.ReserveTool(lotId, step.Operation, step.EquipmentId);
        var started = await eap.CommandAsync("START", lotId, cancellation, equipmentId: step.EquipmentId);
        log?.Invoke("mes.track_in", new()
        {
            ["lotId"] = lotId, ["operation"] = step.Operation, ["eap"] = started.ToString(),
            ["r2r"] = advice is null ? null : advice.Available ? advice.Describe() : advice.Detail,
        });
        if (!started.Ok)
        {
            if (!started.Transient)
                lots.ReleaseTool(lotId, step.Operation, step.EquipmentId);
            return new(null, started);
        }
        if (advice is { Available: false })
            lots.Record(lotId, "R2R_UNAVAILABLE", "R2R", $"{advice.Detail}; recipe defaults used",
                equipmentId: step.EquipmentId, ppid: step.Ppid);
        else if (advice is { Parameters.Count: > 0 })
            lots.Record(lotId, "R2R_SETTINGS", "R2R", advice.Describe(), advice.RecommendationId,
                equipmentId: step.EquipmentId, ppid: step.Ppid);
        return new(lots.TrackIn(lotId, step.Operation, "API"), started);
    }
}
