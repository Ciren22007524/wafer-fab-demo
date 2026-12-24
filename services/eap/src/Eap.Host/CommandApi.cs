using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Eap.Host;

/// <summary>
/// EAP 指令 HTTP（ASP.NET Core minimal API）。只供 monitor 使用：Bearer service token 驗證、預設只綁 127.0.0.1。
/// POST /lots {lotId, carrierId, waferIds, ppid, recipeParameters?}；POST /commands/{start|pause|resume} {lotId}；GET /health；
/// GET /substrates/{waferId}、GET /substrates?lotId=（E90 晶圓追蹤）；GET /wafer-maps/{waferId}（Stream 12 晶圓圖）。
/// </summary>
public static class CommandApi
{
    public sealed record LotRequest(string? LotId, string? CarrierId, string[]? WaferIds, string? Ppid,
        Dictionary<string, double>? RecipeParameters = null);
    public sealed record CommandRequest(string? LotId);

    public static WebApplication Create(CommandService commands, EquipmentLink link, string url, string token, SubstrateTracker? substrates = null,
        WaferMapCollector? waferMaps = null, Func<bool?>? rpcReady = null)
    {
        if (token.Length < 32)
            throw new ArgumentException("EAP service token must contain at least 32 characters");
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
            await next();
        });
        app.MapGet("/health", () => Results.Json(new { service = "eap", online = link.IsOnline, status = link.Status, rpc = rpcReady?.Invoke() }));
        app.MapPost("/lots", (LotRequest request) => Reply(commands.RegisterLot(Plan(request))));
        if (substrates is not null)
        {
            app.MapGet("/substrates/{waferId}", (string waferId) => substrates.Get(waferId) is { } history
                ? Results.Json(history)
                : Results.Json(new { error = "unknown_wafer" }, statusCode: StatusCodes.Status404NotFound));
            app.MapGet("/substrates", (string? lotId) => lotId is { Length: > 0 }
                ? Results.Json(substrates.ForLot(lotId))
                : Results.Json(new { error = "lotId_required" }, statusCode: StatusCodes.Status400BadRequest));
        }
        if (waferMaps is not null)
            app.MapGet("/wafer-maps/{waferId}", (string waferId) => waferMaps.Get(waferId) is { } map
                ? Results.Json(map)
                : Results.Json(new { error = "unknown_wafer" }, statusCode: StatusCodes.Status404NotFound));
        app.MapPost("/commands/{name}", async (string name, CommandRequest request, CancellationToken cancellation) =>
        {
            var rcmd = name.ToUpperInvariant();
            if (rcmd is not ("START" or "PAUSE" or "RESUME"))
                return Results.Json(new { error = "unknown_command" }, statusCode: StatusCodes.Status404NotFound);
            return Reply(await commands.ExecuteAsync(rcmd, request.LotId ?? "", cancellation));
        });
        return app;
    }

    internal static LotPlan Plan(LotRequest request) =>
        new(request.LotId ?? "", request.Ppid ?? "", request.WaferIds ?? [], request.CarrierId ?? "", request.RecipeParameters);

    private static IResult Reply(CommandResult result) =>
        Results.Json(new { ok = result.Status == 200, error = result.Error, hcack = result.Hcack, reason = result.Reason }, statusCode: result.Status);
}
