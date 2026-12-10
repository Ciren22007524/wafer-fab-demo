namespace Mes.Api;

internal sealed record TrackInResult(Lot? Lot, EapReply Eap)
{
    public int Status => Lot is not null ? 200 : Eap.Transient ? 502 : 409;
}

// HTTP 與 RPC 共用過站流程；R2R 沒回應時用配方標稱值。
internal sealed class TrackInService(LotService lots, IEapCommands eap, IR2rAdvisor? r2r,
    Action<string, Dictionary<string, object?>>? log)
{
    public async Task<TrackInResult> RunAsync(string lotId, CancellationToken cancellation)
    {
        var (lot, step) = lots.CheckTrackIn(lotId);
        var advice = r2r is null ? null : await r2r.RecommendAsync(lot, step, cancellation);
        var registered = await eap.RegisterAsync(LotService.RegisterPayload(lot, advice?.Parameters), cancellation);
        var started = registered.Ok ? await eap.CommandAsync("START", lotId, cancellation) : registered;
        log?.Invoke("mes.track_in", new()
        {
            ["lotId"] = lotId, ["operation"] = step.Operation, ["eap"] = started.ToString(),
            ["r2r"] = advice is null ? null : advice.Available ? advice.Describe() : advice.Detail,
        });
        if (!started.Ok)
            return new(null, started);
        if (advice is { Available: false })
            lots.Record(lotId, "R2R_UNAVAILABLE", "R2R", $"{advice.Detail}; recipe defaults used");
        else if (advice is { Parameters.Count: > 0 })
            lots.Record(lotId, "R2R_SETTINGS", "R2R", advice.Describe(), advice.RecommendationId);
        return new(lots.TrackIn(lotId, step.Operation, "API"), started);
    }
}
