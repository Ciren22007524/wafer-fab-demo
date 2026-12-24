using Eap.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Equipment.Simulator;

/// <summary>
/// 展示用故障注入介面（真實機台與 EAP 都不會有此介面）。預設只綁 127.0.0.1:8084。
/// POST /faults {"type":"jam|measurement|drift|focus-ring|etch-rate|disconnect|recipe-tamper|clear","seconds":15}
/// POST /carriers {"carrierId":"FOUP-0001","slots":[1,2,3]}：模擬 AMHS 放上 FOUP；DELETE /carriers：取走。
/// POST /maintenance {"chamber":"PM1"}：模擬 PM 清潔，chamber 的蝕刻速率回到基準。
/// </summary>
public static class ControlApi
{
    public const string Notice = "demo fault injection only; real equipment and EAP have no such interface";

    public sealed record FaultRequest(string? Type, double? Seconds);
    public sealed record CarrierRequest(string? CarrierId, int[]? Slots);
    public sealed record MaintenanceRequest(string? Chamber);

    public static WebApplication Create(EquipmentServer server, SecsLog log, string url, string[]? args = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args ?? []);
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        Map(app, server, log);
        return app;
    }

    public static void Map(WebApplication app, EquipmentServer server, SecsLog log)
    {
        app.MapGet("/state", () =>
        {
            lock (server.State.Sync)
                return Results.Json(new
                {
                    notice = Notice, equipmentId = server.EquipmentId,
                    processState = server.State.ProcessState.ToString().ToUpperInvariant(),
                    lotId = server.State.LotId, ppid = server.State.CurrentPpid, fault = server.Process.Fault,
                    communicating = server.State.Communicating, spooled = server.SpooledCount,
                    recipes = server.State.Recipes.Keys.Order().ToArray(),
                    loadPort = new
                    {
                        portId = LoadPort.PortId,
                        transferState = EapEvent.Name(server.State.LoadPort.TransferState),
                        carrier = server.State.LoadPort.Carrier is { } carrier ? new
                        {
                            id = carrier.Id, idStatus = EapEvent.Name(carrier.IdStatus), slotMapStatus = EapEvent.Name(carrier.SlotMapStatus),
                            accessStatus = EapEvent.Name(carrier.AccessStatus), occupiedSlots = carrier.OccupiedSlots,
                        } : null,
                    },
                    chambers = EtchRun.Chambers.ToDictionary(c => c, c => new
                    {
                        wafersSinceClean = server.Process.Etch.WafersSinceClean(c),
                        etchRateNmPerS = Math.Round(server.Process.Etch.Rate(c, server.Process.Fault), 3),
                    }),
                    wafers = server.Process.Run?.Wafers.Select(w => new
                    {
                        id = w.Id, slot = w.Slot, stage = w.Stage.ToString(), chamber = w.Chamber,
                        locationState = EapEvent.Name(w.LocationState), processingState = EapEvent.Name(w.ProcessingState),
                        etchTimeS = w.EtchTimeS, sample = w.Sample,
                    }).ToArray(),
                });
        });
        app.MapPost("/carriers", async (CarrierRequest request) =>
        {
            if (request.CarrierId is not { Length: > 0 and <= 64 } carrierId || request.Slots is not { Length: > 0 } slots)
                return Results.Json(new { error = "invalid_carrier", reason = "carrierId and at least one slot are required" },
                    statusCode: StatusCodes.Status400BadRequest);
            try
            {
                await server.PlaceCarrierAsync(carrierId, slots);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException)
            {
                return Results.Json(new { error = "load_port_busy", reason = error.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            log.Event("equipment.carrier_placed", new() { ["carrierId"] = carrierId, ["slots"] = slots.Length, ["notice"] = Notice });
            return Results.Json(new { ok = true, carrierId, notice = Notice });
        });
        app.MapDelete("/carriers", async () =>
        {
            try
            {
                await server.RemoveCarrierAsync();
            }
            catch (InvalidOperationException error)
            {
                return Results.Json(new { error = "not_ready_to_unload", reason = error.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            return Results.Json(new { ok = true, notice = Notice });
        });
        app.MapPost("/maintenance", (MaintenanceRequest request) =>
        {
            if (request.Chamber is not { } chamber || !server.Process.CleanChamber(chamber))
                return Results.Json(new { error = "unknown_chamber", allowed = EtchRun.Chambers }, statusCode: StatusCodes.Status400BadRequest);
            log.Event("equipment.maintenance", new() { ["chamber"] = chamber, ["notice"] = Notice });
            return Results.Json(new { ok = true, chamber, notice = Notice });
        });
        app.MapPost("/maintenance/records", async (MaintenanceReport request) =>
        {
            if (request.Normalize() is not { } report || !EtchRun.Chambers.Contains(report.Chamber))
                return Results.Json(new { error = "invalid_maintenance_record", allowedChambers = EtchRun.Chambers },
                    statusCode: StatusCodes.Status400BadRequest);
            if (!await server.ReportMaintenanceAsync(report))
                return Results.Json(new { error = "maintenance_report_not_enabled" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            return Results.Json(new { equipmentId = server.EquipmentId, report.RecordId }, statusCode: StatusCodes.Status202Accepted);
        });
        app.MapPost("/faults", async (FaultRequest request) =>
        {
            var type = request.Type;
            if (server.Process.Replay is not null && type is not ("disconnect" or "clear") && !BoschReplay.Faults.ContainsKey(type ?? ""))
                return Results.Json(new { error = "unknown_fault", allowed = BoschReplay.Faults.Keys.Concat(["disconnect", "clear"]) },
                    statusCode: StatusCodes.Status400BadRequest);
            switch (type)
            {
                case not null when server.Process.Replay is not null && BoschReplay.Faults.ContainsKey(type):
                    server.Process.Fault = type;
                    break;
                case "jam" or "measurement" or "drift" or "focus-ring" or "etch-rate":
                    server.Process.Fault = type;
                    break;
                case "recipe-tamper":
                    lock (server.State.Sync)
                        server.State.Recipes["ET-DEMO-A"] = Recipes.Tampered(server.State.Recipes["ET-DEMO-A"]);
                    break;
                case "disconnect":
                    var seconds = Math.Clamp(request.Seconds ?? 15, 1, 300);
                    await server.DisconnectForAsync(TimeSpan.FromSeconds(seconds));
                    break;
                case "clear":
                    server.Process.Fault = null;
                    lock (server.State.Sync)
                    {
                        server.State.Recipes.Clear();
                        foreach (var (ppid, body) in Recipes.Defaults())
                            server.State.Recipes[ppid] = body;
                    }
                    break;
                default:
                    return Results.Json(new { error = "unknown_fault", allowed = new[] { "jam", "measurement", "drift", "focus-ring", "etch-rate", "disconnect", "recipe-tamper", "clear" } },
                        statusCode: StatusCodes.Status400BadRequest);
            }
            log.Event("equipment.fault", new() { ["type"] = type, ["notice"] = Notice });
            return Results.Json(new { ok = true, type, notice = Notice });
        });
    }
}
