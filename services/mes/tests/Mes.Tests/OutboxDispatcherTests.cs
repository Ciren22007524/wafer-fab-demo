using System.Net;
using Mes.Api;

namespace Mes.Tests;

public sealed class OutboxDispatcherTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeEap eap = new();
    private readonly LotService lots;
    private readonly OutboxDispatcher dispatcher;

    public OutboxDispatcherTests()
    {
        lots = database.Open(clock);
        dispatcher = new OutboxDispatcher(lots, eap.Client());
    }

    public void Dispose() => database.Dispose();

    private void RunningLotWithHold()
    {
        lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
        lots.TrackIn("LOT-0001", "1100-MAIN-ETCH", "API");
        lots.PlaceHold("LOT-0001", "FDC_OOC", "FDC", refId: "f1");
    }

    [Fact]
    public async Task Sends_register_then_pause_in_order()
    {
        RunningLotWithHold();
        Assert.Equal(2, await dispatcher.DispatchDueAsync(CancellationToken.None));
        Assert.Equal(["lots", "commands/pause"], eap.Paths);
        Assert.Contains("\"ppid\":\"ET-DEMO-A\"", eap.Requests[0].Body);
        Assert.Equal("""{"lotId":"LOT-0001"}""", eap.Requests[1].Body);
        Assert.All(lots.Outbox(), o => Assert.Equal(OutboxStatus.Done, o.Status));
        Assert.Contains("EAP_PAUSE", lots.History("LOT-0001").Select(h => h.Action));
    }

    [Fact]
    public async Task Transient_failures_back_off_and_retry()
    {
        RunningLotWithHold();
        eap.Unreachable = true;
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var register = lots.Outbox().First();
        Assert.Equal((OutboxStatus.Pending, 1, "0 eap_unreachable: connection refused"), (register.Status, register.Attempts, register.LastError));
        // 還沒到重送時間
        eap.Unreachable = false;
        Assert.Equal(0, await dispatcher.DispatchDueAsync(CancellationToken.None));
        clock.Advance(OutboxDispatcher.Backoff(0));
        eap.Reply("commands/pause", HttpStatusCode.ServiceUnavailable, """{"ok":false,"error":"equipment_offline","reason":"equipment is not connected"}""");
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        Assert.Equal([OutboxStatus.Done, OutboxStatus.Pending], lots.Outbox().Select(o => o.Status));
        clock.Advance(OutboxDispatcher.Backoff(1));
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        Assert.All(lots.Outbox(), o => Assert.Equal(OutboxStatus.Done, o.Status));
        Assert.Equal(["lots", "commands/pause", "commands/pause"], eap.Paths);
    }

    [Fact]
    public async Task Already_paused_counts_as_done_and_rejection_fails_without_retry()
    {
        RunningLotWithHold();
        eap.Reply("commands/pause", HttpStatusCode.Conflict, """{"ok":false,"error":"equipment_rejected","hcack":5,"reason":"rejected, already in desired condition"}""");
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        Assert.All(lots.Outbox(), o => Assert.Equal(OutboxStatus.Done, o.Status));

        lots.ReleaseHold("LOT-0001", lots.Holds("LOT-0001").Single().HoldId, "alice", null);
        eap.Reply("commands/resume", HttpStatusCode.Conflict, """{"ok":false,"error":"equipment_rejected","hcack":2,"reason":"cannot perform now"}""");
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var resume = lots.Outbox().Last();
        Assert.Equal((OutboxCommand.Resume, OutboxStatus.Failed), (resume.Command, resume.Status));
        Assert.Contains("cannot perform now", resume.LastError);
        Assert.Contains("EAP_RESUME_FAILED", lots.History("LOT-0001").Select(h => h.Action));
        Assert.Equal(0, await dispatcher.DispatchDueAsync(CancellationToken.None));
    }

    [Fact]
    public void Backoff_doubles_up_to_a_minute()
    {
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60], Enumerable.Range(0, 8).Select(i => OutboxDispatcher.Backoff(i).TotalSeconds));
    }

    [Fact]
    public async Task Run_loop_sends_new_items_without_waiting_for_the_poll()
    {
        using var stop = new CancellationTokenSource();
        var running = dispatcher.RunAsync(stop.Token);
        lots.CreateLot(new CreateLotRequest("LOT-0009", "FOUP-0009", null, 1, null, null));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!lots.Outbox().All(o => o.Status == OutboxStatus.Done) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await stop.CancelAsync();
        await running;
        Assert.Equal(OutboxStatus.Done, lots.Outbox().Single().Status);
    }
}
