using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Tests;

/// <summary>S2F41 狀態機與 HCACK（不經 socket）。</summary>
public class HostCommandTests
{
    private static (EquipmentProcess Process, EquipmentHandler Handler) Create()
    {
        var handler = new EquipmentHandler(new EquipmentState { Communicating = true });
        return (new EquipmentProcess(handler, () => 0), handler);
    }

    private static SecsMessage Command(string rcmd, Item? parameters = null) =>
        new(2, 41, true) { SecsItem = L(A(rcmd), parameters ?? L()) };

    private static SecsMessage Start(string lotId = "SIM-CMD", string ppid = "ET-DEMO-A") => Command(Rcmd.Start, L(
        L(A("LOTID"), A(lotId)), L(A("PPID"), A(ppid)), L(A("WAFERIDS"), L(A($"{lotId}-01"), A($"{lotId}-02"), A($"{lotId}-03")))));

    private static byte Hcack(HandlerResult result) => result.Reply!.SecsItem![0].FirstValue<byte>();

    private static SecsMessage CarrierAction(string action, string carrierId, byte port = LoadPort.PortId) =>
        new(3, 17, true) { SecsItem = L(U4(0), A(action), A(carrierId), U1(port), L()) };

    private static byte Caack(HandlerResult result) => result.Reply!.SecsItem![0].FirstValue<byte>();

    /// <summary>E87：放上 FOUP，host 依序確認 carrier ID 與 slot map，之後才能 START。</summary>
    internal static void DockVerified(EquipmentProcess process, EquipmentHandler handler, IEnumerable<int> slots, string carrierId = "FOUP-0001")
    {
        process.PlaceCarrier(carrierId, slots);
        process.Tick(0); // 讀 ID
        Assert.Equal(CaAck.Ok, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, carrierId), 90, 0)));
        process.Tick(0); // 掃描 slot map
        Assert.Equal(CaAck.Ok, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, carrierId), 91, 0)));
        Assert.True(handler.State.LoadPort.Carrier!.ReadyToProcess);
    }

    [Fact]
    public void State_machine_returns_hcack_codes()
    {
        var (process, handler) = Create();
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Start(), 0, 0))); // 沒有 FOUP
        DockVerified(process, handler, [1, 2, 3]);
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Command(Rcmd.Pause), 1, 0)));
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Command(Rcmd.Resume), 2, 0)));
        var started = handler.Handle(Start(), 3, 0);
        Assert.Equal(HcAck.Ok, Hcack(started));
        Assert.NotNull(started.After); // 未啟用事件時沒有要送的 S6F11
        Assert.Equal(["SIM-CMD-01", "SIM-CMD-02", "SIM-CMD-03"], process.Run!.Wafers.Select(w => w.Id));
        Assert.Equal(HcAck.AlreadyInState, Hcack(handler.Handle(Start(), 4, 0)));
        Assert.Equal(HcAck.Ok, Hcack(handler.Handle(Command(Rcmd.Pause), 5, 0)));
        Assert.Equal(ProcessState.Paused, handler.State.ProcessState);
        Assert.Equal(HcAck.AlreadyInState, Hcack(handler.Handle(Command(Rcmd.Pause), 6, 0)));
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Start(), 7, 0)));
        // 暫停中不移動。
        var stages = process.Run.Wafers.Select(w => w.Stage).ToArray();
        process.Tick(1);
        Assert.Equal(stages, process.Run.Wafers.Select(w => w.Stage));
        Assert.Equal(HcAck.Ok, Hcack(handler.Handle(Command(Rcmd.Resume), 8, 0)));
        Assert.Equal(HcAck.AlreadyInState, Hcack(handler.Handle(Command(Rcmd.Resume), 9, 0)));
        Assert.Equal(HcAck.InvalidCommand, Hcack(handler.Handle(Command("STOP"), 10, 0)));
    }

    [Fact]
    public void Start_rejected_in_alarm_with_bad_parameters_or_unknown_recipe()
    {
        var (process, handler) = Create();
        var missing = handler.Handle(Command(Rcmd.Start, L(L(A("LOTID"), A("SIM-X")))), 1, 0);
        Assert.Equal(HcAck.InvalidParameter, Hcack(missing));
        var cpacks = missing.Reply!.SecsItem![1].Items.ToDictionary(p => p[0].GetString(), p => p[1].FirstValue<byte>());
        Assert.Equal(CpAck.NameDoesNotExist, cpacks["PPID"]);
        Assert.Equal(CpAck.NameDoesNotExist, cpacks["WAFERIDS"]);
        Assert.Equal(HcAck.NoSuchObject, Hcack(handler.Handle(Start(ppid: "ET-UNKNOWN"), 2, 0)));

        // FOUP 最多 25 片，超過就是格式錯誤。
        var tooMany = handler.Handle(Command(Rcmd.Start, L(L(A("LOTID"), A("SIM-X")), L(A("PPID"), A("ET-DEMO-A")),
            L(A("WAFERIDS"), L(Enumerable.Range(1, 26).Select(n => A($"W{n:00}")))))), 3, 0);
        Assert.Equal(HcAck.InvalidParameter, Hcack(tooMany));
        Assert.Equal(CpAck.IllegalFormat, tooMany.Reply!.SecsItem![1][0][1].FirstValue<byte>());

        handler.State.ProcessState = ProcessState.Alarm;
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Start(), 4, 0)));
        Assert.Null(process.Run);
    }

    [Fact]
    public void Full_foup_of_25_wafers_starts()
    {
        var (process, handler) = Create();
        DockVerified(process, handler, Enumerable.Range(1, 25));
        var ids = Enumerable.Range(1, 25).Select(n => $"SIM-FULL-{n:00}").ToArray();
        var started = handler.Handle(Command(Rcmd.Start, L(L(A("LOTID"), A("SIM-FULL")), L(A("PPID"), A("ET-DEMO-A")),
            L(A("WAFERIDS"), L(ids.Select(id => A(id)))))), 1, 0);
        Assert.Equal(HcAck.Ok, Hcack(started));
        Assert.Equal(Enumerable.Range(1, 25), process.Run!.Wafers.Select(w => w.Slot));
    }

    [Fact]
    public void Wafers_follow_the_slot_map_and_carrier_completes_after_the_run()
    {
        var (process, handler) = Create();
        DockVerified(process, handler, [2, 5, 9]);
        Assert.Equal(HcAck.InvalidParameter, Hcack(handler.Handle(Command(Rcmd.Start, L(L(A("LOTID"), A("SIM-MAP")), L(A("PPID"), A("ET-DEMO-A")),
            L(A("WAFERIDS"), L(A("W1"), A("W2"))))), 1, 0))); // 2 個片號、3 格有片
        Assert.Equal(HcAck.Ok, Hcack(handler.Handle(Start("SIM-MAP"), 2, 0)));
        Assert.Equal([2, 5, 9], process.Run!.Wafers.Select(w => w.Slot));
        var carrier = handler.State.LoadPort.Carrier!;
        Assert.Equal(CarrierAccessStatus.InAccess, carrier.AccessStatus);
        // 處理中不能取消。
        Assert.Equal(CaAck.CannotPerformNow, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.CancelCarrier, "FOUP-0001"), 3, 0)));
        for (var t = 1; t < 100 && process.Run is not null; t++)
            process.Tick(t);
        Assert.Null(process.Run);
        Assert.Equal(CarrierAccessStatus.CarrierComplete, carrier.AccessStatus);
        Assert.Equal(PortTransferState.ReadyToUnload, handler.State.LoadPort.TransferState);
        process.RemoveCarrier();
        Assert.Equal(PortTransferState.ReadyToLoad, handler.State.LoadPort.TransferState);
        Assert.Null(handler.State.LoadPort.Carrier);
    }

    private static SecsMessage CreateProcessJob(string id, string carrierId, byte[] slots, string ppid = "ET-DEMO-A") => new(16, 11, true)
    {
        SecsItem = L(U4(0), A(id), B(13), L(L(A(carrierId), L(slots.Select(s => U1(s))))), L(U1(1), A(ppid), L()), Boolean(true), L()),
    };

    private static SecsMessage CreateControlJob(string id, params string[] processJobs) => new(14, 9, true)
    {
        SecsItem = L(A(""), A(ControlJobAttribute.ObjectType), L(
            L(A(ControlJobAttribute.ObjId), A(id)),
            L(A(ControlJobAttribute.ProcessingCtrlSpec), L(processJobs.Select(j => A(j)))),
            L(A(ControlJobAttribute.StartMethod), Boolean(true)))),
    };

    private static bool Acka(HandlerResult result) => result.Reply!.SecsItem![1][0].FirstValue<bool>();
    private static byte Objack(HandlerResult result) => result.Reply!.SecsItem![2][0].FirstValue<byte>();

    [Fact]
    public void Control_job_runs_process_jobs_in_order_with_content_map_ids()
    {
        var (process, handler) = Create();
        process.PlaceCarrier("FOUP-J", [1, 2, 3, 4]);
        process.Tick(0);
        handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-J"), 1, 0);
        process.Tick(0);
        var content = Enumerable.Range(1, LoadPort.Slots).Select(slot => slot <= 4 ? L(A("LOT-J"), A($"J-{slot:00}")) : L(A(""), A("")));
        var proceed = new SecsMessage(3, 17, true)
        {
            SecsItem = L(U4(0), A(Contracts.CarrierAction.ProceedWithCarrier), A("FOUP-J"), U1(1), L(L(A(CarrierAttribute.ContentMap), L(content)))),
        };
        Assert.Equal(CaAck.Ok, Caack(handler.Handle(proceed, 2, 0)));

        // process job 驗證：配方、FOUP、slot、重複。
        Assert.False(Acka(handler.Handle(CreateProcessJob("PJ-X", "FOUP-J", [1], "ET-NONE"), 3, 0)));
        Assert.False(Acka(handler.Handle(CreateProcessJob("PJ-X", "FOUP-OTHER", [1]), 4, 0)));
        Assert.False(Acka(handler.Handle(CreateProcessJob("PJ-X", "FOUP-J", [5]), 5, 0)));
        Assert.True(Acka(handler.Handle(CreateProcessJob("PJ-1", "FOUP-J", [1, 2]), 6, 0)));
        Assert.False(Acka(handler.Handle(CreateProcessJob("PJ-1", "FOUP-J", [3]), 7, 0)));
        Assert.True(Acka(handler.Handle(CreateProcessJob("PJ-2", "FOUP-J", [3, 4]), 8, 0)));
        Assert.Equal(ProcessJobState.Queued, handler.State.ProcessJobs["PJ-1"].State);

        // control job 驗證，建立後立即開始第一個 process job。
        Assert.Equal(1, Objack(handler.Handle(CreateControlJob("CJ-X", "PJ-NONE"), 9, 0)));
        Assert.Equal(1, Objack(handler.Handle(new SecsMessage(14, 9, true) { SecsItem = L(A(""), A("Carrier"), L()) }, 10, 0)));
        Assert.Equal(0, Objack(handler.Handle(CreateControlJob("CJ-1", "PJ-1", "PJ-2"), 11, 0)));
        Assert.Equal(1, Objack(handler.Handle(CreateControlJob("CJ-2", "PJ-1"), 12, 0))); // PJ-1 已屬於 CJ-1
        Assert.Equal(ProcessState.Executing, handler.State.ProcessState);
        Assert.Equal(["J-01", "J-02"], process.Run!.Wafers.Select(w => w.Id));
        Assert.Equal("LOT-J", handler.State.LotId);
        Assert.Equal((ProcessJobState.Processing, ProcessJobState.Queued), (handler.State.ProcessJobs["PJ-1"].State, handler.State.ProcessJobs["PJ-2"].State));

        // PAUSE 時 job 跟著暫停。
        handler.Handle(Command(Rcmd.Pause), 13, 0);
        Assert.Equal((ProcessJobState.Paused, ControlJobState.Paused), (handler.State.ProcessJobs["PJ-1"].State, handler.State.ControlJobs[0].State));
        handler.Handle(Command(Rcmd.Resume), 14, 0);

        // 第一個 process job 完成後 FOUP 仍在存取中，下一個 tick 開始 PJ-2。
        var t = 1;
        while (handler.State.ProcessJobs["PJ-1"].State != ProcessJobState.ProcessComplete)
            process.Tick(t++);
        Assert.Equal(CarrierAccessStatus.InAccess, handler.State.LoadPort.Carrier!.AccessStatus);
        process.Tick(t++);
        Assert.Equal(["J-03", "J-04"], process.Run!.Wafers.Select(w => w.Id));
        Assert.Equal([3, 4], process.Run.Wafers.Select(w => w.Slot));
        while (handler.State.ControlJobs[0].State != ControlJobState.Completed)
            process.Tick(t++);
        Assert.Equal(ProcessJobState.ProcessComplete, handler.State.ProcessJobs["PJ-2"].State);
        Assert.Equal(CarrierAccessStatus.CarrierComplete, handler.State.LoadPort.Carrier!.AccessStatus);
        Assert.Equal(ProcessState.Idle, handler.State.ProcessState);
    }

    [Fact]
    public void Job_ids_can_be_reused_after_the_control_job_completes()
    {
        // 同一批第二次進這台機台（例如下一站）時，主機常用同樣的 PJ／CJ ID。
        // 曾經留著舊的已完成 CJ，用 ID 找到舊的那筆，新的 CJ 永遠不會完成，擋住下一批。
        var (process, handler) = Create();
        var t = 1;
        for (var pass = 0; pass < 3; pass++)
        {
            var carrierId = $"FOUP-R{pass}";
            DockVerified(process, handler, [1, 2], carrierId);

            Assert.True(Acka(handler.Handle(CreateProcessJob("PJ-R", carrierId, [1, 2]), 3, 0)));
            Assert.Equal(0, Objack(handler.Handle(CreateControlJob("CJ-R", "PJ-R"), 4, 0)));
            Assert.Equal(ProcessState.Executing, handler.State.ProcessState);
            for (var guard = 0; handler.State.ControlJobs.Single(c => c.Id == "CJ-R").State != ControlJobState.Completed; guard++)
            {
                Assert.True(guard < 200, $"pass {pass}: CJ-R never completed");
                process.Tick(t++);
            }
            Assert.Equal(ProcessState.Idle, handler.State.ProcessState);
            process.RemoveCarrier();
        }
    }

    [Fact]
    public void Stream_12_returns_map_setup_and_bins_for_a_finished_wafer()
    {
        var (process, handler) = Create();
        DockVerified(process, handler, [1]);
        handler.Handle(Command(Rcmd.Start, L(L(A("LOTID"), A("SIM-MAP")), L(A("PPID"), A("ET-DEMO-A")), L(A("WAFERIDS"), L(A("M-01"))))), 1, 0);
        process.Fault = "measurement";
        for (var t = 1; process.Run is not null; t++)
            process.Tick(t);

        var setup = handler.Handle(new SecsMessage(12, 3, true) { SecsItem = L(A("M-01"), B(0)) }, 2, 0).Reply!.SecsItem!;
        Assert.Equal((15, "M-01", 26u, 26u), (setup.Count, setup[0].GetString(), setup[9].FirstValue<uint>(), setup[10].FirstValue<uint>()));
        Assert.Equal(("1", "."), (setup[12].GetString(), setup[13].GetString()));
        var data = handler.Handle(new SecsMessage(12, 15, true) { SecsItem = L(A("M-01"), B(0)) }, 3, 0).Reply!.SecsItem!;
        var bins = data[3].GetString();
        Assert.Equal(26 * 26, bins.Length);
        Assert.Equal("Edge-Ring", handler.State.WaferMaps["M-01"].Pattern); // 壓力異常 → Edge-Ring
        Assert.True(bins.Count(b => b == WaferMap.Defect) > 50);

        Assert.Equal(0, handler.Handle(new SecsMessage(12, 3, true) { SecsItem = L(A("NO-SUCH"), B(0)) }, 4, 0).Reply!.SecsItem!.Count);
        Assert.Equal(0, handler.Handle(new SecsMessage(12, 15, true) { SecsItem = L(A("NO-SUCH"), B(0)) }, 5, 0).Reply!.SecsItem!.Count);
    }

    [Fact]
    public void Wafer_map_patterns_are_stable_and_shaped()
    {
        var normal = WaferMap.Generate("W-1", null);
        Assert.Equal(normal, WaferMap.Generate("W-1", null)); // 同一片每次相同
        Assert.Equal(WaferMap.Null, normal.Bins[0]);
        Assert.InRange(normal.DefectDies, 0, 25);
        var ring = WaferMap.Generate("W-1", "Edge-Ring");
        var scratch = WaferMap.Generate("W-1", "Scratch");
        Assert.True(ring.DefectDies > normal.DefectDies + 50);
        Assert.InRange(scratch.DefectDies, normal.DefectDies + 10, normal.DefectDies + 60);
        // Edge-Ring 的缺陷集中在外圈。
        var center = (WaferMap.Size - 1) / 2.0;
        var edge = ring.Bins.Select((b, i) => (b, r: Math.Sqrt(Math.Pow(i % 26 - center, 2) + Math.Pow(i / 26 - center, 2)) / 13))
            .Where(p => p.b == WaferMap.Defect).Count(p => p.r > 0.8);
        Assert.True(edge > ring.DefectDies * 0.8);
    }

    [Fact]
    public void Carrier_action_checks_port_carrier_and_state()
    {
        var (process, handler) = Create();
        Assert.Equal(CaAck.InvalidData, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-0001"), 1, 0)));
        process.PlaceCarrier("FOUP-0001", [1]);
        Assert.Throws<InvalidOperationException>(() => process.PlaceCarrier("FOUP-0002", [1])); // port 已被占用
        // ID 還沒讀到，不能 proceed。
        Assert.Equal(CaAck.CannotPerformNow, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-0001"), 2, 0)));
        process.Tick(0);
        Assert.Equal(VerificationStatus.WaitingForHost, handler.State.LoadPort.Carrier!.IdStatus);
        Assert.Equal(CaAck.InvalidData, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-0001", port: 2), 3, 0)));
        Assert.Equal(CaAck.InvalidData, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-9999"), 4, 0)));
        Assert.Equal(CaAck.InvalidCommand, Caack(handler.Handle(CarrierAction("Bind", "FOUP-0001"), 5, 0)));
        Assert.Equal(CaAck.InvalidData, Caack(handler.Handle(new SecsMessage(3, 17, true) { SecsItem = L(A("x")) }, 6, 0)));

        // host 不認得這個 FOUP：取消，port 變成可取走，START 被拒。
        Assert.Equal(CaAck.Ok, Caack(handler.Handle(CarrierAction(Contracts.CarrierAction.CancelCarrier, "FOUP-0001"), 7, 0)));
        var carrier = handler.State.LoadPort.Carrier!;
        Assert.Equal((VerificationStatus.VerificationFailed, CarrierAccessStatus.CarrierStopped), (carrier.IdStatus, carrier.AccessStatus));
        Assert.Equal(PortTransferState.ReadyToUnload, handler.State.LoadPort.TransferState);
        process.Tick(1); // 取消後不再掃描 slot map
        Assert.Equal(VerificationStatus.NotRead, carrier.SlotMapStatus);
        Assert.Equal(HcAck.CannotPerformNow, Hcack(handler.Handle(Start(), 8, 0)));
        process.RemoveCarrier();
        Assert.Equal(PortTransferState.ReadyToLoad, handler.State.LoadPort.TransferState);
    }

    [Fact]
    public void Carrier_events_report_ids_and_slot_map()
    {
        var handler = new EquipmentHandler(new EquipmentState { Communicating = true });
        var process = new EquipmentProcess(handler, () => 0);
        foreach (var (rptid, vids) in EventReports.Reports)
            handler.State.Reports[rptid] = vids;
        foreach (var (ceid, rptids) in EventReports.Links)
            handler.State.Links[ceid] = rptids;
        foreach (var ceid in Ceid.All)
            handler.State.EnabledEvents.Add(ceid);
        var translator = new EventTranslator(EquipmentInfo.EquipmentId, new EventSequencer("e"));
        EapEvent[] Translate(List<SecsMessage> messages) => messages.Select(m => translator.FromEventReport(m, DateTimeOffset.UnixEpoch)).ToArray();

        var placed = Assert.Single(Translate(process.PlaceCarrier("FOUP-0042", [1, 3])));
        Assert.Equal((EventKind.PortState, "TRANSFER_BLOCKED", "FOUP-0042", 1), (placed.Kind, placed.PortTransferState, placed.CarrierId, placed.PortId!.Value));
        var idRead = Assert.Single(Translate(process.Tick(0)));
        Assert.Equal((EventKind.CarrierIdRead, "WAITING_FOR_HOST", "NOT_READ"), (idRead.Kind, idRead.CarrierIdStatus, idRead.SlotMapStatus));
        Assert.Null(idRead.SlotMap);
        Translate(handler.Handle(CarrierAction(Contracts.CarrierAction.ProceedWithCarrier, "FOUP-0042"), 1, 0).After!);
        var mapRead = Assert.Single(Translate(process.Tick(0)));
        Assert.Equal(EventKind.SlotMapRead, mapRead.Kind);
        Assert.Equal(LoadPort.Slots, mapRead.SlotMap!.Length);
        Assert.Equal(["CORRECTLY_OCCUPIED", "EMPTY", "CORRECTLY_OCCUPIED"], mapRead.SlotMap[..3]);
        Assert.Equal("VERIFICATION_OK", mapRead.CarrierIdStatus);
    }

    [Fact]
    public void Register_lot_accepts_1_to_25_distinct_wafers()
    {
        var commands = new CommandService(null!, new MemorySink(), new EventSequencer("e"), new SecsLog("test", TextWriter.Null));
        Assert.Equal(200, commands.RegisterLot(new("L1", "ET-DEMO-A", ["L1-01"], "FOUP-1")).Status);
        Assert.Equal(200, commands.RegisterLot(new("L25", "ET-DEMO-A", Enumerable.Range(1, 25).Select(n => $"L25-{n:00}").ToArray(), "FOUP-25")).Status);
        Assert.Equal(400, commands.RegisterLot(new("L0", "ET-DEMO-A", [], "FOUP-0")).Status);
        Assert.Equal(400, commands.RegisterLot(new("L26", "ET-DEMO-A", Enumerable.Range(1, 26).Select(n => $"L26-{n:00}").ToArray(), "FOUP-26")).Status);
        Assert.Equal(400, commands.RegisterLot(new("LDUP", "ET-DEMO-A", ["X", "X"], "FOUP-D")).Status);
        Assert.Equal(400, commands.RegisterLot(new("LNOFOUP", "ET-DEMO-A", ["Y"], "")).Status);
    }

    [Fact]
    public void Carrier_verification_compares_id_and_slot_map_with_the_lot()
    {
        var commands = new CommandService(null!, new MemorySink(), new EventSequencer("e"), new SecsLog("test", TextWriter.Null));
        commands.RegisterLot(new("L3", "ET-DEMO-A", ["L3-01", "L3-02", "L3-03"], "FOUP-3"));
        EapEvent Read(string kind, string carrierId, params SlotState[] map) => new EventSequencer("e").Next("E", kind, DateTimeOffset.UnixEpoch) with
        {
            CarrierId = carrierId,
            SlotMap = map.Length == 0 ? null : map.Concat(Enumerable.Repeat(SlotState.Empty, 25 - map.Length)).Select(EapEvent.Name).ToArray(),
        };
        var ok = SlotState.CorrectlyOccupied;
        Assert.Null(commands.VerifyCarrier(Read(EventKind.CarrierIdRead, "FOUP-3"), out var lot));
        Assert.Equal("L3", lot!.LotId);
        Assert.Contains("no registered lot", commands.VerifyCarrier(Read(EventKind.CarrierIdRead, "FOUP-X"), out _));
        Assert.Null(commands.VerifyCarrier(Read(EventKind.SlotMapRead, "FOUP-3", ok, SlotState.Empty, ok, ok), out _));
        Assert.Contains("2 wafers", commands.VerifyCarrier(Read(EventKind.SlotMapRead, "FOUP-3", ok, ok), out _));
        Assert.Contains("slot 2 is DOUBLE_SLOTTED", commands.VerifyCarrier(Read(EventKind.SlotMapRead, "FOUP-3", ok, SlotState.DoubleSlotted, ok), out _));
        // FOUP 換批：同一個 FOUP 重新登記給新批次。
        commands.RegisterLot(new("L3B", "ET-DEMO-A", ["L3B-01"], "FOUP-3"));
        commands.VerifyCarrier(Read(EventKind.CarrierIdRead, "FOUP-3"), out lot);
        Assert.Equal("L3B", lot!.LotId);
    }

    [Fact]
    public void Golden_checksums_match_the_untampered_recipes()
    {
        foreach (var (ppid, body) in Recipes.Defaults())
            Assert.Equal(GoldenRecipes.Sha256[ppid], GoldenRecipes.Hash(body));
        Assert.NotEqual(GoldenRecipes.Sha256["ET-DEMO-A"], GoldenRecipes.Hash(Recipes.Tampered(Recipes.Defaults()["ET-DEMO-A"])));
    }
}

public sealed class MemorySink : IEventSink
{
    public ConcurrentQueue<EapEvent> Events { get; } = new();
    public void Publish(EapEvent value) => Events.Enqueue(value);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>EAP 指令路徑（真實 HSMS 與 HTTP）：RMS、HCACK、斷線、spool 補送、token 驗證。</summary>
public sealed class CommandIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Token = "test-eap-service-token-at-least-32-characters";
    private readonly int hsmsPort = FreePort();
    private readonly int httpPort = FreePort();
    private readonly SecsLog log = new("test", TextWriter.Null);
    private readonly CancellationTokenSource stopping = new();
    private readonly MemorySink sink = new();
    private EquipmentServer equipment = null!;
    private EquipmentLink link = null!;
    private CommandService commands = null!;
    private readonly SubstrateTracker substrates = new();
    private readonly string mapDirectory = Path.Combine(Path.GetTempPath(), $"eap-maps-{Guid.NewGuid():N}");
    private WaferMapCollector waferMaps = null!;
    private Task running = Task.CompletedTask;

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var value = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return value;
    }

    public async Task InitializeAsync()
    {
        equipment = new EquipmentServer(hsmsPort, log, "127.0.0.1", tick: TimeSpan.FromMilliseconds(50));
        equipment.Start();
        var sequencer = new EventSequencer();
        link = new EquipmentLink(new EapOptions
        {
            EquipmentHost = "127.0.0.1", EquipmentPort = hsmsPort, HeartbeatInterval = TimeSpan.FromMilliseconds(200),
            ReconnectInitial = TimeSpan.FromMilliseconds(100), ReconnectMax = TimeSpan.FromMilliseconds(400),
        }, log, sink, sequencer);
        commands = new CommandService(link, sink, sequencer, log);
        link.EventReceived += substrates.Observe;
        waferMaps = new WaferMapCollector(link, sink, sequencer, log, mapDirectory, substrates);
        running = Task.Run(() => link.RunAsync(stopping.Token));
        await link.WaitOnlineAsync().WaitAsync(Wait);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what);
            await Task.Delay(50);
        }
    }

    private static LotPlan Lot(string id, string ppid = "ET-DEMO-A") => new(id, ppid, [$"{id}-01", $"{id}-02", $"{id}-03"], $"FOUP-{id}");

    /// <summary>E87：把批次的 FOUP 放上 load port，等 EAP 自動確認 carrier ID 與 slot map。</summary>
    private async Task DockAsync(LotPlan lot)
    {
        await equipment.PlaceCarrierAsync(lot.CarrierId, Enumerable.Range(1, lot.WaferIds.Count));
        await Until(() =>
        {
            lock (equipment.State.Sync)
                return equipment.State.LoadPort.Carrier is { ReadyToProcess: true } carrier && carrier.Id == lot.CarrierId;
        }, $"carrier {lot.CarrierId} verified");
    }

    [Fact]
    public async Task Start_passes_rms_then_runs_the_lot_and_rejects_duplicate_start()
    {
        Assert.Equal(200, commands.RegisterLot(Lot("SIM-OK")).Status);
        Assert.Equal((409, "carrier_not_docked"), ((await commands.ExecuteAsync(Rcmd.Start, "SIM-OK", default)) is var early ? (early.Status, early.Error) : default));
        await DockAsync(Lot("SIM-OK"));
        var checks = sink.Events.Where(e => e.Kind == EventKind.CarrierCheck).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, c => Assert.Equal((true, "SIM-OK"), (c.Ok!.Value, c.LotId)));
        Assert.Single(sink.Events, e => e is { Kind: EventKind.SlotMapRead, CarrierId: "FOUP-SIM-OK" });
        var result = await commands.ExecuteAsync(Rcmd.Start, "SIM-OK", default);
        Assert.Equal(200, result.Status);
        Assert.Contains("SIM-OK-PJ", result.Reason);
        var rms = Assert.Single(sink.Events, e => e.Kind == EventKind.RmsCheck);
        Assert.True(rms.Ok);

        var again = await commands.ExecuteAsync(Rcmd.Start, "SIM-OK", default);
        Assert.Equal((409, "job_rejected"), (again.Status, again.Error)); // process job 已在跑
        Assert.Contains("already exists", again.Reason);
        Assert.Equal(200, (await commands.ExecuteAsync(Rcmd.Pause, "SIM-OK", default)).Status);
        Assert.Equal(200, (await commands.ExecuteAsync(Rcmd.Resume, "SIM-OK", default)).Status);
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.ProcessCompleted, LotId: "SIM-OK" }), "lot completed");
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.ControlJobState, CtrlJobState: "COMPLETED" }), "control job completed");
        // E40／E94：process job 與 control job 的狀態順序（含 PAUSE／RESUME）。
        Assert.Equal(["QUEUED", "SETTING_UP", "PROCESSING", "PAUSED", "PROCESSING", "PROCESS_COMPLETE"],
            sink.Events.Where(e => e is { Kind: EventKind.ProcessJobState, PrJobId: "SIM-OK-PJ" }).Select(e => e.PrJobState));
        Assert.Equal(["QUEUED", "SELECTED", "EXECUTING", "PAUSED", "EXECUTING", "COMPLETED"],
            sink.Events.Where(e => e is { Kind: EventKind.ControlJobState, CtrlJobId: "SIM-OK-CJ" }).Select(e => e.CtrlJobState));
        // QUEUED 時還沒有 control job。
        Assert.All(sink.Events.Where(e => e.Kind == EventKind.ProcessJobState).Skip(1), e => Assert.Equal(("SIM-OK-CJ", "FOUP-SIM-OK"), (e.CtrlJobId, e.CarrierId)));
        Assert.Equal(12, sink.Events.Count(e => e is { Kind: EventKind.WaferArrived, LotId: "SIM-OK" }));
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.PortState, PortTransferState: "READY_TO_UNLOAD" }), "ready to unload");

        // E90：每片晶圓的路徑與最後狀態。
        var first = substrates.Get("SIM-OK-01")!;
        Assert.Equal(["TM", "PM1", "TM", "LP1"], first.Steps.Where(s => s.Kind == EventKind.WaferArrived).Select(s => s.Location));
        Assert.Equal(["IN_PROCESS", "PROCESSED"], first.Steps.Where(s => s.Kind == EventKind.SubstrateProcessing).Select(s => s.ProcessingState));
        Assert.Equal(("PM1", "AT_DESTINATION", "PROCESSED", 1), (first.Chamber, first.LocationState, first.ProcessingState, first.Slot!.Value));
        Assert.InRange(first.Measurement!.Value, 30.0, 30.8);
        // Stream 12：三片晶圓圖都取回，存成 WM-811K 格式的 JSON。
        await Until(() => sink.Events.Count(e => e.Kind == EventKind.WaferMap) == 3, "three wafer maps");
        var map = waferMaps.Get("SIM-OK-01")!;
        Assert.Equal((26, 26, "PM1"), (map.Rows, map.Columns, map.Chamber));
        Assert.All(map.WaferMap.SelectMany(row => row), v => Assert.InRange(v, 0, 2));
        Assert.Equal(0, map.WaferMap[0][0]); // 角落在晶圓外
        Assert.InRange(map.DefectDies, 0, 30); // 正常：零星缺陷
        var file = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(mapDirectory, "SIM-OK-01.json"))).RootElement;
        Assert.Equal(26, file.GetProperty("waferMap").GetArrayLength());
        Assert.Equal("SIM-OK", file.GetProperty("lotId").GetString());
        Assert.StartsWith("WM-811K", file.GetProperty("mapEncoding").GetString());
        var lot = substrates.ForLot("SIM-OK");
        Assert.Equal(["SIM-OK-01", "SIM-OK-02", "SIM-OK-03"], lot.Select(w => w.WaferId));
        Assert.Equal("PM2", lot[1].Chamber);
        Assert.Contains(sink.Events, e => e is { Kind: EventKind.CarrierState, CarrierAccessStatus: "CARRIER_COMPLETE", CarrierId: "FOUP-SIM-OK" });
        await equipment.RemoveCarrierAsync();
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.PortState, PortTransferState: "READY_TO_LOAD" }), "ready to load");
        Assert.Equal(404, (await commands.ExecuteAsync(Rcmd.Start, "SIM-UNKNOWN", default)).Status);
    }

    [Fact]
    public async Task Rms_blocks_start_for_tampered_or_missing_recipe()
    {
        lock (equipment.State.Sync)
            equipment.State.Recipes["ET-DEMO-A"] = Recipes.Tampered(equipment.State.Recipes["ET-DEMO-A"]);
        commands.RegisterLot(Lot("SIM-TAMPER"));
        await DockAsync(Lot("SIM-TAMPER"));
        var tampered = await commands.ExecuteAsync(Rcmd.Start, "SIM-TAMPER", default);
        Assert.Equal((409, "rms_failed"), (tampered.Status, tampered.Error));
        Assert.Contains("checksum mismatch", tampered.Reason);
        Assert.Equal(ProcessState.Idle, equipment.State.ProcessState);

        lock (equipment.State.Sync)
            equipment.State.Recipes.Remove("ET-DEMO-B");
        // 同一個 FOUP 換給另一批（FOUP 還在 load port 上）。
        commands.RegisterLot(Lot("SIM-MISSING", "ET-DEMO-B") with { CarrierId = "FOUP-SIM-TAMPER" });
        var missing = await commands.ExecuteAsync(Rcmd.Start, "SIM-MISSING", default);
        Assert.Equal(409, missing.Status);
        Assert.Contains("not on the equipment", missing.Reason);

        var checks = sink.Events.Where(e => e.Kind == EventKind.RmsCheck).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, c => Assert.False(c.Ok));
    }

    [Fact]
    public async Task Start_in_alarm_is_rejected_and_disconnect_returns_503()
    {
        commands.RegisterLot(Lot("SIM-JAM"));
        await DockAsync(Lot("SIM-JAM"));
        Assert.Equal(200, (await commands.ExecuteAsync(Rcmd.Start, "SIM-JAM", default)).Status);
        equipment.Process.Fault = "jam";
        await Until(() => equipment.State.ProcessState == ProcessState.Alarm, "alarm");
        commands.RegisterLot(Lot("SIM-NEXT") with { CarrierId = "FOUP-SIM-JAM" }); // 讓 START 送到機台
        var rejected = await commands.ExecuteAsync(Rcmd.Start, "SIM-NEXT", default);
        Assert.Equal((409, "job_rejected"), (rejected.Status, rejected.Error)); // FOUP 正在加工中
        Assert.Contains("in access", rejected.Reason);

        await equipment.DisconnectForAsync(TimeSpan.FromSeconds(1));
        await Until(() => !link.IsOnline, "offline");
        Assert.Equal(503, (await commands.ExecuteAsync(Rcmd.Resume, "SIM-NEXT", default)).Status); // SIM-JAM 的 FOUP 已換給 SIM-NEXT
    }

    [Fact]
    public async Task Events_during_disconnect_are_spooled_and_replayed()
    {
        commands.RegisterLot(Lot("SIM-SPOOL"));
        await DockAsync(Lot("SIM-SPOOL"));
        Assert.Equal(200, (await commands.ExecuteAsync(Rcmd.Start, "SIM-SPOOL", default)).Status);
        await equipment.DisconnectForAsync(TimeSpan.FromMilliseconds(600));
        await Until(() => equipment.SpooledCount > 0, "events spooled while disconnected");
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.ProcessCompleted, LotId: "SIM-SPOOL" }), "lot completed after reconnect");
        // 斷線期間放回 FOUP 的晶圓，WAFER_MAP_READY 補送後照樣取得晶圓圖。
        await Until(() => sink.Events.Count(e => e is { Kind: EventKind.WaferMap, LotId: "SIM-SPOOL" }) == 3, "maps after reconnect");
        var moves = sink.Events.Where(e => e is { Kind: EventKind.WaferArrived or EventKind.WaferDeparted, LotId: "SIM-SPOOL" }).ToArray();
        Assert.Equal(24, moves.Length); // 3 片 × 4 次搬送 × 離開／到達
        await Until(() => equipment.SpooledCount == 0, "all buffered events replayed");
        Assert.True(link.OnlineCount >= 2);
    }

    [Fact]
    public async Task Unknown_carrier_is_cancelled_by_the_eap()
    {
        await equipment.PlaceCarrierAsync("FOUP-STRANGER", [1, 2]);
        await Until(() => sink.Events.Any(e => e is { Kind: EventKind.PortState, PortTransferState: "READY_TO_UNLOAD" }), "carrier cancelled");
        var check = Assert.Single(sink.Events, e => e.Kind == EventKind.CarrierCheck);
        Assert.Equal((false, "FOUP-STRANGER"), (check.Ok!.Value, check.CarrierId));
        Assert.Contains("no registered lot", check.Reason);
        Assert.Contains(sink.Events, e => e is { Kind: EventKind.CarrierState, CarrierIdStatus: "VERIFICATION_FAILED", CarrierAccessStatus: "CARRIER_STOPPED" });
    }

    [Fact]
    public async Task Http_api_requires_the_service_token()
    {
        await using var api = CommandApi.Create(commands, link, $"http://127.0.0.1:{httpPort}", Token, substrates);
        await api.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
        var body = new { lotId = "SIM-HTTP", carrierId = "FOUP-SIM-HTTP", waferIds = new[] { "SIM-HTTP-01", "SIM-HTTP-02", "SIM-HTTP-03" }, ppid = "ET-DEMO-A" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/lots", body)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "wrong-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/lots", body)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/lots", body)).StatusCode);
        await DockAsync(Lot("SIM-HTTP"));
        var started = await http.PostAsJsonAsync("/commands/start", new { lotId = "SIM-HTTP" });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var again = await http.PostAsJsonAsync("/commands/start", new { lotId = "SIM-HTTP" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var reply = await again.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("job_rejected", reply.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/commands/stop", new { lotId = "SIM-HTTP" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/substrates/NO-SUCH-WAFER")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/substrates")).StatusCode);
        await Until(() => substrates.Get("SIM-HTTP-01") is not null, "first wafer tracked");
        var tracked = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/substrates/SIM-HTTP-01");
        Assert.Equal("SIM-HTTP", tracked.GetProperty("lotId").GetString());
        Assert.NotEmpty((await http.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/substrates?lotId=SIM-HTTP"))!);
        await api.StopAsync();
    }

    public async Task DisposeAsync()
    {
        await stopping.CancelAsync();
        await running.WaitAsync(Wait);
        await equipment.DisposeAsync();
        stopping.Dispose();
        if (Directory.Exists(mapDirectory))
            Directory.Delete(mapDirectory, recursive: true);
    }
}
