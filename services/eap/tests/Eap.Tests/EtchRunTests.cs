using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;

namespace Eap.Tests;

public class SubstrateStateTests
{
    [Fact]
    public void E90_states_follow_the_wafer_through_the_tool()
    {
        var run = EtchRun.Create("SIM-E90", 0, ["W1"]);
        var wafer = run.Wafers[0];
        Assert.Equal((SubstrateLocationState.AtSource, SubstrateProcessingState.NeedsProcessing), (wafer.LocationState, wafer.ProcessingState));
        run.Advance(1); // LP1 → TM
        Assert.Equal((SubstrateLocationState.AtWork, SubstrateProcessingState.NeedsProcessing), (wafer.LocationState, wafer.ProcessingState));
        run.Advance(2); // TM → PM1
        Assert.Equal(SubstrateProcessingState.InProcess, wafer.ProcessingState);
        for (var tick = 3; !run.AllCompleted; tick++)
            run.Advance(tick);
        Assert.Equal((SubstrateLocationState.AtDestination, SubstrateProcessingState.Processed), (wafer.LocationState, wafer.ProcessingState));
    }

    [Fact]
    public void Tracker_keeps_arrivals_processing_and_measurement()
    {
        var tracker = new SubstrateTracker();
        var sequence = new EventSequencer("e");
        EapEvent E(string kind, string location, string? locationState = null, string? processing = null) =>
            sequence.Next("E", kind, DateTimeOffset.UnixEpoch) with
            {
                LotId = "L", WaferId = "W1", Slot = 4, Location = location,
                SubstrateLocationState = locationState, SubstrateProcessingState = processing,
            };
        tracker.Observe(E(EventKind.WaferDeparted, "LP1", "AT_WORK", "NEEDS_PROCESSING"));
        tracker.Observe(E(EventKind.WaferArrived, "TM", "AT_WORK", "NEEDS_PROCESSING"));
        tracker.Observe(E(EventKind.WaferArrived, "PM2", "AT_WORK", "IN_PROCESS"));
        tracker.Observe(E(EventKind.SubstrateProcessing, "PM2", "AT_WORK", "IN_PROCESS"));
        tracker.Observe(E(EventKind.Measurement, "PM2") with { Value = 30.4, Unit = "mTorr" });
        tracker.Observe(E(EventKind.SubstrateProcessing, "PM2", "AT_WORK", "PROCESSED"));
        tracker.Observe(sequence.Next("E", EventKind.Heartbeat, DateTimeOffset.UnixEpoch)); // 無關事件
        var history = tracker.Get("W1")!;
        Assert.Equal(("PM2", "PROCESSED", 30.4, 4), (history.Chamber, history.ProcessingState, history.Measurement!.Value, history.Slot!.Value));
        Assert.Equal(4, history.Steps.Count);
        Assert.Null(tracker.Get("W2"));
        Assert.Single(tracker.ForLot("L"));
    }
}

/// <summary>蝕刻機的晶圓搬送規則：一支手臂、兩個 chamber、晶圓回到原 slot。</summary>
public class EtchRunTests
{
    private static int RunToEnd(EtchRun run, int limit = 500)
    {
        var tick = 0;
        while (!run.AllCompleted && tick < limit)
            run.Advance(++tick);
        return tick;
    }

    [Fact]
    public void Full_foup_finishes_with_every_wafer_back_in_its_slot()
    {
        var ids = Enumerable.Range(1, 25).Select(n => $"LOT-{n:00}").ToArray();
        var run = EtchRun.Create("LOT", 0, ids);
        var processedIn = new Dictionary<string, string>();
        var tick = 0;
        while (!run.AllCompleted && tick < 500)
            foreach (var done in run.Advance(++tick).Done)
                processedIn.Add(done.WaferId, done.Chamber);

        Assert.True(run.AllCompleted);
        Assert.Equal(ids, run.Wafers.Select(w => w.Id));
        Assert.Equal(Enumerable.Range(1, 25), run.Wafers.Select(w => w.Slot));
        // 每片剛好加工一次，兩個 chamber 都有用到。
        Assert.Equal(25, processedIn.Count);
        Assert.Equal(["PM1", "PM2"], processedIn.Values.Distinct().Order());
        Assert.Null(run.OnRobot);
    }

    [Fact]
    public void Robot_moves_at_most_one_wafer_per_tick_and_chambers_hold_one_wafer()
    {
        var run = EtchRun.Create("LOT", 0, Enumerable.Range(1, 10).Select(n => $"W{n:00}").ToArray());
        for (var tick = 1; !run.AllCompleted && tick < 300; tick++)
        {
            var (moves, _) = run.Advance(tick);
            // 一次動作 = 一個「離開」加一個「到達」。
            Assert.True(moves.Count is 0 or 2);
            Assert.True(run.Wafers.Count(w => w.Stage is WaferStage.ToChamber or WaferStage.ToCarrier) <= 1);
            foreach (var chamber in EtchRun.Chambers)
                Assert.True(run.Wafers.Count(w => w.Stage == WaferStage.InChamber && w.Chamber == chamber) <= 1);
        }
        Assert.True(run.AllCompleted);
    }

    [Fact]
    public void Two_chambers_finish_faster_than_robot_alone_would_allow_with_one()
    {
        // 一片需要 4 次手臂動作 + 3 tick 加工；兩個 chamber 讓加工和搬送重疊。
        var ticks = RunToEnd(EtchRun.Create("LOT", 0, Enumerable.Range(1, 6).Select(n => $"W{n}").ToArray()));
        Assert.True(ticks < 6 * (4 + EtchRun.ProcessTicks), $"took {ticks} ticks");
    }

    [Fact]
    public void Jam_freezes_the_wafer_on_the_robot_until_cleared()
    {
        var run = EtchRun.Create("LOT", 0);
        run.Fault = "jam";
        run.Advance(1);
        Assert.True(run.Jammed);
        var held = run.OnRobot;
        for (var tick = 2; tick <= 10; tick++)
            Assert.Empty(run.Advance(tick).Moves);
        Assert.Same(held, run.OnRobot);

        run.Fault = null;
        Assert.NotEmpty(run.Advance(11).Moves);
        RunToEnd(run);
        Assert.True(run.AllCompleted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(26)]
    public void Foup_holds_1_to_25_wafers(int count) =>
        Assert.Throws<ArgumentException>(() => EtchRun.Create("LOT", 0, Enumerable.Range(1, count).Select(n => $"W{n}").ToArray()));
}
