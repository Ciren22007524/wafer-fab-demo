using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Equipment.Simulator;

/// <summary>E40 process job：對某個 FOUP 的哪些 slot 用哪個配方加工。</summary>
public sealed class ProcessJob
{
    public required string Id { get; init; }
    public required string CarrierId { get; init; }
    public required int[] Slots { get; init; }
    public required string Ppid { get; init; }
    /// <summary>PRRECIPEMETHOD=2 帶的配方參數（RCPPARNM → 值），例如 PM1.EtchTimeS；沒有時為空。</summary>
    public IReadOnlyDictionary<string, double> RecipeParameters { get; init; } = new Dictionary<string, double>();
    public ProcessJobState State { get; set; } = ProcessJobState.Queued;
    /// <summary>被哪個 control job 管理；還沒有時為 null。</summary>
    public string? ControlJobId { get; set; }
}

/// <summary>E94 control job：依序執行一組 process job。</summary>
public sealed class ControlJob
{
    public required string Id { get; init; }
    public required string[] ProcessJobs { get; init; }
    /// <summary>true 為自動開始：機台閒置且 FOUP 已驗證就開始。本專案只支援自動開始。</summary>
    public required bool AutoStart { get; init; }
    public ControlJobState State { get; set; } = ControlJobState.Queued;
}

/// <summary>
/// SEMI E40（process job）與 E94（control job），簡化版：
/// host 先以 S16F11 建立 process job（指定 FOUP、slot、配方），再以 S14F9 建立 control job（指定要跑哪些 process job）。
/// control job 為自動開始：機台閒置時就依序開始，每個 process job 是一批（run）。
/// 晶圓片號與批號取自 host 確認 slot map 時送的 E87 ContentMap。
/// </summary>
public sealed partial class EquipmentProcess
{
    /// <summary>完成的 job 最多保留幾筆，避免一直累積。</summary>
    private const int CompletedJobsKept = 50;

    private ProcessJob? activeJob;

    /// <summary>S16F11／S14F9 的入口。</summary>
    public HandlerResult JobCommand(SecsMessage message, double now)
    {
        lock (gate)
            return (message.S, message.F) switch
            {
                (16, 11) => CreateProcessJob(message),
                _ => CreateControlJob(message, now),
            };
    }

    /// <summary>
    /// S16F11 &lt;L DATAID PRJOBID MF &lt;L &lt;L CARRIERID &lt;L SLOTID...&gt;&gt;&gt; &lt;L PRRECIPEMETHOD RCPSPEC &lt;L &lt;L RCPPARNM RCPPARVAL&gt;...&gt;&gt; PRPROCESSSTART &lt;L&gt;&gt;
    /// → S16F12 &lt;L PRJOBID &lt;L ACKA &lt;L &lt;L ERRCODE ERRTEXT&gt;...&gt;&gt;&gt;。
    /// PRRECIPEMETHOD 1 只給配方名稱；2 另外帶可調參數（目前只有 {chamber}.EtchTimeS，見 <see cref="RecipeParameter"/>）。
    /// </summary>
    private HandlerResult CreateProcessJob(SecsMessage message)
    {
        if (message.SecsItem is not { Format: SecsFormat.List, Count: 7 } body || body[1].Format != SecsFormat.ASCII
            || body[3] is not { Format: SecsFormat.List, Count: 1 } material || material[0] is not { Format: SecsFormat.List, Count: 2 } carrierSpec
            || body[4] is not { Format: SecsFormat.List, Count: 3 } recipe || recipe[1].Format != SecsFormat.ASCII)
            return ProcessJobReply("", "invalid format");
        var id = body[1].GetString();
        var carrierId = carrierSpec[0].GetString();
        var slots = carrierSpec[1].Items.Select(slot => (int)slot.FirstValue<byte>()).ToArray();
        var ppid = recipe[1].GetString();

        string? error = null;
        var carrier = State.LoadPort.Carrier;
        if (id.Length is 0 or > 64)
            error = "PRJOBID must be 1 to 64 characters";
        else if (State.ProcessJobs.TryGetValue(id, out var existing) && existing.State != ProcessJobState.ProcessComplete)
            error = $"process job {id} already exists";
        else if (!State.Recipes.ContainsKey(ppid))
            error = $"recipe {ppid} not found";
        else if (carrier is null || carrier.Id != carrierId)
            error = $"carrier {carrierId} is not on the load port";
        else if (!carrier.ReadyToProcess)
            error = $"carrier {carrierId} is not verified or is already in access";
        else if (slots.Length == 0 || slots.Distinct().Count() != slots.Length || slots.Any(s => !carrier.OccupiedSlots.Contains(s)))
            error = "slots must be distinct occupied slots of the carrier";
        else if (replay is not null && slots.FirstOrDefault(s => replay.Find(carrier.ContentMap?[s - 1].LotId ?? "", s) is null) is var missing and not 0)
            error = $"no BOSCH data for slot {missing}; use lot IDs BOSCH-L01 to BOSCH-L10";
        else if (replay is not null && ppid != BoschReplay.Ppid)
            error = $"only {BoschReplay.Ppid} can be replayed";
        var parameters = new Dictionary<string, double>();
        error ??= ParseRecipeParameters(recipe, State.Recipes[ppid], parameters);
        if (error is not null)
            return ProcessJobReply(id, error);

        var job = new ProcessJob { Id = id, CarrierId = carrierId, Slots = slots.Order().ToArray(), Ppid = ppid, RecipeParameters = parameters };
        State.ProcessJobs[id] = job;
        Prune();
        return ProcessJobReply(id, null, Sent([JobEvent(job, null)]));
    }

    /// <summary>
    /// 檢查 RCPSPEC 的方法與參數：方法 1 不能帶參數；方法 2 的每個參數必須是 {PM1|PM2}.EtchTimeS、數值、
    /// 在配方 etchTimeS 的 ±10% 內。通過時填入 parameters 並回傳 null，否則回傳原因。
    /// </summary>
    private static string? ParseRecipeParameters(Item recipe, string body, Dictionary<string, double> parameters)
    {
        var method = recipe[0].Format == SecsFormat.U1 ? recipe[0].FirstValue<byte>() : (byte)0;
        if (method is not (1 or 2))
            return "PRRECIPEMETHOD must be 1 or 2";
        if (recipe[2].Format != SecsFormat.List)
            return "RCPPAR must be a list";
        if (method == 1)
            return recipe[2].Count == 0 ? null : "PRRECIPEMETHOD 1 takes no recipe parameters";
        var nominal = Recipes.EtchTime(body);
        foreach (var entry in recipe[2].Items)
        {
            if (entry is not { Format: SecsFormat.List, Count: 2 } || entry[0].Format != SecsFormat.ASCII)
                return "each RCPPAR must be <L RCPPARNM RCPPARVAL>";
            var name = entry[0].GetString();
            double? value = entry[1].Format switch
            {
                SecsFormat.F4 => entry[1].FirstValue<float>(),
                SecsFormat.F8 => entry[1].FirstValue<double>(),
                _ => null,
            };
            var chamber = name.EndsWith(RecipeParameter.EtchTimeSuffix, StringComparison.Ordinal) ? name[..^RecipeParameter.EtchTimeSuffix.Length] : null;
            if (chamber is null || !EtchRun.Chambers.Contains(chamber))
                return $"unknown recipe parameter {name}";
            if (value is not { } seconds || !double.IsFinite(seconds))
                return $"{name} must be F4 or F8";
            if (nominal is not { } etchTime)
                return $"recipe has no etchTimeS to tune";
            if (Math.Abs(seconds - etchTime) > etchTime * RecipeParameter.MaxDeviation + 1e-6)
                return $"{name}={seconds:0.###} is outside {etchTime * (1 - RecipeParameter.MaxDeviation):0.###}–{etchTime * (1 + RecipeParameter.MaxDeviation):0.###}";
            parameters[name] = Math.Round(seconds, 3);
        }
        return null;
    }

    private static HandlerResult ProcessJobReply(string id, string? error, List<SecsMessage>? after = null) =>
        new(new SecsMessage(16, 12, false)
        {
            Name = "PRJobCreateEnhAcknowledge",
            SecsItem = L(A(id), L(Boolean(error is null), error is null ? L() : L(L(U4(1), A(error))))),
        }, null, $"S16F12 ACKA={error is null} {id} {error}".TrimEnd(), after);

    /// <summary>
    /// S14F9 &lt;L OBJSPEC OBJTYPE &lt;L &lt;L ATTRID ATTRDATA&gt;...&gt;&gt;，OBJTYPE 為 ControlJob；
    /// 屬性 ObjID、ProcessingCtrlSpec（PRJOBID 清單）、StartMethod（true 自動開始）。
    /// → S14F10 &lt;L OBJSPEC &lt;L&gt; &lt;L OBJACK &lt;L &lt;L ERRCODE ERRTEXT&gt;...&gt;&gt;&gt;。
    /// </summary>
    private HandlerResult CreateControlJob(SecsMessage message, double now)
    {
        if (message.SecsItem is not { Format: SecsFormat.List, Count: 3 } body || body[1].Format != SecsFormat.ASCII
            || body[1].GetString() != ControlJobAttribute.ObjectType || body[2].Format != SecsFormat.List)
            return ControlJobReply("", "OBJTYPE must be ControlJob");
        var attributes = body[2].Items.Where(a => a is { Format: SecsFormat.List, Count: 2 } && a[0].Format == SecsFormat.ASCII)
            .ToDictionary(a => a[0].GetString(), a => a[1]);
        var id = attributes.TryGetValue(ControlJobAttribute.ObjId, out var objId) && objId.Format == SecsFormat.ASCII ? objId.GetString() : "";
        var jobs = attributes.TryGetValue(ControlJobAttribute.ProcessingCtrlSpec, out var spec) && spec.Format == SecsFormat.List
            ? spec.Items.Select(j => j.Format == SecsFormat.ASCII ? j.GetString() : "").ToArray() : [];
        var auto = !attributes.TryGetValue(ControlJobAttribute.StartMethod, out var method) || method.Format != SecsFormat.Boolean
            || method.FirstValue<bool>();

        string? error = null;
        if (id.Length is 0 or > 64)
            error = "ObjID must be 1 to 64 characters";
        else if (State.ControlJobs.Any(c => c.Id == id && c.State != ControlJobState.Completed))
            error = $"control job {id} already exists";
        else if (jobs.Length == 0)
            error = "ProcessingCtrlSpec needs at least one process job";
        else if (jobs.FirstOrDefault(j => !State.ProcessJobs.TryGetValue(j, out var pj) || pj.State != ProcessJobState.Queued || pj.ControlJobId is not null) is { } bad)
            error = $"process job {bad} does not exist or already belongs to a control job";
        else if (!auto)
            error = "only StartMethod=true (auto start) is supported";
        if (error is not null)
            return ControlJobReply(id, error);

        var control = new ControlJob { Id = id, ProcessJobs = jobs, AutoStart = auto };
        foreach (var job in jobs)
            State.ProcessJobs[job].ControlJobId = id;
        // 完成後可以重用 ID（例如同一批第二次進這台機台）：先移除同名的已完成紀錄，
        // 不然之後用 ID 找 control job 會找到舊的那筆，新的永遠不會完成，擋住下一批。
        State.ControlJobs.RemoveAll(c => c.Id == id);
        State.ControlJobs.Add(control);
        List<SecsMessage?> messages = [ControlEvent(control)];
        // 機台閒置就立即開始，host 收到 S14F10 時批次已經在跑。
        if (Run is null && State.ProcessState == ProcessState.Idle)
            messages.AddRange(StartNextJob(now));
        return ControlJobReply(id, null, Sent(messages));
    }

    private static HandlerResult ControlJobReply(string id, string? error, List<SecsMessage>? after = null) =>
        new(new SecsMessage(14, 10, false)
        {
            Name = "CreateObjectAcknowledge",
            SecsItem = L(A(""), L(L(A(ControlJobAttribute.ObjId), A(id))),
                L(U1((byte)(error is null ? 0 : 1)), error is null ? L() : L(L(U4(1), A(error))))),
        }, null, $"S14F10 OBJACK={(error is null ? 0 : 1)} {id} {error}".TrimEnd(), after);

    /// <summary>開始下一個 process job（呼叫端持有鎖、機台閒置）。回傳要送出的事件。</summary>
    private List<SecsMessage?> StartNextJob(double now)
    {
        var control = State.ControlJobs.FirstOrDefault(c => c.State is ControlJobState.Executing or ControlJobState.Queued);
        if (control is null)
            return [];
        var job = control.ProcessJobs.Select(id => State.ProcessJobs[id]).FirstOrDefault(j => j.State == ProcessJobState.Queued);
        var carrier = State.LoadPort.Carrier;
        if (job is null || carrier is null || carrier.Id != job.CarrierId
            || !(carrier.ReadyToProcess || carrier.AccessStatus == CarrierAccessStatus.InAccess))
            return [];

        var messages = new List<SecsMessage?>();
        if (control.State == ControlJobState.Queued)
        {
            control.State = ControlJobState.Selected;
            messages.Add(ControlEvent(control));
        }
        job.State = ProcessJobState.SettingUp;
        messages.Add(JobEvent(job, control));
        if (control.State != ControlJobState.Executing)
        {
            control.State = ControlJobState.Executing;
            messages.Add(ControlEvent(control));
        }
        job.State = ProcessJobState.Processing;
        messages.Add(JobEvent(job, control));
        activeJob = job;

        // 片號與批號來自 E87 ContentMap；host 沒給時用 {carrier}.{slot}。
        var content = job.Slots.Select(slot => carrier.ContentMap?[slot - 1] is { SubstrateId.Length: > 0 } entry
            ? entry : (LotId: job.Id, SubstrateId: $"{carrier.Id}.{slot:00}")).ToArray();
        messages.AddRange(StartLot(content[0].LotId, job.Ppid, now, content.Select(c => c.SubstrateId).ToArray(), job.Slots));
        runParameters = job.RecipeParameters;
        return messages;
    }

    /// <summary>一批跑完：process job 完成；control job 沒有下一個 process job 就完成。回傳是否還有下一個。</summary>
    private bool FinishProcessJob(List<SecsMessage?> messages)
    {
        if (activeJob is not { } job)
            return false;
        activeJob = null;
        var control = State.ControlJobs.First(c => c.Id == job.ControlJobId);
        job.State = ProcessJobState.ProcessComplete;
        messages.Add(JobEvent(job, control));
        var more = control.ProcessJobs.Any(id => State.ProcessJobs[id].State == ProcessJobState.Queued);
        if (!more)
        {
            control.State = ControlJobState.Completed;
            messages.Add(ControlEvent(control));
        }
        return more;
    }

    /// <summary>PAUSE／RESUME 時 process job 與 control job 跟著改變。</summary>
    private List<SecsMessage?> JobsFollow(ProcessState next)
    {
        if (activeJob is not { } job)
            return [];
        var control = State.ControlJobs.First(c => c.Id == job.ControlJobId);
        var (jobState, controlState) = next switch
        {
            ProcessState.Paused => (ProcessJobState.Paused, ControlJobState.Paused),
            ProcessState.Executing => (ProcessJobState.Processing, ControlJobState.Executing),
            _ => (job.State, control.State),
        };
        var messages = new List<SecsMessage?>();
        if (job.State != jobState)
        {
            job.State = jobState;
            messages.Add(JobEvent(job, control));
        }
        if (control.State != controlState)
        {
            control.State = controlState;
            messages.Add(ControlEvent(control));
        }
        return messages;
    }

    private SecsMessage? JobEvent(ProcessJob job, ControlJob? control) => handler.EventReport(Ceid.ProcessJobStateChanged, new Dictionary<uint, Item>
    {
        [Dvid.PrJobId] = A(job.Id), [Dvid.PrJobState] = U1((byte)job.State), [Dvid.CtrlJobId] = A(control?.Id ?? job.ControlJobId ?? ""),
        [Dvid.CarrierId] = A(job.CarrierId),
    });

    private SecsMessage? ControlEvent(ControlJob control) => handler.EventReport(Ceid.ControlJobStateChanged, new Dictionary<uint, Item>
    {
        [Dvid.CtrlJobId] = A(control.Id), [Dvid.CtrlJobState] = U1((byte)control.State),
    });

    private void Prune()
    {
        // 只清掉所屬 control job 也已完成的 process job。
        foreach (var done in State.ProcessJobs.Values.Where(j => j.State == ProcessJobState.ProcessComplete
                && State.ControlJobs.All(c => c.Id != j.ControlJobId || c.State == ControlJobState.Completed))
            .Take(Math.Max(0, State.ProcessJobs.Count - CompletedJobsKept)).ToArray())
            State.ProcessJobs.Remove(done.Id);
        var completed = State.ControlJobs.Where(c => c.State == ControlJobState.Completed).ToArray();
        foreach (var old in completed.Take(Math.Max(0, completed.Length - CompletedJobsKept)))
            State.ControlJobs.Remove(old);
    }
}
