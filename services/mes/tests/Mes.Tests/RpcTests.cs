using System.Text.Json;
using FabBus;
using Mes.Api;

namespace Mes.Tests;

public sealed class RpcTests
{
    private static Uri Url(string user) => new(AmqpFactAttribute.Url(user));
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const string EapQueue = "eap.ETCH-DEMO-01.commands";

    [AmqpFact]
    public async Task Round_trip_deduplication_caller_check_and_timeout()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var calls = 0;
        var server = await StartAsync("mes", "mes.rpc", "dispatch",
            (_, _, _) => Task.FromResult(RpcResult.Success(new { count = ++calls })), stop.Token);
        try
        {
            var id = Guid.NewGuid().ToString();
            var client = new RpcClient(Url("dispatch"));
            var first = await client.CallAsync("mes.rpc", "check", new { }, Timeout, stop.Token, id);
            var repeat = await client.CallAsync("mes.rpc", "check", new { }, Timeout, stop.Token, id);
            Assert.Equal(1, first.GetProperty("result").GetProperty("count").GetInt32());
            Assert.Equal(first.GetRawText(), repeat.GetRawText());
            var admin = new RpcClient(Url("fab-admin"));
            var denied = await admin.CallAsync("mes.rpc", "check", new { }, Timeout, stop.Token, id);
            Assert.Equal("forbidden", denied.GetProperty("error").GetString());
            await Assert.ThrowsAsync<TimeoutException>(() =>
                admin.CallAsync("r2r.rpc", "test.no-consumer", new { }, TimeSpan.FromMilliseconds(500), stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await server;
        }
    }

    [AmqpFact]
    public async Task Dispatch_tracks_in_and_outbox_retries_in_order_over_rpc()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var database = new TempDatabase();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lots = database.Open(clock);
        lots.CreateLot(new("LOT-0001", "FOUP-0001", null, 3, null, null));
        var eap = new EapRpcCommands(new RpcClient(Url("mes")));
        var dispatcher = new OutboxDispatcher(lots, eap);
        var calls = new List<string>();
        var pauseAttempts = 0;
        var eapServer = await StartAsync("eap", EapQueue, "mes", (operation, _, _) =>
        {
            calls.Add(operation);
            var result = operation == "process.pause"
                ? ++pauseAttempts == 1
                    ? RpcResult.Failure("equipment_offline", new { status = 503 }, remember: false)
                    : RpcResult.Failure("equipment_rejected", new { status = 409, hcack = 5 })
                : RpcResult.Success(new { hcack = 0 });
            return Task.FromResult(result);
        }, stop.Token);
        var handler = new MesRpc(lots, new TrackInService(lots, eap, null, null));
        var mesServer = await StartAsync("mes", "mes.rpc", "dispatch", handler.HandleAsync, stop.Token);
        try
        {
            var dispatch = new RpcClient(Url("dispatch"));
            var queued = await dispatch.CallAsync("mes.rpc", "lot.list", new { state = "WAITING" }, Timeout, stop.Token);
            Assert.Equal("LOT-0001", queued.GetProperty("result")[0].GetProperty("lotId").GetString());
            await dispatcher.DispatchDueAsync(stop.Token);
            var started = await dispatch.CallAsync("mes.rpc", "lot.track-in", new { lotId = "LOT-0001" }, Timeout, stop.Token);
            Assert.Equal("RUNNING", started.GetProperty("result").GetProperty("state").GetString());
            lots.PlaceHold("LOT-0001", "FDC_OOC", "FDC", refId: "rpc-hold");
            await dispatcher.DispatchDueAsync(stop.Token);
            Assert.Equal(OutboxStatus.Pending, lots.Outbox().Last().Status);
            lots.ReleaseHold("LOT-0001", lots.Holds("LOT-0001").Single().HoldId, "operator", null);
            clock.Advance(OutboxDispatcher.Backoff(0));
            await dispatcher.DispatchDueAsync(stop.Token);
            Assert.All(lots.Outbox(), item => Assert.Equal(OutboxStatus.Done, item.Status));
            Assert.Equal(["lot.register", "lot.register", "process.start", "process.pause", "process.pause", "process.resume"], calls);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(mesServer, eapServer);
        }
    }

    private static async Task<Task> StartAsync(string user, string queue, string caller,
        Func<string, JsonElement, CancellationToken, Task<RpcResult>> handler, CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new RpcServer(Url(user), queue, new HashSet<string> { caller }, handler,
            message => { if (message.StartsWith("RPC ready:", StringComparison.Ordinal)) ready.TrySetResult(); });
        var running = server.RunAsync(cancellation);
        await ready.Task.WaitAsync(cancellation);
        return running;
    }
}
