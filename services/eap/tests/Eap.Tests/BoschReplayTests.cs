using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Tests;

/// <summary>重播模式：S1F11／S2F23／S6F1、逐片調整蝕刻時間、PAUSE 時做完目前這片、沒有量測的片。</summary>
public sealed class BoschReplayTests : IDisposable
{
    private const int Samples = 130;
    private readonly string directory = Directory.CreateTempSubdirectory("replay-").FullName;
    private readonly EquipmentProcess process;
    private readonly EquipmentHandler handler;
    private readonly List<TraceMessage> traces = [];
    private readonly List<EapEvent> events = [];
    private readonly TraceCollector collector;
    private readonly EventTranslator translator = new(EquipmentInfo.EquipmentId, new EventSequencer("e"));
    private double now;

    public BoschReplayTests()
    {
        // 第 1 批 3 片、每片 130 點、兩個感測器；第 3 片沒有量測。
        var wafers = Enumerable.Range(1, 3).Select(w => new { lot = 1, wafer = w, offset = (w - 1) * Samples, samples = Samples, depthUm = w == 3 ? (double?)null : 44.0 });
        File.WriteAllText(Path.Combine(directory, "replay.json"),
            JsonSerializer.Serialize(new { periodS = 0.2, sensors = new[] { "Pressure", "SourceRFLoadPower" }, wafers }));
        var values = Enumerable.Range(0, 3 * Samples).SelectMany(n => new[] { 0.04f, n % Samples < 10 ? 0f : 2800f }).ToArray();
        File.WriteAllBytes(Path.Combine(directory, "replay.bin"), MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

        handler = new EquipmentHandler(new EquipmentState { Communicating = true });
        process = new EquipmentProcess(handler, () => now);
        process.UseReplay(BoschReplay.Load(directory), 60, TimeSpan.FromMilliseconds(200), 2); // 每 tick 60 點
        foreach (var (rptid, vids) in EventReports.Reports)
            handler.State.Reports[rptid] = vids;
        foreach (var (ceid, rptids) in EventReports.Links)
            handler.State.Links[ceid] = rptids;
        foreach (var ceid in Ceid.All)
            handler.State.EnabledEvents.Add(ceid);
        collector = new TraceCollector(EquipmentInfo.EquipmentId, "e", traces.Add, new SecsLog("eap", TextWriter.Null));
        collector.ConfigureAsync((message, _) => Task.FromResult(handler.Handle(message, 1, 0).Reply!), default).GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(directory, true);

    private void Receive(IEnumerable<SecsMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message is { S: 6, F: 1 })
                collector.OnTrace(message, DateTimeOffset.UnixEpoch);
            else if (message is { S: 6, F: 11 })
            {
                var value = translator.FromEventReport(message, DateTimeOffset.UnixEpoch);
                collector.OnEvent(value);
                events.Add(value);
            }
        }
    }

    private void Tick(Func<bool> until)
    {
        for (var n = 0; !until(); n++)
        {
            Assert.True(n < 200, "condition not reached");
            now++;
            Receive(process.Tick(now));
        }
    }

    private void StartLot(string lotId = "BOSCH-L01")
    {
        HostCommandTests.DockVerified(process, handler, [1, 2, 3], "FOUP-B");
        handler.State.LoadPort.Carrier!.ContentMap = Enumerable.Range(1, LoadPort.Slots)
            .Select(slot => slot <= 3 ? (lotId, $"{lotId}-{slot:00}") : ("", "")).ToArray();
        Assert.Null(CreateJob());
        Receive(handler.Handle(new SecsMessage(14, 9, true)
        {
            SecsItem = L(A(""), A(ControlJobAttribute.ObjectType), L(L(A(ControlJobAttribute.ObjId), A("CJ")),
                L(A(ControlJobAttribute.ProcessingCtrlSpec), L(A("PJ"))), L(A(ControlJobAttribute.StartMethod), Boolean(true)))),
        }, 1, 0).After!);
    }

    private string? CreateJob(string ppid = BoschReplay.Ppid)
    {
        var ack = handler.Handle(new SecsMessage(16, 11, true)
        {
            SecsItem = L(U4(0), A("PJ"), B(13), L(L(A("FOUP-B"), L(U1(1), U1(2), U1(3)))), L(U1(1), A(ppid), L()), Boolean(true), L()),
        }, 1, 0).Reply!.SecsItem![1];
        return ack[0].FirstValue<bool>() ? null : ack[1][0][1].GetString();
    }

    private byte Command(string rcmd, params (string Name, Item Value)[] parameters)
    {
        var result = handler.Handle(new SecsMessage(2, 41, true) { SecsItem = L(A(rcmd), L(parameters.Select(p => L(A(p.Name), p.Value)))) }, 1, 0);
        Receive(result.After ?? []);
        return result.Reply!.SecsItem![0].FirstValue<byte>();
    }

    private bool Returned(int count) => events.Count(e => e.Kind == EventKind.WaferArrived && e.Location == EtchRun.LoadPort) >= count;
    private EapEvent Depth(int wafer) => events.Single(e => e.Kind == EventKind.Metrology && e.Slot == wafer);

    [Fact]
    public void Every_sample_is_collected_and_each_wafer_ends_with_a_marker()
    {
        Assert.Equal(["Pressure", "SourceRFLoadPower"], collector.Sensors);
        StartLot();
        Tick(() => process.Run is null);
        foreach (var wafer in new[] { 1, 2, 3 })
        {
            var mine = traces.Where(t => t.WaferId == $"BOSCH-L01-{wafer:00}").ToArray();
            Assert.Equal(TraceMessage.End, mine[^1].Kind);
            Assert.Equal((wafer, "PM1", BoschReplay.Ppid), (mine[^1].Slot!.Value, mine[^1].Chamber, mine[^1].Ppid));
            Assert.All(mine[..^1], t => Assert.Equal(TraceMessage.Data, t.Kind));
            Assert.Equal(Enumerable.Range(0, Samples).Select(n => Math.Round(n * 0.2, 2)), mine[..^1].SelectMany(t => t.T!));
            Assert.All(mine[..^1].SelectMany(t => t.Values!), row => Assert.Equal(0.04f, row[0]));
        }
        Assert.Equal(traces.Select((_, i) => (long)i + 1), traces.Select(t => t.Seq));
        // 第 3 片資料集沒有量測；重播模式也不送假的壓力量測與晶圓圖。
        Assert.Equal([1, 2], events.Where(e => e.Kind == EventKind.Metrology).Select(e => e.Slot!.Value));
        Assert.DoesNotContain(events, e => e.Kind is EventKind.Measurement or EventKind.WaferMapReady);
        Assert.Equal(44.0, Depth(1).Value!.Value, 3);
    }

    [Fact]
    public void Etch_time_adjustment_applies_to_the_next_wafer_only()
    {
        StartLot();
        Tick(() => process.Run!.Wafers[0].Stage == WaferStage.InChamber);
        Assert.Equal(HcAck.Ok, Command(Rcmd.AdjustEtchTime, ("LOTID", A("BOSCH-L01")), ("PM1.EtchTimeS", F8(612))));
        Assert.Equal(HcAck.InvalidParameter, Command(Rcmd.AdjustEtchTime, ("LOTID", A("BOSCH-L01")), ("PM1.EtchTimeS", F8(700)))); // 超過 ±10%
        Assert.Equal(HcAck.CannotPerformNow, Command(Rcmd.AdjustEtchTime, ("LOTID", A("OTHER")), ("PM1.EtchTimeS", F8(612))));
        Tick(() => process.Run!.Wafers[2].Stage == WaferStage.InChamber);
        Assert.Equal((600.0, 44.0), (Depth(1).EtchTimeS!.Value, Math.Round(Depth(1).Value!.Value, 2)));
        Assert.Equal((612.0, 44.88), (Depth(2).EtchTimeS!.Value, Math.Round(Depth(2).Value!.Value, 2)));
        Assert.Equal(HcAck.CannotPerformNow, Command(Rcmd.AdjustEtchTime, ("LOTID", A("BOSCH-L01")), ("PM1.EtchTimeS", F8(612)))); // 沒有下一片
    }

    [Fact]
    public void Pause_finishes_the_wafer_in_the_chamber_but_starts_no_other()
    {
        StartLot();
        Tick(() => process.Run!.Wafers[0].Stage == WaferStage.InChamber);
        Assert.Equal(HcAck.Ok, Command(Rcmd.Pause));
        Tick(() => Returned(1));
        for (var n = 0; n < 20; n++)
            Tick(((Func<int, Func<bool>>)(start => () => now > start))((int)now));
        Assert.Equal([WaferStage.Returned, WaferStage.InCarrier, WaferStage.InCarrier], process.Run!.Wafers.Select(w => w.Stage));
        Assert.Equal(HcAck.Ok, Command(Rcmd.Resume));
        Tick(() => process.Run is null);
        Assert.True(Returned(3));
    }

    [Fact]
    public void Pause_on_the_last_wafer_keeps_the_lot_open_until_resume()
    {
        StartLot();
        Tick(() => process.Run!.Wafers[2].Stage == WaferStage.InChamber);
        Command(Rcmd.Pause);
        Tick(() => Returned(3));
        now++;
        Receive(process.Tick(now));
        Assert.DoesNotContain(events, e => e.Kind == EventKind.ProcessCompleted);
        Command(Rcmd.Resume);
        Tick(() => process.Run is null);
        Assert.Contains(events, e => e.Kind == EventKind.ProcessCompleted);
    }

    [Fact]
    public void Fault_changes_only_main_etch_samples_of_wafers_started_after_it()
    {
        StartLot();
        Tick(() => process.Run!.Wafers[0].Stage == WaferStage.InChamber);
        process.Fault = "pressure-high";
        Tick(() => process.Run!.Wafers[2].Stage == WaferStage.InChamber);
        float[] Pressure(int wafer) => traces.Where(t => t.WaferId == $"BOSCH-L01-{wafer:00}" && t.Kind == TraceMessage.Data)
            .SelectMany(t => t.Values!).Select(row => row[0]).ToArray();
        Assert.All(Pressure(1), value => Assert.Equal(0.04f, value));
        Assert.All(Pressure(2)[..10], value => Assert.Equal(0.04f, value)); // 還沒有電漿
        Assert.All(Pressure(2)[10..], value => Assert.Equal(0.042f, value, 5));
    }

    [Theory]
    [InlineData("LOT-1", BoschReplay.Ppid, "no BOSCH data for slot 1")]
    [InlineData("BOSCH-L09", BoschReplay.Ppid, "no BOSCH data for slot 1")]
    [InlineData("BOSCH-L01-R2", "ET-DEMO-A", "only BOSCH-DSIE can be replayed")]
    public void Jobs_without_replay_data_are_rejected(string lotId, string ppid, string reason)
    {
        HostCommandTests.DockVerified(process, handler, [1, 2, 3], "FOUP-B");
        handler.State.LoadPort.Carrier!.ContentMap = Enumerable.Range(1, LoadPort.Slots).Select(slot => (lotId, $"W{slot}")).ToArray();
        Assert.Contains(reason, CreateJob(ppid));
    }

    [Fact]
    public void Trace_request_is_validated()
    {
        byte Send(string id, string period, uint total, uint group, params uint[] svids) => handler.Handle(new SecsMessage(2, 23, true)
        {
            SecsItem = L(A(id), A(period), U4(total), U4(group), L(svids.Select(s => U4(s)))),
        }, 1, 0).Reply!.SecsItem!.FirstValue<byte>();
        Assert.Equal(4, Send("T", "00000020", 100, 10, 9999));
        Assert.Equal(3, Send("T", "00000030", 100, 10, Svid.SensorBase)); // 0.3 秒不是 0.2 秒的倍數
        Assert.Equal(5, Send("T", "00000020", 100, 0, Svid.SensorBase));
        Assert.Equal(0, Send("T", "00000100", 100, 10, Svid.SensorBase));
        Assert.Equal(0, Send("T", "00000100", 0, 0, Svid.SensorBase));
        Assert.DoesNotContain("T", handler.State.Traces.Keys);
    }

    [Theory]
    [InlineData(0.2, "00000020")]
    [InlineData(1, "00000100")]
    [InlineData(3661.5, "01010150")]
    public void Trace_period_round_trips(double seconds, string text)
    {
        Assert.Equal(text, TracePeriod.Format(seconds));
        Assert.Equal(seconds, TracePeriod.Parse(text)!.Value, 6);
        Assert.Null(TracePeriod.Parse(seconds.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Only_r2r_may_adjust_etch_time_and_only_mes_may_run_lots()
    {
        Assert.True(EapRpc.Allowed("r2r", EapRpc.AdjustEtchTime));
        Assert.False(EapRpc.Allowed("mes", EapRpc.AdjustEtchTime));
        Assert.True(EapRpc.Allowed("mes", "process.pause"));
        Assert.False(EapRpc.Allowed("r2r", "process.pause"));
    }
}
