using System.Text.Json;
using FabBus;

namespace Eap.Host;

internal sealed class EapRpc(CommandService commands)
{
    public const string AdjustEtchTime = "process.adjust-etch-time";

    /// <summary>批次登記、開工、暫停只有 MES 能要求；調整蝕刻時間只有 R2R 能要求。</summary>
    public static bool Allowed(string user, string operation) => user == (operation == AdjustEtchTime ? "r2r" : "mes");

    private sealed record AdjustRequest(string? LotId, Dictionary<string, double>? Parameters);

    public async Task<RpcResult> HandleAsync(string operation, JsonElement args, CancellationToken cancellation)
    {
        CommandResult result;
        switch (operation)
        {
            case "lot.register":
                result = commands.RegisterLot(CommandApi.Plan(args.Deserialize<CommandApi.LotRequest>(RpcServer.Json)!));
                break;
            case "process.start":
            case "process.pause":
            case "process.resume":
                var request = args.Deserialize<CommandApi.CommandRequest>(RpcServer.Json)!;
                result = await commands.ExecuteAsync(operation["process.".Length..].ToUpperInvariant(), request.LotId ?? "", cancellation);
                break;
            case AdjustEtchTime:
                var adjust = args.Deserialize<AdjustRequest>(RpcServer.Json)!;
                result = await commands.AdjustEtchTimeAsync(adjust.LotId ?? "", adjust.Parameters ?? [], cancellation);
                break;
            default:
                return RpcResult.Failure("unknown_operation");
        }
        var details = new { result.Status, result.Hcack, result.Reason };
        return result.Status == 200 ? RpcResult.Success(new { result.Hcack, result.Reason })
            : RpcResult.Failure(result.Error ?? "eap_rejected", details, result.Status is not (502 or 503 or 504));
    }
}
