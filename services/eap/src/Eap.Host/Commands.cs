using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Host;

/// <summary>EAP 保存的配方 golden checksum（SHA-256 of PPBODY，UTF-8）。開工前與機台上的配方內容比對。</summary>
public static class GoldenRecipes
{
    public static readonly IReadOnlyDictionary<string, string> Sha256 = new Dictionary<string, string>
    {
        ["ET-DEMO-A"] = "3666343e970587888aa4423060dd2cf7d49f01ee57629d89ca111be76d8890e1",
        ["ET-DEMO-B"] = "b93eb95eff2b878804b45c3b17e9e9196e09a4a97a21b7b39eae3d896f771f50",
        ["BOSCH-DSIE"] = "72678909ca04025490e42ad75678d067a9ee1a8a010d9de4bdf43ae4f63964a8",
    };

    public static string Hash(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
}

/// <summary>
/// 上層（MES）登記的批次：裝在哪個 FOUP（CarrierId）、片號依 slot 由小到大排列、用哪個配方。
/// 實際開工在 START 時才送給機台。RecipeParameters 是 R2R 給的配方參數（例如 PM1.EtchTimeS），
/// 建立 process job 時用 PRRECIPEMETHOD=2 帶給機台；沒有時只給配方名稱。
/// </summary>
public sealed record LotPlan(string LotId, string Ppid, IReadOnlyList<string> WaferIds, string CarrierId,
    IReadOnlyDictionary<string, double>? RecipeParameters = null);

/// <summary>指令結果：HTTP 狀態碼、HCACK 與原因，供 monitor 顯示。</summary>
public sealed record CommandResult(int Status, string? Error, byte? Hcack, string Reason)
{
    public static CommandResult Ok(byte hcack = HcAck.Ok) => new(200, null, hcack, HcAck.Describe(hcack));
}

/// <summary>
/// 指令路徑：monitor → EAP HTTP → S2F41。START 前先做 RMS 檢查：S7F19 確認機台有該 PPID、
/// S7F5 下載內容計算 SHA-256 並與 golden 比對；不通過就不送 START，並發布 RMS_CHECK 事件。
/// <para>
/// E87 載具驗證也在這裡：機台回報讀到 carrier ID（CARRIER_ID_READ）或 slot map（SLOT_MAP_READ）時，
/// 和登記的批次比對，用 S3F17 回 ProceedWithCarrier 或 CancelCarrier，並發布 CARRIER_CHECK。
/// </para>
/// </summary>
public sealed class CommandService
{
    /// <summary>一個 FOUP 最多 25 片。</summary>
    public const int FoupSlots = 25;

    private readonly EquipmentLink link;
    private readonly IEventSink events;
    private readonly EventSequencer sequence;
    private readonly SecsLog log;
    private readonly ConcurrentDictionary<string, LotPlan> lots = new();
    private readonly SemaphoreSlim serial = new(1, 1);
    /// <summary>目前在 load port 上的 carrier（由機台事件得知）；沒有時為 null。</summary>
    private volatile string? dockedCarrier;
    /// <summary>已確認的 slot map 中有片的 slot（建立 process job 時用）。</summary>
    private volatile int[] dockedSlots = [];
    private readonly Lock actionGate = new();

    public CommandService(EquipmentLink link, IEventSink events, EventSequencer sequence, SecsLog log)
    {
        (this.link, this.events, this.sequence, this.log) = (link, events, sequence, log);
        if (link is not null)
            link.EventReceived += OnEquipmentEvent;
    }

    /// <summary>背景送出中的 S3F17（測試用來等待）。</summary>
    public Task CarrierActions { get; private set; } = Task.CompletedTask;

    public CommandResult RegisterLot(LotPlan lot)
    {
        if (lot.LotId.Length is 0 or > 64 || lot.CarrierId.Length is 0 or > 64 || lot.WaferIds.Count is 0 or > FoupSlots
            || lot.WaferIds.Any(id => id.Length is 0 or > 64) || lot.WaferIds.Distinct().Count() != lot.WaferIds.Count
            || !GoldenRecipes.Sha256.ContainsKey(lot.Ppid))
            return new(400, "invalid_lot", null, $"lotId, carrierId, 1 to {FoupSlots} distinct waferIds and a known ppid are required");
        if (lot.RecipeParameters?.FirstOrDefault(p => p.Key.Length is 0 or > 64 || !double.IsFinite(p.Value)) is { Key: not null } bad)
            return new(400, "invalid_recipe_parameter", null, $"recipe parameter '{bad.Key}' needs a 1 to 64 character name and a finite value");
        // 一個 FOUP 同時只屬於一個批次：重新登記時解除舊批次的綁定（FOUP 換批）。
        foreach (var other in lots.Values.Where(other => other.CarrierId == lot.CarrierId && other.LotId != lot.LotId).ToArray())
            lots.TryRemove(other.LotId, out _);
        lots[lot.LotId] = lot;
        log.Event("eap.lot_registered", new()
        {
            ["lotId"] = lot.LotId, ["carrierId"] = lot.CarrierId, ["ppid"] = lot.Ppid,
            ["recipeParameters"] = lot.RecipeParameters is { Count: > 0 } p ? string.Join(", ", p.Select(kv => $"{kv.Key}={kv.Value}")) : null,
        });
        return CommandResult.Ok();
    }

    /// <summary>
    /// E87 驗證規則：carrier ID 必須屬於某個登記的批次；slot map 必須只有 EMPTY 與 CORRECTLY_OCCUPIED，
    /// 且有片的格數等於批次的片數。回傳 null 表示通過，否則為原因。
    /// </summary>
    public string? VerifyCarrier(EapEvent read, out LotPlan? lot)
    {
        lot = lots.Values.FirstOrDefault(l => l.CarrierId == read.CarrierId);
        if (lot is null)
            return $"carrier {read.CarrierId} has no registered lot";
        if (read.Kind != EventKind.SlotMapRead)
            return null;
        var map = read.SlotMap ?? [];
        var occupied = EapEvent.Name(SlotState.CorrectlyOccupied);
        var empty = EapEvent.Name(SlotState.Empty);
        if (map.Select((state, index) => (state, slot: index + 1)).FirstOrDefault(s => s.state != occupied && s.state != empty) is { state: not null } bad)
            return $"slot {bad.slot} is {bad.state}";
        var count = map.Count(state => state == occupied);
        return count == lot.WaferIds.Count ? null : $"slot map has {count} wafers, lot {lot.LotId} has {lot.WaferIds.Count}";
    }

    private void OnEquipmentEvent(EapEvent value)
    {
        if (value.Kind == EventKind.PortState && value.PortTransferState == EapEvent.Name(PortTransferState.ReadyToLoad))
            (dockedCarrier, dockedSlots) = (null, []);
        if (value.Kind is not (EventKind.CarrierIdRead or EventKind.SlotMapRead) || value.CarrierId is not { } carrierId)
            return;
        if (value.Kind == EventKind.CarrierIdRead)
            dockedCarrier = carrierId;
        var reason = VerifyCarrier(value, out var lot);
        sequence.Publish(events, () => sequence.Next(link?.EquipmentId ?? EquipmentInfo.EquipmentId, EventKind.CarrierCheck, DateTimeOffset.UtcNow) with
        {
            CarrierId = carrierId, PortId = value.PortId, LotId = lot?.LotId, Ok = reason is null, Reason = reason,
            Secs = new SecsRef(3, 17),
        });
        var action = reason is null ? CarrierAction.ProceedWithCarrier : CarrierAction.CancelCarrier;
        // 確認 slot map 時一併告訴機台每個 slot 的批號與片號（E87 ContentMap），片號依 slot 由小到大。
        var attributes = L();
        if (reason is null && value.Kind == EventKind.SlotMapRead && lot is not null)
        {
            var occupied = EapEvent.Name(SlotState.CorrectlyOccupied);
            var slots = value.SlotMap!.Select((state, index) => (state, slot: index + 1)).Where(s => s.state == occupied).Select(s => s.slot).ToArray();
            dockedSlots = slots;
            var waferBySlot = slots.Zip(lot.WaferIds).ToDictionary(p => p.First, p => p.Second);
            attributes = L(L(A(CarrierAttribute.ContentMap), L(Enumerable.Range(1, value.SlotMap!.Length).Select(slot =>
                waferBySlot.TryGetValue(slot, out var wafer) ? L(A(lot.LotId), A(wafer)) : L(A(""), A(""))))));
        }
        // 收訊迴圈上不能等回覆，改在背景依序送 S3F17。
        lock (actionGate)
            CarrierActions = CarrierActions.ContinueWith(_ =>
                SendCarrierActionAsync(action, carrierId, (byte)(value.PortId ?? 1), value.Kind, attributes)).Unwrap();
    }

    private async Task SendCarrierActionAsync(string action, string carrierId, byte port, string trigger, Item attributes)
    {
        try
        {
            using var reply = await link.SendAsync(new SecsMessage(3, 17, true)
            {
                Name = "CarrierActionRequest",
                SecsItem = L(U4(0), A(action), A(carrierId), U1(port), attributes),
            });
            var caack = reply.SecsItem is { Format: SecsFormat.List, Count: 2 } body ? body[0].FirstValue<byte>() : byte.MaxValue;
            log.Event("eap.carrier_action", new() { ["action"] = action, ["carrierId"] = carrierId, ["trigger"] = trigger, ["caack"] = caack });
        }
        catch (Exception error) when (error is SecsException or InvalidOperationException or HandshakeException)
        {
            log.Event("eap.carrier_action_failed", new() { ["action"] = action, ["carrierId"] = carrierId, ["detail"] = error.Message });
        }
    }

    public async Task<CommandResult> ExecuteAsync(string rcmd, string lotId, CancellationToken cancellation)
    {
        if (!lots.TryGetValue(lotId, out var lot))
            return new(404, "unknown_lot", null, $"lot {lotId} is not registered");
        if (!link.IsOnline)
            return new(503, "equipment_offline", null, "equipment is not connected");
        await serial.WaitAsync(cancellation);
        try
        {
            if (rcmd == Rcmd.Start && dockedCarrier != lot.CarrierId)
                return new(409, "carrier_not_docked", null, $"carrier {lot.CarrierId} is not on the load port");
            if (rcmd == Rcmd.Start && await CheckRecipeAsync(lot, cancellation) is { } failed)
                return failed;
            if (rcmd == Rcmd.Start)
                return await CreateJobsAsync(lot, cancellation);
            using var reply = await link.SendAsync(new SecsMessage(2, 41, true) { Name = "HostCommandSend", SecsItem = L(A(rcmd), L()) }, cancellation);
            var hcack = reply.SecsItem is { Format: SecsFormat.List, Count: 2 } body ? body[0].FirstValue<byte>() : byte.MaxValue;
            var cpacks = reply.SecsItem is { Count: 2 } items
                ? string.Join(", ", items[1].Items.Select(p => $"{p[0].GetString()}={p[1].FirstValue<byte>()}"))
                : "";
            log.Event("eap.host_command", new() { ["rcmd"] = rcmd, ["lotId"] = lotId, ["hcack"] = hcack, ["cpack"] = cpacks });
            return hcack == HcAck.Ok
                ? CommandResult.Ok()
                : new(409, "equipment_rejected", hcack, HcAck.Describe(hcack) + (cpacks.Length > 0 ? $" ({cpacks})" : ""));
        }
        catch (Exception error) when (error is SecsException or InvalidOperationException or HandshakeException)
        {
            return new(503, "equipment_unavailable", null, error.Message);
        }
        finally
        {
            serial.Release();
        }
    }

    /// <summary>
    /// R2R 在批次加工中調整之後幾片的蝕刻時間：S2F41 ADJUST_ETCH_TIME。範圍由機台檢查；
    /// 這批沒有還沒加工的晶圓時機台回 HCACK 2。
    /// </summary>
    public async Task<CommandResult> AdjustEtchTimeAsync(string lotId, IReadOnlyDictionary<string, double> parameters, CancellationToken cancellation)
    {
        if (!lots.ContainsKey(lotId))
            return new(404, "unknown_lot", null, $"lot {lotId} is not registered");
        if (parameters.Count == 0 || parameters.Any(p => !p.Key.EndsWith(RecipeParameter.EtchTimeSuffix, StringComparison.Ordinal) || !double.IsFinite(p.Value)))
            return new(400, "invalid_recipe_parameter", null, "only finite {chamber}.EtchTimeS values can be adjusted");
        if (!link.IsOnline)
            return new(503, "equipment_offline", null, "equipment is not connected");
        await serial.WaitAsync(cancellation);
        try
        {
            using var reply = await link.SendAsync(new SecsMessage(2, 41, true)
            {
                Name = "HostCommandSend",
                SecsItem = L(A(Rcmd.AdjustEtchTime), L(parameters.Select(p => L(A(p.Key), F8(p.Value))).Prepend(L(A("LOTID"), A(lotId))))),
            }, cancellation);
            var hcack = reply.SecsItem is { Format: SecsFormat.List, Count: 2 } body ? body[0].FirstValue<byte>() : byte.MaxValue;
            log.Event("eap.adjust_etch_time", new()
            {
                ["lotId"] = lotId, ["hcack"] = hcack, ["parameters"] = string.Join(", ", parameters.Select(p => $"{p.Key}={p.Value}")),
            });
            return hcack == HcAck.Ok ? CommandResult.Ok() : new(409, "equipment_rejected", hcack, HcAck.Describe(hcack));
        }
        catch (Exception error) when (error is SecsException or InvalidOperationException or HandshakeException)
        {
            return new(503, "equipment_unavailable", null, error.Message);
        }
        finally
        {
            serial.Release();
        }
    }

    public static string ProcessJobId(string lotId) => $"{lotId}-PJ";
    public static string ControlJobId(string lotId) => $"{lotId}-CJ";

    /// <summary>
    /// 開工：S16F11 建立 process job（E40，指定 FOUP、slot、配方），再 S14F9 建立 control job（E94，自動開始）。
    /// 機台閒置時收到 control job 就開始加工。
    /// </summary>
    private async Task<CommandResult> CreateJobsAsync(LotPlan lot, CancellationToken cancellation)
    {
        var processJob = ProcessJobId(lot.LotId);
        var controlJob = ControlJobId(lot.LotId);
        var parameters = lot.RecipeParameters ?? new Dictionary<string, double>();
        using (var s16f12 = await link.SendAsync(new SecsMessage(16, 11, true)
        {
            Name = "PRJobCreateEnh",
            // MF=13：material 以 carrier + slot 指定。PRRECIPEMETHOD=1：只給配方名稱；2：另外帶配方參數（R2R 的調整值）。
            // PRPROCESSSTART=true：自動開始。
            SecsItem = L(U4(0), A(processJob), B(13), L(L(A(lot.CarrierId), L(dockedSlots.Select(slot => U1((byte)slot))))),
                L(U1((byte)(parameters.Count > 0 ? 2 : 1)), A(lot.Ppid), L(parameters.Select(p => L(A(p.Key), F8(p.Value))))),
                Boolean(true), L()),
        }, cancellation))
        {
            var accepted = s16f12.SecsItem is { Format: SecsFormat.List, Count: 2 } body && body[1][0].FirstValue<bool>();
            var reason = accepted ? null : ErrorText(s16f12.SecsItem?[1][1]);
            log.Event("eap.process_job", new() { ["prJobId"] = processJob, ["lotId"] = lot.LotId, ["accepted"] = accepted, ["reason"] = reason });
            if (!accepted)
                return new(409, "job_rejected", null, $"process job {processJob}: {reason}");
        }
        using var s14f10 = await link.SendAsync(new SecsMessage(14, 9, true)
        {
            Name = "CreateObjectRequest",
            SecsItem = L(A(""), A(ControlJobAttribute.ObjectType), L(
                L(A(ControlJobAttribute.ObjId), A(controlJob)),
                L(A(ControlJobAttribute.ProcessingCtrlSpec), L(A(processJob))),
                L(A(ControlJobAttribute.StartMethod), Boolean(true)))),
        }, cancellation);
        var objack = s14f10.SecsItem is { Format: SecsFormat.List, Count: 3 } reply ? reply[2][0].FirstValue<byte>() : byte.MaxValue;
        var error = objack == 0 ? null : ErrorText(s14f10.SecsItem?[2][1]);
        log.Event("eap.control_job", new() { ["ctrlJobId"] = controlJob, ["lotId"] = lot.LotId, ["objack"] = objack, ["reason"] = error });
        return objack == 0
            ? new(200, null, null, $"process job {processJob} and control job {controlJob} created")
            : new(409, "job_rejected", null, $"control job {controlJob}: {error}");
    }

    private static string ErrorText(Item? errors) =>
        errors is { Format: SecsFormat.List, Count: > 0 } list ? string.Join("; ", list.Items.Select(e => e[1].GetString())) : "rejected";

    /// <summary>回傳 null 表示通過；否則為要回給呼叫端的失敗結果。</summary>
    private async Task<CommandResult?> CheckRecipeAsync(LotPlan lot, CancellationToken cancellation)
    {
        string? reason = null;
        using (var s7f20 = await link.SendAsync(new SecsMessage(7, 19, true) { Name = "CurrentEPPDRequest" }, cancellation))
        {
            var available = s7f20.SecsItem is { Format: SecsFormat.List } list ? list.Items.Select(i => i.GetString()).ToHashSet() : [];
            if (!available.Contains(lot.Ppid))
                reason = $"recipe {lot.Ppid} is not on the equipment";
        }
        string? actual = null;
        if (reason is null)
        {
            using var s7f6 = await link.SendAsync(new SecsMessage(7, 5, true) { Name = "ProcessProgramRequest", SecsItem = A(lot.Ppid) }, cancellation);
            if (s7f6.SecsItem is { Format: SecsFormat.List, Count: 2 } program)
                actual = GoldenRecipes.Hash(program[1].GetString());
            if (actual is null)
                reason = $"recipe {lot.Ppid} could not be downloaded";
            else if (actual != GoldenRecipes.Sha256[lot.Ppid])
                reason = $"recipe {lot.Ppid} checksum mismatch";
        }
        sequence.Publish(events, () => sequence.Next(link?.EquipmentId ?? EquipmentInfo.EquipmentId, EventKind.RmsCheck, DateTimeOffset.UtcNow) with
        {
            LotId = lot.LotId, Ppid = lot.Ppid, Ok = reason is null, Reason = reason, Secs = new SecsRef(7, 5),
        });
        log.Event("eap.rms_check", new()
        {
            ["lotId"] = lot.LotId, ["ppid"] = lot.Ppid, ["ok"] = reason is null, ["reason"] = reason,
            ["sha256"] = actual, ["golden"] = GoldenRecipes.Sha256[lot.Ppid],
        });
        return reason is null ? null : new(409, "rms_failed", null, reason);
    }
}
