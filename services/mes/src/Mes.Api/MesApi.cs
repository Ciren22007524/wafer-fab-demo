using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Mes.Api;

/// <summary>
/// MES HTTP API（ASP.NET Core minimal API）：Bearer service token 驗證（/health 除外），預設只綁 127.0.0.1:8086。
/// </summary>
public static class MesApi
{
    public sealed record HoldRequest(string? ReasonCode, string? Comment, string? WaferId);
    public sealed record ReleaseRequest(string? ReleasedBy, string? Comment);

    public static WebApplication Create(LotService lots, EapClient eap, string url, string token, Func<object>? health = null,
        Action<string, Dictionary<string, object?>>? log = null, R2rClient? r2r = null)
    {
        if (token.Length < 32)
            throw new ArgumentException("MES service token must contain at least 32 characters");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        var expected = Encoding.UTF8.GetBytes("Bearer " + token);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path != "/health")
            {
                var supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
                if (!CryptographicOperations.FixedTimeEquals(supplied, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
                    return;
                }
            }
            try
            {
                await next();
            }
            catch (MesException error)
            {
                context.Response.StatusCode = error.Status;
                await context.Response.WriteAsJsonAsync(new { error = error.Error, reason = error.Message });
            }
            catch (BadHttpRequestException error) when (error.InnerException is JsonException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = "invalid_json", reason = error.InnerException.Message });
            }
        });

        app.MapGet("/health", () => Results.Json(health?.Invoke() ?? new { service = "mes" }));
        app.MapGet("/routes", () => Results.Json(Routes.All.Values));

        app.MapPost("/lots", (CreateLotRequest request) =>
        {
            var (lot, created) = lots.CreateLot(request);
            return Results.Json(View(lots, lot), statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });
        app.MapGet("/lots", (string? state) => Results.Json(lots.ListLots(state).Select(lot => View(lots, lot))));
        app.MapGet("/lots/{lotId}", (string lotId) => lots.GetLot(lotId) is { } lot
            ? Results.Json(View(lots, lot))
            : Results.Json(new { error = "unknown_lot" }, statusCode: StatusCodes.Status404NotFound));
        app.MapGet("/lots/{lotId}/history", (string lotId) => lots.GetLot(lotId) is null
            ? Results.Json(new { error = "unknown_lot" }, statusCode: StatusCodes.Status404NotFound)
            : Results.Json(lots.History(lotId)));

        // track-in：檢查（WAITING、沒有 hold）→ 向 R2R 要這一站的配方參數 → 連同配方登記給 EAP → EAP 開工 → 成功才記 track-in。
        // R2R 沒回應時用配方的標稱值照常開工（履歷記 R2R_UNAVAILABLE），R2R 停機不會擋住生產。
        app.MapPost("/lots/{lotId}/track-in", async (string lotId, CancellationToken cancellation) =>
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
                return Results.Json(new { error = "eap_rejected", eap = started },
                    statusCode: started.Transient ? StatusCodes.Status502BadGateway : StatusCodes.Status409Conflict);
            if (advice is { Available: false })
                lots.Record(lotId, "R2R_UNAVAILABLE", "R2R", $"{advice.Detail}; recipe defaults used");
            else if (advice is { Parameters.Count: > 0 })
                lots.Record(lotId, "R2R_SETTINGS", "R2R", advice.Describe(), advice.RecommendationId);
            return Results.Json(View(lots, lots.TrackIn(lotId, step.Operation, "API")));
        });

        app.MapPost("/lots/{lotId}/priority", (string lotId, PriorityRequest request) =>
            Results.Json(View(lots, lots.ChangePriority(lotId, request))));

        app.MapGet("/lots/{lotId}/holds", (string lotId) => Results.Json(lots.Holds(lotId)));
        app.MapPost("/lots/{lotId}/holds", (string lotId, HoldRequest request) =>
        {
            var (hold, created) = lots.PlaceHold(lotId, request.ReasonCode ?? "", "API", request.Comment, request.WaferId);
            return Results.Json(hold, statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });
        app.MapPost("/lots/{lotId}/holds/{holdId:long}/release", (string lotId, long holdId, ReleaseRequest request) =>
            Results.Json(lots.ReleaseHold(lotId, holdId, request.ReleasedBy, request.Comment)));

        app.MapGet("/outbox", (string? status) => Results.Json(lots.Outbox(status)));
        return app;
    }

    /// <summary>API 回傳的批次：加上目前這一站與有效的 hold。</summary>
    public static object View(LotService lots, Lot lot) => new
    {
        lot.LotId, lot.CarrierId, lot.Product, lot.RouteId, lot.State, lot.StepIndex,
        operation = lot.Step?.Operation, equipmentId = lot.Step?.EquipmentId, ppid = lot.Step?.Ppid,
        onHold = lots.Holds(lot.LotId, activeOnly: true).Count > 0,
        activeHolds = lots.Holds(lot.LotId, activeOnly: true),
        lot.PauseRequested, lot.WaferIds, lot.CreatedAt, lot.UpdatedAt,
        lot.Priority, lot.DueAt, lot.WaitingSince,
    };
}
