using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Tests;

/// <summary>R2R 的機台端：process job 帶配方參數（PRRECIPEMETHOD=2）、integrated metrology 回報深度與實際蝕刻時間。</summary>
public class RecipeTuningTests
{
    private static (EquipmentProcess Process, EquipmentHandler Handler) Docked(params int[] slots)
    {
        var handler = new EquipmentHandler(new EquipmentState { Communicating = true });
        var process = new EquipmentProcess(handler, () => 0);
        foreach (var (rptid, vids) in EventReports.Reports)
            handler.State.Reports[rptid] = vids;
        foreach (var (ceid, rptids) in EventReports.Links)
            handler.State.Links[ceid] = rptids;
        foreach (var ceid in Ceid.All)
            handler.State.EnabledEvents.Add(ceid);
        HostCommandTests.DockVerified(process, handler, slots, "FOUP-R2R");
        return (process, handler);
    }

    private static SecsMessage ProcessJob(string id, byte method, params (string Name, Item Value)[] parameters) => new(16, 11, true)
    {
        SecsItem = L(U4(0), A(id), B(13), L(L(A("FOUP-R2R"), L(U1(1), U1(2)))),
            L(U1(method), A("ET-DEMO-A"), L(parameters.Select(p => L(A(p.Name), p.Value)))), Boolean(true), L()),
    };

    private static SecsMessage ControlJob(string id, string processJob) => new(14, 9, true)
    {
        SecsItem = L(A(""), A(ControlJobAttribute.ObjectType), L(
            L(A(ControlJobAttribute.ObjId), A(id)),
            L(A(ControlJobAttribute.ProcessingCtrlSpec), L(A(processJob))),
            L(A(ControlJobAttribute.StartMethod), Boolean(true)))),
    };

    private static (bool Ok, string? Error) Acka(HandlerResult result)
    {
        var ack = result.Reply!.SecsItem![1];
        return (ack[0].FirstValue<bool>(), ack[1].Count > 0 ? ack[1][0][1].GetString() : null);
    }

    [Fact]
    public void Process_job_accepts_etch_times_within_ten_percent_of_the_recipe()
    {
        var (_, handler) = Docked(1, 2);
        Assert.Equal((true, null), Acka(handler.Handle(ProcessJob("PJ-OK", 2, ("PM1.EtchTimeS", F8(52.5)), ("PM2.EtchTimeS", F4(46f))), 1, 0)));
        Assert.Equal(new Dictionary<string, double> { ["PM1.EtchTimeS"] = 52.5, ["PM2.EtchTimeS"] = 46 },
            handler.State.ProcessJobs["PJ-OK"].RecipeParameters);

        Assert.Contains("outside 45–55", Acka(handler.Handle(ProcessJob("PJ-HIGH", 2, ("PM1.EtchTimeS", F8(55.5))), 2, 0)).Error);
        Assert.Contains("unknown recipe parameter", Acka(handler.Handle(ProcessJob("PJ-NAME", 2, ("PM3.EtchTimeS", F8(50))), 3, 0)).Error);
        Assert.Contains("unknown recipe parameter", Acka(handler.Handle(ProcessJob("PJ-RF", 2, ("PM1.RfPowerW", F8(800))), 4, 0)).Error);
        Assert.Contains("F4 or F8", Acka(handler.Handle(ProcessJob("PJ-TYPE", 2, ("PM1.EtchTimeS", A("50"))), 5, 0)).Error);
        Assert.Contains("takes no recipe parameters", Acka(handler.Handle(ProcessJob("PJ-M1", 1, ("PM1.EtchTimeS", F8(50))), 6, 0)).Error);
        Assert.False(handler.State.ProcessJobs.ContainsKey("PJ-HIGH"));
    }

    [Fact]
    public void Metrology_reports_depth_with_the_tuned_or_nominal_etch_time()
    {
        var (process, handler) = Docked(1, 2);
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        Assert.True(Acka(handler.Handle(ProcessJob("PJ-T", 2, ("PM1.EtchTimeS", F8(54))), 1, 0)).Ok);
        var events = handler.Handle(ControlJob("CJ-T", "PJ-T"), 2, 0).After!.ToList();
        for (var t = 1; t < 100 && process.Run is not null; t++)
            events.AddRange(process.Tick(t));
        var metrology = events.Select(m => translator.FromEventReport(m, DateTimeOffset.UnixEpoch))
            .Where(e => e.Kind == EventKind.Metrology).ToDictionary(e => e.Location!);

        Assert.Equal(2, metrology.Count);
        var pm1 = metrology["PM1"];
        var pm2 = metrology["PM2"];
        Assert.Equal(("ET-DEMO-A", "nm", 54.0), (pm1.Ppid, pm1.Unit, pm1.EtchTimeS!.Value));
        Assert.Equal(50.0, pm2.EtchTimeS); // 沒有帶 PM2 的參數：用配方的 etchTimeS
        // 第一片：PM1 10 nm/s × 54 s、PM2 9.85 nm/s × 50 s，加上 σ 2.5 nm 的雜訊。
        Assert.InRange(pm1.Value!.Value, 540 - 10, 540 + 10);
        Assert.InRange(pm2.Value!.Value, 492.5 - 10, 492.5 + 10);
        Assert.Equal(1, process.Etch.WafersSinceClean("PM1"));
    }

    [Fact]
    public void Chambers_age_and_recover_after_cleaning()
    {
        var model = new EtchModel();
        var first = model.Process("W-1", "PM1", "ET-DEMO-A", 50, null);
        for (var i = 0; i < 99; i++)
            model.Process($"W-{i + 2}", "PM1", "ET-DEMO-A", 50, null);
        Assert.Equal(100, model.WafersSinceClean("PM1"));
        Assert.Equal(10.0 * (1 - 0.04), model.Rate("PM1", null), 6);
        Assert.Equal(10.0 * 0.96 * 0.93, model.Rate("PM1", "etch-rate"), 6);
        Assert.Equal(9.85, model.Rate("PM2", "etch-rate"), 6); // etch-rate 只影響 PM1
        Assert.True(model.Clean("PM1"));
        Assert.False(model.Clean("PM9"));
        Assert.Equal(first, new EtchModel().Process("W-1", "PM1", "ET-DEMO-A", 50, null)); // 同一片的雜訊固定
        Assert.Equal(0, model.WafersSinceClean("PM1"));
    }
}
