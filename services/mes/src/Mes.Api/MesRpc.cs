using System.Text.Json;
using FabBus;
using RabbitMQ.Client.Exceptions;

namespace Mes.Api;

internal sealed class EapRpcCommands(RpcClient client) : IEapCommands
{
    public Task<EapReply> RegisterAsync(string payload, CancellationToken cancellation, string? commandId = null, string? equipmentId = null) =>
        SendAsync("lot.register", JsonSerializer.Deserialize<JsonElement>(payload), commandId, equipmentId, cancellation);

    public Task<EapReply> CommandAsync(string command, string lotId, CancellationToken cancellation, string? commandId = null, string? equipmentId = null) =>
        SendAsync($"process.{command.ToLowerInvariant()}", new { lotId }, commandId, equipmentId, cancellation);

    private async Task<EapReply> SendAsync(string operation, object args, string? commandId, string? equipmentId, CancellationToken cancellation)
    {
        try
        {
            var reply = await client.CallAsync($"eap.{equipmentId ?? Routes.EtchDemo.Steps[0].EquipmentId}.commands", operation, args, TimeSpan.FromSeconds(30), cancellation, commandId);
            if (reply.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                var result = reply.GetProperty("result");
                return new(200, null, Number(result, "hcack"), Text(result, "reason"));
            }
            reply.TryGetProperty("detail", out var detail);
            return new(Number(detail, "status") ?? 502, Text(reply, "error"), Number(detail, "hcack"), Text(detail, "reason"));
        }
        catch (Exception error) when (error is TimeoutException or RabbitMQClientException or IOException
            or JsonException or KeyNotFoundException)
        {
            return new(0, "eap_unreachable", null, error.Message);
        }
    }

    private static int? Number(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var number)
        && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var result) ? result : null;

    internal static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var text)
        && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
}

internal sealed class R2rRpcAdvisor(RpcClient client) : IR2rAdvisor
{
    public async Task<R2rAdvice> RecommendAsync(Lot lot, RouteStep step, CancellationToken cancellation)
    {
        try
        {
            var reply = await client.CallAsync("r2r.rpc", "recommendation.get", R2rPayload.Request(lot, step),
                TimeSpan.FromSeconds(5), cancellation);
            return reply.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && reply.TryGetProperty("result", out var result) ? R2rPayload.Parse(result)
                : R2rAdvice.Unavailable(EapRpcCommands.Text(reply, "error") ?? "invalid R2R reply");
        }
        catch (Exception error) when (error is TimeoutException or RabbitMQClientException or IOException or JsonException)
        {
            return R2rAdvice.Unavailable($"R2R unreachable: {error.Message}");
        }
    }
}

internal sealed class MesRpc(LotService lots, TrackInService trackIn)
{
    public async Task<RpcResult> HandleAsync(string operation, JsonElement args, CancellationToken cancellation)
    {
        try
        {
            switch (operation)
            {
                case "lot.list":
                    return RpcResult.Success(lots.ListLots(EapRpcCommands.Text(args, "state")).Select(lot => MesApi.View(lots, lot)).ToArray());
                case "route.list": return RpcResult.Success(Routes.All.Values);
                case "outbox.list": return RpcResult.Success(lots.Outbox(EapRpcCommands.Text(args, "status")));
                case "lot.prepare":
                    var target = EapRpcCommands.Text(args, "equipmentId");
                    var prepareLot = EapRpcCommands.Text(args, "lotId");
                    if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(prepareLot))
                        return RpcResult.Failure("invalid_request");
                    var reply = await trackIn.PrepareAsync(prepareLot, target, cancellation);
                    return reply.Ok ? RpcResult.Success(new { equipmentId = target })
                        : RpcResult.Failure("eap_rejected", new { status = reply.Status, eap = reply }, !reply.Transient);
                case "lot.track-in":
                    var lotId = EapRpcCommands.Text(args, "lotId");
                    if (string.IsNullOrWhiteSpace(lotId))
                        return RpcResult.Failure("invalid_request");
                    var result = await trackIn.RunAsync(lotId, cancellation, EapRpcCommands.Text(args, "equipmentId"));
                    return result.Lot is { } lot ? RpcResult.Success(MesApi.View(lots, lot))
                        : RpcResult.Failure("eap_rejected", new { status = result.Status, eap = result.Eap }, !result.Eap.Transient);
                default: return RpcResult.Failure("unknown_operation");
            }
        }
        catch (MesException error)
        {
            return RpcResult.Failure(error.Error, new { status = error.Status, reason = error.Message });
        }
    }
}
