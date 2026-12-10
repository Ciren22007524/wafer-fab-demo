using System.Text.Json;
using FabBus;

namespace Eap.Host;

internal sealed class EapRpc(CommandService commands)
{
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
            default:
                return RpcResult.Failure("unknown_operation");
        }
        var details = new { result.Status, result.Hcack, result.Reason };
        return result.Status == 200 ? RpcResult.Success(new { result.Hcack, result.Reason })
            : RpcResult.Failure(result.Error ?? "eap_rejected", details, result.Status is not (502 or 503 or 504));
    }
}
