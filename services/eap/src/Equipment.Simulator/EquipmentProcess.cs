using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Equipment.Simulator;

/// <summary>
/// 機台加工：開始一批後每個 tick 依 <see cref="EtchRun"/> 搬送晶圓，並依 GEM 設定產生要送出的 S6F11／S5F1。
/// 機台只回報晶圓位置、chamber 量測值與自己的警報（手臂卡片），不判斷量測是否超限，那是 FDC 的工作。
/// </summary>
public sealed partial class EquipmentProcess(EquipmentHandler handler)
{
    /// <summary>正常時 chamber 壓力在 30.4 mTorr 附近（30.0–30.8）；measurement 故障時回報 45 mTorr。</summary>
    public const float NormalPressure = 30.4f;
    public const float FaultPressure = 45.0f;
    /// <summary>focus-ring 故障影響的 chamber（展示固定為 PM2）。</summary>
    public const string FocusRingChamber = "PM2";
    /// <summary>drift 故障：每加工一片，壓力多偏 0.1 mTorr（例如 chamber 漏氣慢慢變嚴重）。</summary>
    public const float DriftPerWafer = 0.1f;
    public const string PressureUnit = "mTorr";

    private string? fault;
    private int driftedWafers;
    /// <summary>這一批的 process job 帶的配方參數（R2R 調整的蝕刻時間）；沒有時用配方的標稱值。</summary>
    private IReadOnlyDictionary<string, double> runParameters = new Dictionary<string, double>();
    private Lock gate => handler.State.Sync;

    public EtchRun? Run { get; private set; }
    private EquipmentState State => handler.State;

    /// <summary>蝕刻深度模型（chamber 速率、老化、PM 清潔）。</summary>
    public EtchModel Etch { get; } = new();

    /// <summary>
    /// 展示用故障：jam（手臂拿著晶圓停住）、measurement（chamber 壓力回報 45 mTorr）、
    /// drift（壓力每片慢慢往上偏，還沒超過規格前就該被 FDC 的趨勢規則抓到）、
    /// etch-rate（PM1 蝕刻速率掉 7%，壓力正常，只有量測深度看得出來）、null 清除。
    /// </summary>
    public string? Fault
    {
        get { lock (gate) return fault; }
        set { lock (gate) (fault, driftedWafers) = (value, 0); }
    }

    /// <summary>
    /// 正常的壓力量測：以片號當種子的近似常態雜訊（4 個均勻亂數相加，σ≈0.12），範圍 30.0–30.8，同一片每次相同。
    /// </summary>
    public static float NormalReading(string waferId)
    {
        var random = new Random(WaferMap.StableHash(waferId));
        var noise = random.NextDouble() + random.NextDouble() + random.NextDouble() + random.NextDouble() - 2.0;
        return (float)Math.Round(NormalPressure + noise * 0.2, 3);
    }

    public EquipmentProcess(EquipmentHandler handler, Func<double> clock) : this(handler)
    {
        handler.HostCommand = message => HostCommand(message, clock());
        handler.CarrierCommand = CarrierCommand;
        handler.JobCommand = message => JobCommand(message, clock());
    }

    /// <summary>
    /// S2F41 <L <A RCMD> <L <L <A CPNAME> CPVAL>...>>，回 S2F42 <L <B HCACK> <L <L <A CPNAME> <B CPACK>>...>>。
    /// 狀態機：START 只在 IDLE；EXECUTING 收到 START 回 5、PAUSED／ALARM 回 2。
    /// PAUSE 只在 EXECUTING（已 PAUSED 回 5）；RESUME 只在 PAUSED（已 EXECUTING 回 5）。
    /// </summary>
    public HandlerResult HostCommand(SecsMessage message, double now)
    {
        lock (gate)
        {
            if (message.SecsItem is not { Format: SecsFormat.List, Count: 2 } body || body[0].Format != SecsFormat.ASCII
                || body[1].Format != SecsFormat.List)
                return Reply(HcAck.InvalidParameter, [], "invalid format");
            var rcmd = body[0].GetString();
            var parameters = body[1].Items.Where(p => p is { Format: SecsFormat.List, Count: 2 } && p[0].Format == SecsFormat.ASCII)
                .ToDictionary(p => p[0].GetString(), p => p[1]);
            switch (rcmd)
            {
                case Rcmd.Start:
                    var errors = new List<(string, byte)>();
                    string? Text(string name)
                    {
                        if (!parameters.TryGetValue(name, out var value)) { errors.Add((name, CpAck.NameDoesNotExist)); return null; }
                        if (value.Format != SecsFormat.ASCII || value.GetString().Length is 0 or > 64) { errors.Add((name, CpAck.IllegalValue)); return null; }
                        return value.GetString();
                    }
                    var lotId = Text("LOTID");
                    var ppid = Text("PPID");
                    string[]? waferIds = null;
                    if (!parameters.TryGetValue("WAFERIDS", out var wafers)) errors.Add(("WAFERIDS", CpAck.NameDoesNotExist));
                    else if (wafers.Format != SecsFormat.List || wafers.Count is 0 or > EtchRun.FoupSlots
                        || wafers.Items.Any(w => w.Format != SecsFormat.ASCII))
                        errors.Add(("WAFERIDS", CpAck.IllegalFormat));
                    else waferIds = wafers.Items.Select(w => w.GetString()).ToArray();
                    if (errors.Count > 0)
                        return Reply(HcAck.InvalidParameter, errors, "invalid START parameters");
                    if (State.ProcessState == ProcessState.Executing)
                        return Reply(HcAck.AlreadyInState, [], "already executing");
                    if (State.ProcessState is ProcessState.Paused or ProcessState.Alarm)
                        return Reply(HcAck.CannotPerformNow, [], $"cannot start while {State.ProcessState}");
                    if (!State.Recipes.ContainsKey(ppid!))
                        return Reply(HcAck.NoSuchObject, [("PPID", CpAck.IllegalValue)], $"recipe {ppid} not found");
                    // E87：carrier ID 與 slot map 都要先由 host 驗證通過，片數要和 FOUP 裡的晶圓數一致。
                    if (State.LoadPort.Carrier is not { ReadyToProcess: true } carrier)
                        return Reply(HcAck.CannotPerformNow, [], "no verified carrier on the load port");
                    if (carrier.OccupiedSlots.Length != waferIds!.Length)
                        return Reply(HcAck.InvalidParameter, [("WAFERIDS", CpAck.IllegalValue)],
                            $"{waferIds.Length} wafer IDs for {carrier.OccupiedSlots.Length} occupied slots");
                    return Reply(HcAck.Ok, [], $"START {lotId}", StartLot(lotId!, ppid!, now, waferIds));
                case Rcmd.Pause:
                    if (State.ProcessState == ProcessState.Paused)
                        return Reply(HcAck.AlreadyInState, [], "already paused");
                    if (State.ProcessState != ProcessState.Executing)
                        return Reply(HcAck.CannotPerformNow, [], $"cannot pause while {State.ProcessState}");
                    return Reply(HcAck.Ok, [], "PAUSE", Sent(ChangeState(ProcessState.Paused)));
                case Rcmd.Resume:
                    if (State.ProcessState == ProcessState.Executing)
                        return Reply(HcAck.AlreadyInState, [], "already executing");
                    if (State.ProcessState != ProcessState.Paused)
                        return Reply(HcAck.CannotPerformNow, [], $"cannot resume while {State.ProcessState}");
                    return Reply(HcAck.Ok, [], "RESUME", Sent(ChangeState(ProcessState.Executing)));
                case Rcmd.AdjustEtchTime:
                    return AdjustEtchTime(parameters);
                default:
                    return Reply(HcAck.InvalidCommand, [], $"unknown RCMD {rcmd}");
            }
        }
    }

    private static HandlerResult Reply(byte hcack, List<(string Name, byte Code)> errors, string outcome, List<SecsMessage>? after = null) =>
        new(new SecsMessage(2, 42, false)
        {
            Name = "HostCommandAcknowledge",
            SecsItem = L(B(hcack), L(errors.Select(e => L(A(e.Name), B(e.Code))))),
        }, null, $"S2F42 HCACK={hcack} {outcome}", after);

    /// <summary>
    /// 開始一批；正在加工或警報中時拒絕。回傳要送出的訊息。
    /// load port 上有驗證通過的 carrier 時，晶圓依 slot map 放在實際有片的 slot；
    /// 沒有 carrier 時（單元測試、--auto-run 展示）直接用 slot 1..N。
    /// </summary>
    public List<SecsMessage> StartLot(string lotId, string ppid, double now, IReadOnlyList<string>? waferIds = null,
        IReadOnlyList<int>? slots = null)
    {
        lock (gate)
        {
            if (State.ProcessState is ProcessState.Executing or ProcessState.Paused or ProcessState.Alarm)
                throw new InvalidOperationException($"Cannot start while {State.ProcessState}");
            var carrier = State.LoadPort.Carrier is { ReadyToProcess: true } ready ? ready : null;
            Run = replay is null ? EtchRun.Create(lotId, now, waferIds, slots ?? carrier?.OccupiedSlots)
                : EtchRun.Create(lotId, now, waferIds, slots ?? carrier?.OccupiedSlots, [BoschReplay.Chamber], replayGapTicks);
            runParameters = new Dictionary<string, double>();
            State.LotId = lotId;
            State.CurrentPpid = ppid;
            var messages = new List<SecsMessage?> { handler.EventReport(Ceid.ProcessStarted) };
            messages.AddRange(ChangeState(ProcessState.Executing));
            if (carrier is not null)
                messages.AddRange(CarrierEvents(State.LoadPort.BeginAccess()));
            return Sent(messages);
        }
    }

    /// <summary>展示用：模擬 AMHS 把 FOUP 放上 load port。回傳要送出的事件。</summary>
    public List<SecsMessage> PlaceCarrier(string carrierId, IEnumerable<int> occupiedSlots)
    {
        lock (gate)
            return Sent(CarrierEvents(State.LoadPort.Place(carrierId, occupiedSlots)));
    }

    /// <summary>展示用：模擬 AMHS 從 load port 取走 FOUP。</summary>
    public List<SecsMessage> RemoveCarrier()
    {
        lock (gate)
            return Sent(CarrierEvents(State.LoadPort.Remove()));
    }

    /// <summary>
    /// S3F17 <L <U4 DATAID> <A CARRIERACTION> <A CARRIERID> <U1 PTN> <L attributes>>，
    /// 回 S3F18 <L <U1 CAACK> <L <L <U4 ERRCODE> <A ERRTEXT>>...>>。
    /// </summary>
    public HandlerResult CarrierCommand(SecsMessage message)
    {
        lock (gate)
        {
            if (message.SecsItem is not { Format: SecsFormat.List, Count: 5 } body || body[1].Format != SecsFormat.ASCII
                || body[2].Format != SecsFormat.ASCII || body[3].Format != SecsFormat.U1)
                return CarrierReply(CaAck.InvalidData, "invalid format");
            var action = body[1].GetString();
            var carrierId = body[2].GetString();
            (string, string)[]? contentMap = null;
            if (body[4] is { Format: SecsFormat.List } attributes)
                foreach (var attribute in attributes.Items)
                    if (attribute is { Format: SecsFormat.List, Count: 2 } && attribute[0].Format == SecsFormat.ASCII
                        && attribute[0].GetString() == CarrierAttribute.ContentMap && attribute[1].Format == SecsFormat.List)
                        contentMap = attribute[1].Items.Select(entry => entry is { Format: SecsFormat.List, Count: 2 }
                            ? (entry[0].GetString(), entry[1].GetString()) : ("", "")).ToArray();
            var (caack, reason, changes) = State.LoadPort.Action(action, carrierId, body[3].FirstValue<byte>(), contentMap);
            return CarrierReply(caack, $"{action} {carrierId}: {reason}", Sent(CarrierEvents(changes)));
        }
    }

    private static HandlerResult CarrierReply(byte caack, string outcome, List<SecsMessage>? after = null) =>
        new(new SecsMessage(3, 18, false)
        {
            Name = "CarrierActionAcknowledge",
            SecsItem = L(U1(caack), caack == CaAck.Ok ? L() : L(L(U4(caack), A(outcome)))),
        }, null, $"S3F18 CAACK={caack} {outcome}", after);

    /// <summary>把 load port 的變化轉成 S6F11（事件未啟用時為 null）。</summary>
    private List<SecsMessage?> CarrierEvents(List<LoadPort.Change> changes)
    {
        var port = State.LoadPort;
        var carrier = port.Carrier;
        var data = new Dictionary<uint, Item>
        {
            [Dvid.PortId] = U1(LoadPort.PortId),
            [Dvid.CarrierId] = A(carrier?.Id ?? ""),
            [Dvid.PortTransferState] = U1((byte)port.TransferState),
            [Dvid.CarrierIdStatus] = U1((byte)(carrier?.IdStatus ?? VerificationStatus.NotRead)),
            [Dvid.SlotMapStatus] = U1((byte)(carrier?.SlotMapStatus ?? VerificationStatus.NotRead)),
            [Dvid.CarrierAccessStatus] = U1((byte)(carrier?.AccessStatus ?? CarrierAccessStatus.NotAccessed)),
            [Dvid.SlotMap] = L((carrier?.Slots ?? []).Select(s => U1((byte)s))),
        };
        return changes.Select(change => handler.EventReport(change switch
        {
            LoadPort.Change.PortState => Ceid.PortStateChanged,
            LoadPort.Change.IdRead => Ceid.CarrierIdRead,
            LoadPort.Change.SlotMapRead => Ceid.SlotMapRead,
            _ => Ceid.CarrierStateChanged,
        }, data)).ToList();
    }

    /// <summary>每個 tick 的機台動作；只有 Executing／Alarm 狀態才移動。</summary>
    public List<SecsMessage> Tick(double now)
    {
        lock (gate)
        {
            // Load port 讀 ID／掃描 slot map 不受加工狀態影響。
            var messages = CarrierEvents(State.LoadPort.Tick());
            if (Run is null && State.ProcessState == ProcessState.Idle)
                messages.AddRange(StartNextJob(now));
            // 重播模式的 PAUSE 不會把蝕刻中的晶圓停在半途：做完、放回 FOUP，只是不拿下一片。
            var paused = State.ProcessState == ProcessState.Paused;
            if (Run is null || !(State.ProcessState is ProcessState.Executing or ProcessState.Alarm || (paused && replay is not null)))
                return Sent(messages);
            Run.HoldNewWafers = paused;
            foreach (var wafer in Run.Wafers.Where(w => w is { Stage: WaferStage.InChamber, TicksLeft: > 0 }))
                PlaySamples(wafer, last: wafer.TicksLeft == 1, messages);
            Run.Fault = fault == "jam" ? "jam" : null;
            UpdateJamAlarm(messages);
            var (moves, done) = Run.Advance(now);
            var wafers = Run.Wafers.ToDictionary(w => w.Id);
            // E90：每片晶圓目前的位置狀態與加工狀態，附在搬送與加工事件上。
            Dictionary<uint, Item> Substrate(string waferId, int slot, string location) => new()
            {
                [Dvid.WaferId] = A(waferId), [Dvid.Slot] = U1((byte)slot), [Dvid.Location] = A(location),
                [Dvid.SubstrateLocationState] = U1((byte)wafers[waferId].LocationState),
                [Dvid.SubstrateProcessingState] = U1((byte)wafers[waferId].ProcessingState),
            };
            foreach (var finished in replay is null ? [] : done)
            {
                var data = Substrate(finished.WaferId, finished.Slot, finished.Chamber);
                messages.Add(handler.EventReport(Ceid.SubstrateProcessingChanged, data));
                // 資料集沒有量測這片時不回報 METROLOGY。
                if (replay!.Find(Run.LotId, finished.Slot)?.DepthUm is { } depth && wafers[finished.WaferId].EtchTimeS is { } used)
                {
                    data[Dvid.MeasurementValue] = F4((float)BoschReplay.ScaledDepth(depth, used));
                    data[Dvid.MeasurementUnit] = A(BoschReplay.DepthUnit);
                    data[Dvid.EtchTime] = F4((float)used);
                    messages.Add(handler.EventReport(Ceid.MetrologyCollected, data));
                }
            }
            foreach (var finished in replay is null ? done : [])
            {
                // 展示值：正常 30.0–30.8 mTorr 小幅變動；measurement 故障 45 mTorr；drift 每片往上偏。
                var value = fault switch
                {
                    "measurement" => FaultPressure,
                    "drift" => NormalReading(finished.WaferId) + DriftPerWafer * ++driftedWafers,
                    _ => NormalReading(finished.WaferId),
                };
                // 展示：壓力異常的那片在晶圓圖上留下 Edge-Ring。
                if (fault == "measurement")
                    wafers[finished.WaferId].Pattern ??= "Edge-Ring";
                // 展示：focus ring 磨耗只影響一個 chamber 的晶圓邊緣；chamber 壓力正常，FDC 看不到，只有晶圓圖看得出來。
                if (fault == "focus-ring" && finished.Chamber == FocusRingChamber)
                    wafers[finished.WaferId].Pattern ??= "Edge-Ring";
                var data = Substrate(finished.WaferId, finished.Slot, finished.Chamber);
                data[Dvid.MeasurementValue] = F4(value);
                data[Dvid.MeasurementUnit] = A(PressureUnit);
                messages.Add(handler.EventReport(Ceid.MeasurementCollected, data));
                messages.Add(handler.EventReport(Ceid.SubstrateProcessingChanged, data));
                // integrated metrology：量蝕刻深度，連同實際用的蝕刻時間回報（R2R 用）。配方沒有 etchTimeS 時不量。
                if (EtchTimeFor(finished.Chamber) is { } etchTime)
                {
                    var metrology = Substrate(finished.WaferId, finished.Slot, finished.Chamber);
                    metrology[Dvid.MeasurementValue] = F4((float)Etch.Process(finished.WaferId, finished.Chamber, State.CurrentPpid, etchTime, fault));
                    metrology[Dvid.MeasurementUnit] = A(EtchModel.Unit);
                    metrology[Dvid.EtchTime] = F4((float)etchTime);
                    messages.Add(handler.EventReport(Ceid.MetrologyCollected, metrology));
                }
            }
            foreach (var move in moves)
            {
                var data = Substrate(move.WaferId, move.Slot, move.Location);
                messages.Add(handler.EventReport(move.Arrived ? Ceid.WaferArrived : Ceid.WaferDeparted, data));
                if (move.Arrived && EtchRun.Chambers.Contains(move.Location))
                {
                    BeginReplayWafer(wafers[move.WaferId]);
                    messages.Add(handler.EventReport(Ceid.SubstrateProcessingChanged, data));
                }
                // 放回 FOUP：檢測完成，晶圓圖可以取了。
                if (replay is null && move.Arrived && move.Location == EtchRun.LoadPort)
                {
                    State.AddWaferMap(WaferMap.Generate(move.WaferId, wafers[move.WaferId].Pattern));
                    messages.Add(handler.EventReport(Ceid.WaferMapReady, data));
                }
            }
            // 展示：手臂卡住時拿著的那片在晶圓圖上留下刮傷。
            if (Run.Jammed)
                Run.OnRobot!.Pattern = "Scratch";
            UpdateJamAlarm(messages);
            // PAUSE 時最後一片已經做完也先不結束批次，等 host RESUME（hold 解除）。
            if (Run.AllCompleted && !paused)
            {
                // 模擬粒子檢測。正常每片 1–4 顆，受模擬缺陷影響的晶圓至少 20 顆。
                var particles = Run.Wafers.Where(wafer => wafer.Chamber is not null).GroupBy(wafer => wafer.Chamber!)
                    .Select(chamber => L(A(chamber.Key), U4(chamber.Max(wafer =>
                        1u + unchecked((uint)WaferMap.StableHash(wafer.Id + "/particles")) % 4u
                        + (wafer.Pattern is null ? 0u : 20u)))));
                messages.Add(handler.EventReport(Ceid.ProcessCompleted, new Dictionary<uint, Item>
                {
                    [Dvid.ParticleCountsByChamber] = replay is null ? L(particles) : L(),
                }));
                messages.AddRange(ChangeState(ProcessState.Idle));
                // control job 還有下一個 process job 要用同一個 FOUP 時，carrier 維持 IN_ACCESS。
                var more = FinishProcessJob(messages);
                if (!more && State.LoadPort.Carrier is { AccessStatus: CarrierAccessStatus.InAccess })
                    messages.AddRange(CarrierEvents(State.LoadPort.CompleteAccess()));
                State.LotId = "";
                Run = null;
            }
            return Sent(messages);
        }
    }

    /// <summary>這一批在某個 chamber 的蝕刻時間：process job 的 {chamber}.EtchTimeS，否則配方的 etchTimeS。</summary>
    private double? EtchTimeFor(string chamber) =>
        runParameters.TryGetValue(RecipeParameter.EtchTime(chamber), out var tuned) ? tuned
        : State.Recipes.TryGetValue(State.CurrentPpid, out var body) ? Recipes.EtchTime(body) : null;

    /// <summary>展示用：PM 清潔，chamber 的蝕刻速率回到基準。未知的 chamber 回傳 false。</summary>
    public bool CleanChamber(string chamber)
    {
        lock (gate)
            return Etch.Clean(chamber);
    }

    /// <summary>手臂拿著晶圓且故障為 jam 時發出 ROBOT_WAFER_JAM；故障解除後清除並回到 Executing。</summary>
    private void UpdateJamAlarm(List<SecsMessage?> messages)
    {
        var jammed = Run is { Jammed: true };
        var active = State.ActiveAlarms.Contains(Alid.WaferJam);
        if (jammed && !active)
        {
            State.ActiveAlarms.Add(Alid.WaferJam);
            messages.Add(handler.AlarmReport(Alid.WaferJam, set: true));
            messages.AddRange(ChangeState(ProcessState.Alarm));
        }
        else if (!jammed && active)
        {
            State.ActiveAlarms.Remove(Alid.WaferJam);
            messages.Add(handler.AlarmReport(Alid.WaferJam, set: false));
            messages.AddRange(ChangeState(ProcessState.Executing));
        }
    }

    private List<SecsMessage?> ChangeState(ProcessState next)
    {
        if (State.ProcessState == next)
            return [];
        State.ProcessState = next;
        List<SecsMessage?> messages = [handler.EventReport(Ceid.ProcessStateChanged)];
        messages.AddRange(JobsFollow(next));
        return messages;
    }

    private static List<SecsMessage> Sent(List<SecsMessage?> messages) => messages.OfType<SecsMessage>().ToList();
}
