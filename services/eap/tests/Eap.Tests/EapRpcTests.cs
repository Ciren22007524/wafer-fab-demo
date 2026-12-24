using Eap.Contracts;
using Eap.Host;
using FabBus;

namespace Eap.Tests;

public sealed class EapRpcTests
{
    [AmqpFact]
    public async Task Registers_a_lot_over_rpc_and_returns_command_errors()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var log = new SecsLog("test", TextWriter.Null);
        var events = new MemorySink();
        var sequence = new EventSequencer("rpc-test");
        var link = new EquipmentLink(new EapOptions(), log, events, sequence);
        var eap = new EapRpc(new CommandService(link, events, sequence, log));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string queue = "eap.ETCH-DEMO-01.commands";
        var server = new RpcServer(new Uri(AmqpFactAttribute.Url("eap")), queue, new HashSet<string> { "mes" },
            eap.HandleAsync, message => { if (message.StartsWith("RPC ready:", StringComparison.Ordinal)) ready.TrySetResult(); });
        var running = server.RunAsync(stop.Token);
        try
        {
            await ready.Task.WaitAsync(stop.Token);
            var client = new RpcClient(new Uri(AmqpFactAttribute.Url("mes")));
            var timeout = TimeSpan.FromSeconds(5);
            var registered = await client.CallAsync(queue, "lot.register",
                new { lotId = "RPC-1", carrierId = "FOUP-RPC-1", ppid = "ET-DEMO-A", waferIds = new[] { "RPC-1-01" } },
                timeout, stop.Token);
            Assert.True(registered.GetProperty("ok").GetBoolean());
            Assert.Equal(0, registered.GetProperty("result").GetProperty("hcack").GetInt32());
            var offline = await client.CallAsync(queue, "process.start", new { lotId = "RPC-1" }, timeout, stop.Token);
            Assert.Equal("equipment_offline", offline.GetProperty("error").GetString());
            Assert.Equal(503, offline.GetProperty("detail").GetProperty("status").GetInt32());
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }
}
