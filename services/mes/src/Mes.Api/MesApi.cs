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
    public sealed record RetainHoldRequest(string? ReviewedBy, string? Comment, Guid? RequestId);

    public static WebApplication Create(LotService lots, IEapCommands eap, string url, string token, Func<object>? health = null,
        Action<string, Dictionary<string, object?>>? log = null, IR2rAdvisor? r2r = null) =>
        Create(lots, new TrackInService(lots, eap, r2r, log), url, token, health);

    internal static WebApplication Create(LotService lots, TrackInService trackIn, string url, string token,
        Func<object>? health = null)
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

        app.MapPost("/lots/{lotId}/track-in", async (string lotId, string? equipmentId, CancellationToken cancellation) =>
        {
            var result = await trackIn.RunAsync(lotId, cancellation, equipmentId, manual: true);
            return result.Lot is { } lot ? Results.Json(View(lots, lot))
                : Results.Json(new { error = "eap_rejected", eap = result.Eap }, statusCode: result.Status);
        });

        app.MapPost("/lots/{lotId}/rework", (string lotId, ReworkLotRequest request) =>
            Results.Json(View(lots, lots.ReworkLot(lotId, request))));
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

        app.MapPost("/lots/{lotId}/holds/{holdId:long}/retain", (string lotId, long holdId, RetainHoldRequest request) =>
        {
            lots.RetainHold(lotId, holdId, request.ReviewedBy, request.Comment, request.RequestId);
            return Results.NoContent();
        });

        app.MapGet("/maintenance/records", (string? equipmentId, string? chamber, DateOnly? from, DateOnly? to,
            DateTimeOffset? before, int? limit, int? offset) =>
            Results.Json(lots.MaintenanceHistory(equipmentId, chamber, from, to, before, limit ?? 50, offset ?? 0)));

        app.MapGet("/equipment/qualifications", (bool? activeOnly) => Results.Json(lots.Qualifications(activeOnly ?? false)));
        app.MapPost("/equipment/qualifications", (OpenQualification request) => Results.Json(lots.OpenEquipmentQualification(request)));
        app.MapPost("/equipment/qualifications/{id:long}/lots", (long id, PlanQualification request) =>
            Results.Json(View(lots, lots.PlanEquipmentQualification(id, request))));
        app.MapPost("/equipment/qualifications/{id:long}/lots/{lotId}/result", (long id, string lotId, QualificationResult request) =>
            Results.Json(lots.SaveQualificationResult(id, lotId, request)));
        app.MapPost("/equipment/qualifications/{id:long}/release", (long id, ReleaseQualification request) =>
            Results.Json(lots.ReleaseEquipmentQualification(id, request)));

        app.MapGet("/outbox", (string? status) => Results.Json(lots.Outbox(status)));
        return app;
    }

    /// <summary>API 回傳的批次：加上目前這一站與有效的 hold。</summary>
    public static object View(LotService lots, Lot lot)
    {
        var eligibleEquipmentIds = lots.EligibleEquipment(lot);
        var activeHolds = lots.Holds(lot.LotId, activeOnly: true);
        return new
        {
            lot.LotId, lot.CarrierId, lot.Product, lot.RouteId, lot.State, lot.StepIndex, lot.IsQualification, lot.ReworkCount,
            operation = lot.Step?.Operation,
            equipmentId = lot.IsQualification && lot.State == LotState.Waiting ? eligibleEquipmentIds.SingleOrDefault() : lot.EquipmentId,
            eligibleEquipmentIds, ppid = lot.Step?.Ppid, automaticQualification = lots.IsAutomaticQualification(lot),
            onHold = activeHolds.Count > 0, activeHolds,
            lot.PauseRequested, lot.WaferIds, lot.CreatedAt, lot.UpdatedAt,
            lot.Priority, lot.DueAt, lot.WaitingSince, lot.QTimeDueAt, qTimeStatus = lots.QTimeStatus(lot),
        };
    }
}
