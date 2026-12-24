using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Mes.Api;

/// <summary>建立批次。Priority 1（急件）到 5，預設 3；DueAt 是交期（ISO 8601），派工用。</summary>
public sealed record CreateLotRequest(string? LotId, string? CarrierId, string[]? WaferIds, int? WaferCount, string? Product, string? RouteId,
    int? Priority = null, string? DueAt = null);

public sealed record PriorityRequest(int? Priority, string? DueAt, string? ChangedBy, string? Comment);

/// <summary>
/// 批次訊號（contracts/lot-signals.md，<see cref="LotSignalIntake"/> 檢查過）中 MES 用得到的欄位。
/// Source 記在履歷與 hold 上（例如 FDC），ReasonCode 是 hold 原因；MessageId 是 signalId（等於來源事件的 ID），用來去重，也是 hold 的 refId。
/// </summary>
public sealed record HoldSignal(
    string Source, string ReasonCode, string MessageId, string Kind, string? Action, string? LotId, string? WaferId,
    string? EquipmentId, string? Chamber, string? Summary, DateTimeOffset? SourceAt = null);

/// <summary>
/// MES 的批次邏輯與 SQLite 儲存。每個會改變狀態的操作都在一個交易裡完成：
/// 批次狀態、hold、履歷，以及要送給 EAP 的指令（outbox）一起寫入，不會出現「hold 記下了、PAUSE 卻沒排進去」的情況。
/// 同一個 process 內用一把鎖讓寫入依序進行（SQLite 一次也只允許一個寫入者）。
/// </summary>
public sealed partial class LotService
{
    public const int FoupSlots = 25;
    public const string SecondaryEquipment = "ETCH-DEMO-02";
    private readonly bool dualTools;
    public const string DefaultProduct = "DEMO-PRODUCT";
    /// <summary>派工優先順序：1 是急件（hot lot），數字越小越優先。</summary>
    public const int HotPriority = 1, DefaultPriority = 3, LowestPriority = 5;
    public const string FdcHoldReason = "FDC_OOC";
    /// <summary>良率監控：同一個 chamber 連續出現同一種缺陷形狀。</summary>
    public const string YieldHoldReason = "YIELD_PATTERN";
    /// <summary>R2R：量測值（蝕刻深度）超出規格。</summary>
    public const string R2rHoldReason = "R2R_OOS";
    /// <summary>已處理的 RabbitMQ 訊息 ID 保留天數，超過就清掉（重送不會隔這麼久）。</summary>
    public static readonly TimeSpan ProcessedRetention = TimeSpan.FromDays(7);

    private readonly string connectionString;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();

    public LotService(string databasePath, TimeProvider? clock = null, bool dualTools = false, int qTimeSeconds = 0)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
        this.clock = clock ?? TimeProvider.System;
        this.dualTools = dualTools;
        ArgumentOutOfRangeException.ThrowIfNegative(qTimeSeconds);
        this.qTimeSeconds = qTimeSeconds;
        Migrate();
    }

    /// <summary>有新的 outbox 指令時通知背景送出程式，不用等下一次輪詢。</summary>
    public event Action? OutboxChanged;

    public string Now() => Timestamp(clock.GetUtcNow());

    private static string Timestamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex IdPattern();

    // ───────────────────────────── 查詢 ─────────────────────────────

    public Lot? GetLot(string lotId)
    {
        using var db = Open();
        return QueryLots(db, null, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault();
    }

    public IReadOnlyList<Lot> ListLots(string? state = null)
    {
        using var db = Open();
        return state is null ? QueryLots(db, null, "ORDER BY created_at, lot_id")
            : QueryLots(db, null, "WHERE state = $state ORDER BY created_at, lot_id", ("$state", state));
    }

    public IReadOnlyList<Hold> Holds(string lotId, bool activeOnly = false)
    {
        using var db = Open();
        return QueryHolds(db, null, lotId, activeOnly);
    }

    public IReadOnlyList<HistoryEntry> History(string lotId)
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT id, lot_id, at, action, operation, state, source, detail, ref_id, equipment_id, ppid, chamber, source_at FROM history WHERE lot_id = $id ORDER BY id",
            ("$id", lotId));
        using var reader = command.ExecuteReader();
        var list = new List<HistoryEntry>();
        while (reader.Read())
            list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(reader, 4),
                reader.GetString(5), reader.GetString(6), Text(reader, 7), Text(reader, 8), Text(reader, 9), Text(reader, 10), Text(reader, 11), Text(reader, 12)));
        return list;
    }

    public IReadOnlyList<OutboxItem> Outbox(string? status = null)
    {
        using var db = Open();
        return QueryOutbox(db, status is null ? "ORDER BY id" : "WHERE status = $status ORDER BY id", ("$status", status));
    }

    // ───────────────────────────── 批次 ─────────────────────────────

    /// <summary>
    /// 建立批次，停在路線第一站 WAITING，並排入 REGISTER 讓 EAP 認得這個 FOUP。
    /// 冪等：同樣的 lotId 與內容再送一次回傳原本的批次（created = false）；內容不同回 409。
    /// </summary>
    public (Lot Lot, bool Created) CreateLot(CreateLotRequest request) => CreateLot(request, null, null);

    private (Lot Lot, bool Created) CreateLot(CreateLotRequest request, long? qualificationId, string? planner, int? particleUpperLimit = null)
    {
        var lotId = request.LotId ?? "";
        var carrierId = request.CarrierId ?? "";
        var routeId = request.RouteId ?? Routes.EtchDemo.RouteId;
        var product = request.Product ?? DefaultProduct;
        if (!IdPattern().IsMatch(lotId) || !IdPattern().IsMatch(carrierId) || !IdPattern().IsMatch(product))
            throw new MesException(400, "invalid_lot", "lotId, carrierId and product must be 1-64 characters of letters, digits, '.', '_' or '-'");
        if (!Routes.All.ContainsKey(routeId) || (qualificationId is null && Routes.QualificationRoutes.Any(route => route.RouteId == routeId)))
            throw new MesException(400, "unknown_route", $"route {routeId} does not exist");
        if (request.WaferCount is < 1 or > FoupSlots)
            throw new MesException(400, "invalid_lot", $"waferCount must be 1 to {FoupSlots}");
        string[] wafers;
        if (request.WaferIds is { Length: > 0 } given)
        {
            if (request.WaferCount is { } count && count != given.Length)
                throw new MesException(400, "invalid_lot", "waferCount does not match waferIds");
            wafers = given;
        }
        else
            wafers = [.. Enumerable.Range(1, request.WaferCount ?? FoupSlots).Select(i => $"{lotId}-{i:00}")];
        if (wafers.Length is 0 or > FoupSlots || wafers.Distinct().Count() != wafers.Length || wafers.Any(w => !IdPattern().IsMatch(w)))
            throw new MesException(400, "invalid_lot", $"a lot needs 1 to {FoupSlots} distinct wafer IDs");
        var priority = ValidPriority(request.Priority) ?? DefaultPriority;
        var dueAt = ValidDueAt(request.DueAt);

        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() is { } existing)
            {
                if (existing.CarrierId == carrierId && existing.WaferIds.SequenceEqual(wafers) && existing.RouteId == routeId && existing.Product == product
                    && existing.Priority == priority && existing.DueAt == dueAt
                    && (qualificationId is null || FindQualification(db, tx, qualificationId.Value).Attempts.Any(a => a.LotId == lotId && a.PlannedBy == planner && a.ParticleUpperLimit == particleUpperLimit)))
                    return (existing, false);
                throw new MesException(409, "lot_exists", $"lot {lotId} already exists with different content");
            }
            if (QueryLots(db, tx, "WHERE carrier_id = $carrier AND state <> $completed", ("$carrier", carrierId), ("$completed", LotState.Completed))
                .FirstOrDefault() is { } other)
                throw new MesException(409, "carrier_in_use", $"carrier {carrierId} is used by lot {other.LotId}");
            var qualification = qualificationId is { } id ? SetupQualificationLot(db, tx, id) : null;
            var now = Now();
            Execute(db, tx, """
                INSERT INTO lots (lot_id, carrier_id, product, route_id, step_index, state, wafer_ids, pause_requested, created_at, updated_at,
                                  priority, due_at, waiting_since)
                VALUES ($id, $carrier, $product, $route, 0, $state, $wafers, 0, $now, $now, $priority, $due, $now)
                """, ("$id", lotId), ("$carrier", carrierId), ("$product", product), ("$route", routeId), ("$state", LotState.Waiting),
                ("$wafers", JsonSerializer.Serialize(wafers)), ("$now", now), ("$priority", priority), ("$due", dueAt));
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).Single();
            AddHistory(db, tx, lot, "CREATE", "API",
                $"{wafers.Length} wafers in {carrierId}, route {routeId}, priority {priority}" + (dueAt is null ? "" : $", due {dueAt}"));
            if (qualification is not null)
            {
                Execute(db, tx, """
                    INSERT INTO qualification_attempt (qualification_id, lot_id, planned_by, planned_at, particle_upper_limit)
                    VALUES ($qualification, $lot, $planner, $at, $limit)
                    """, ("$qualification", qualification.Id), ("$lot", lotId), ("$planner", planner), ("$at", now),
                    ("$limit", particleUpperLimit));
                AddHistory(db, tx, lot, "QUALIFICATION_PLANNED", "API", $"#{qualification.Id} by {planner}",
                    equipmentId: qualification.EquipmentId, ppid: lot.Step?.Ppid);
            }
            Enqueue(db, tx, lot with { SelectedEquipmentId = qualification?.EquipmentId }, OutboxCommand.Register, RegisterPayload(lot));
            tx.Commit();
            Notify();
            return (lot, true);
        }
    }

    /// <summary>改優先順序或交期（例如升成急件），記在履歷。只給其中一個時另一個不變。</summary>
    public Lot ChangePriority(string lotId, PriorityRequest request)
    {
        var priority = ValidPriority(request.Priority);
        var dueAt = ValidDueAt(request.DueAt);
        if (priority is null && dueAt is null)
            throw new MesException(400, "invalid_priority", "give priority (1-5) or dueAt");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            if (lot.State == LotState.Completed)
                throw new MesException(409, "lot_completed", $"lot {lotId} is completed");
            var after = lot with { Priority = priority ?? lot.Priority, DueAt = dueAt ?? lot.DueAt };
            if (after == lot)
                return lot;
            lot = UpdateLot(db, tx, lot, after);
            AddHistory(db, tx, lot, "PRIORITY", "API",
                $"priority {lot.Priority}" + (lot.DueAt is null ? "" : $", due {lot.DueAt}") + $" by {request.ChangedBy ?? "unknown"}"
                + (string.IsNullOrWhiteSpace(request.Comment) ? "" : $": {request.Comment}"));
            tx.Commit();
            return lot;
        }
    }

    private static int? ValidPriority(int? priority) => priority switch
    {
        null => null,
        >= HotPriority and <= LowestPriority => priority,
        _ => throw new MesException(400, "invalid_priority", $"priority must be {HotPriority} (hot) to {LowestPriority}"),
    };

    /// <summary>交期統一存成 UTC、毫秒，和其他時間欄位同一個格式（字串比較就是時間比較）。</summary>
    private static string? ValidDueAt(string? dueAt)
    {
        if (dueAt is null)
            return null;
        if (!DateTimeOffset.TryParse(dueAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            throw new MesException(400, "invalid_due_at", "dueAt must be an ISO 8601 time");
        return parsed.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    }

    /// <summary>track-in 前的檢查：批次在這一站 WAITING、沒有 hold、這一站有機台。實際開工由呼叫端送給 EAP。</summary>
    public (Lot Lot, RouteStep Step) CheckTrackIn(string lotId)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            if (lot.State != LotState.Waiting || lot.Step is not { } step)
                throw new MesException(409, "not_waiting", $"lot {lotId} is {lot.State}");
            AddQTimeHold(db, tx, lot, Now());
            var onHold = QueryHolds(db, tx, lotId, activeOnly: true).Count > 0;
            tx.Commit();
            if (onHold)
                throw new MesException(409, "lot_on_hold", $"lot {lotId} is on hold");
            return (lot, step);
        }
    }

    public IReadOnlyList<string> EligibleEquipment(Lot lot)
    {
        if (lot.Step is not { } step)
            return [];
        using var db = Open();
        if (lot.IsQualification)
        {
            using var command = Command(db, null, """
                SELECT q.equipment_id FROM qualification_attempt a
                JOIN equipment_qualification q ON q.id = a.qualification_id
                WHERE a.lot_id = $lot AND q.released_at IS NULL
                """, ("$lot", lot.LotId));
            return command.ExecuteScalar() is string equipment ? [equipment] : [];
        }
        string[] candidates = lot.SelectedEquipmentId is { } selected ? [selected]
            : dualTools ? [step.EquipmentId, SecondaryEquipment] : [step.EquipmentId];
        return candidates.Where(tool => !PendingQualification(db, null, tool)).ToArray();
    }

    public RouteStep SelectTool(Lot lot, RouteStep step, string? equipmentId)
    {
        var eligible = EligibleEquipment(lot);
        var selected = equipmentId ?? (lot.IsQualification ? eligible.SingleOrDefault() : lot.EquipmentId);
        if (selected is null || !eligible.Contains(selected, StringComparer.Ordinal))
            throw new MesException(409, "equipment_not_eligible", $"{selected} cannot run {lot.LotId} at {step.Operation}");
        return step with { EquipmentId = selected };
    }

    // 開工結果不明時保留選機，等同一台重試或收到開工事件，避免同批跨機台重送。
    public void ReserveTool(string lotId, string operation, string equipmentId)
    {
        lock (gate)
        {
            var (lot, step) = CheckTrackIn(lotId);
            if (step.Operation != operation)
                throw new MesException(409, "operation_changed", $"{lotId} moved to {step.Operation}");
            SelectTool(lot, step, equipmentId);
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (QueryLots(db, tx, """
                WHERE lot_id <> $lot AND (selected_equipment_id = $tool
                    OR (selected_equipment_id IS NULL AND state = 'RUNNING' AND $tool = $primary))
                """, ("$lot", lotId), ("$tool", equipmentId), ("$primary", step.EquipmentId)).Any())
                throw new MesException(409, "equipment_reserved", $"{equipmentId} is reserved for another lot");
            UpdateLot(db, tx, lot, lot with { SelectedEquipmentId = equipmentId });
            // Track-in 已在所選機台完成登記，另一台的舊登記不該擋住 PAUSE。
            Execute(db, tx, """
                UPDATE outbox SET status = $done, completed_at = $now, last_error = NULL
                WHERE lot_id = $lot AND command = $register AND status = $pending
                  AND COALESCE(equipment_id, $primary) <> $tool
                """, ("$done", OutboxStatus.Done), ("$now", Now()), ("$lot", lotId),
                ("$register", OutboxCommand.Register), ("$pending", OutboxStatus.Pending),
                ("$primary", step.EquipmentId), ("$tool", equipmentId));
            tx.Commit();
        }
    }

    public void ReleaseTool(string lotId, string operation, string equipmentId)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault();
            if (lot is { State: LotState.Waiting } && lot.Step?.Operation == operation && lot.SelectedEquipmentId == equipmentId)
                UpdateLot(db, tx, lot, lot with { SelectedEquipmentId = null });
            tx.Commit();
        }
    }

    /// <summary>EAP 接受開工後記錄 track-in；EAP 的 PROCESS_STARTED 也會呼叫，兩邊誰先到都一樣。</summary>
    public Lot TrackIn(string lotId, string operation, string source, string? refId = null)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            if (lot.Step?.Operation != operation || lot.State != LotState.Waiting)
                return lot;
            lot = StartWaitingLot(db, tx, lot, source, $"{lot.EquipmentId} {lot.Step!.Ppid}", refId);
            tx.Commit();
            Notify();
            return lot;
        }
    }

    private Lot StartWaitingLot(SqliteConnection db, SqliteTransaction tx, Lot lot, string source, string? detail, string? refId)
    {
        // 如果設備已經開始但 MES 才收到確認，照記開工並對逾時或已 hold 的批次要求 PAUSE。
        AddQTimeHold(db, tx, lot, Now());
        lot = UpdateLot(db, tx, lot, lot with { State = LotState.Running });
        AddHistory(db, tx, lot, "TRACK_IN", source, detail, refId, equipmentId: lot.EquipmentId, ppid: lot.Step?.Ppid);
        return QueryHolds(db, tx, lot.LotId, activeOnly: true).Count == 0
            ? lot : RequestPause(db, tx, lot, "lot was on hold when processing started");
    }

    /// <summary>機台加工完成（EAP 的 PROCESS_COMPLETED）：track-out，前進到下一站；有 hold 也照記，因為加工已經做完了。</summary>
    private Lot TrackOut(SqliteConnection db, SqliteTransaction tx, Lot lot, string source, string? refId)
    {
        var finished = lot.Step!;
        var lotBeforeEquipment = lot.EquipmentId;
        var next = lot.StepIndex + 1;
        var state = next >= lot.Route.Steps.Count ? LotState.Completed : LotState.Waiting;
        var at = clock.GetUtcNow();
        var qTimeDueAt = state == LotState.Waiting && qTimeSeconds > 0 ? Timestamp(at.AddSeconds(qTimeSeconds)) : null;
        lot = UpdateLot(db, tx, lot, lot with
        {
            StepIndex = next, State = state, PauseRequested = false, WaitingSince = Timestamp(at),
            SelectedEquipmentId = null, QTimeDueAt = qTimeDueAt, QTimeReleased = false,
        });
        AddHistory(db, tx, lot, "TRACK_OUT", source, $"finished {finished.Operation} on {lotBeforeEquipment}", refId, finished.Operation, lotBeforeEquipment, finished.Ppid);
        if (qTimeDueAt is not null)
            AddHistory(db, tx, lot, "QTIME_WINDOW", "MES", $"next operation must start before {qTimeDueAt}");
        if (state == LotState.Waiting)
            Enqueue(db, tx, lot, OutboxCommand.Register, RegisterPayload(lot));
        return lot;
    }

    // ───────────────────────────── Hold ─────────────────────────────

    /// <summary>
    /// 加一筆 hold。冪等：同一個 refId（例如 FDC 的 fdcEventId）只會建立一次。
    /// 批次正在加工、且這是第一筆有效的 hold 時，同一個交易裡排入 PAUSE。
    /// </summary>
    public (Hold Hold, bool Created) PlaceHold(string lotId, string reasonCode, string source, string? comment = null, string? waferId = null, string? refId = null)
    {
        if (!IdPattern().IsMatch(reasonCode))
            throw new MesException(400, "invalid_hold", "reasonCode is required");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var result = PlaceHold(db, tx, lotId, reasonCode, source, comment, waferId, refId);
            tx.Commit();
            Notify();
            return result;
        }
    }

    private (Hold Hold, bool Created) PlaceHold(SqliteConnection db, SqliteTransaction tx, string lotId, string reasonCode, string source,
        string? comment, string? waferId, string? refId, string? equipmentId = null, string? chamber = null, DateTimeOffset? sourceAt = null)
    {
        var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
        if (refId is not null && QueryHolds(db, tx, lotId, false).FirstOrDefault(h => h.RefId == refId) is { } same)
            return (same, false);
        if (lot.State == LotState.Completed)
            throw new MesException(409, "lot_completed", $"lot {lotId} has completed its route");
        var id = Insert(db, tx, """
            INSERT INTO holds (lot_id, reason_code, source, comment, wafer_id, ref_id, operation, created_at)
            VALUES ($lot, $reason, $source, $comment, $wafer, $ref, $op, $now)
            """, ("$lot", lotId), ("$reason", reasonCode), ("$source", source), ("$comment", comment), ("$wafer", waferId),
            ("$ref", refId), ("$op", lot.Step?.Operation), ("$now", Now()));
        AddHistory(db, tx, lot, "HOLD", source, $"#{id} {reasonCode}" + (comment is null ? "" : $": {comment}"), refId,
            equipmentId: equipmentId ?? (lot.State == LotState.Running ? lot.EquipmentId : null), chamber: chamber, sourceAt: sourceAt);
        if (lot.State == LotState.Running && !lot.PauseRequested)
            RequestPause(db, tx, lot, $"hold #{id} {reasonCode}");
        return (QueryHolds(db, tx, lotId, false).Single(h => h.HoldId == id), true);
    }

    public void RetainHold(string lotId, long holdId, string? reviewedBy, string? comment, Guid? requestId)
    {
        var actor = reviewedBy?.Trim() ?? "";
        var note = comment?.Trim() ?? "";
        if (!IdPattern().IsMatch(actor) || note.Length is 0 or > 1000 || requestId is null || requestId == Guid.Empty)
            throw new MesException(400, "invalid_hold_review", "reviewedBy (operator ID), comment (1-1000 characters) and requestId (UUID) are required");

        const string action = "HOLD_RETAINED";
        var detail = FormattableString.Invariant($"#{holdId} by {actor}: {note}");
        var reference = requestId.Value.ToString("D");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            var hold = FindHold(db, tx, lotId, holdId);
            using var prior = Command(db, tx, """
                SELECT detail FROM history WHERE lot_id = $lot AND action = $action AND ref_id = $ref
                """, ("$lot", lotId), ("$action", action), ("$ref", reference));
            if (prior.ExecuteScalar() is string recorded)
            {
                if (recorded != detail)
                    throw new MesException(409, "hold_review_conflict", "requestId is already used for a different review on this lot");
                return;
            }
            if (!hold.Active)
                throw new MesException(409, "hold_released", $"hold #{holdId} is already released");
            AddHistory(db, tx, lot, action, "API", detail, reference, operation: hold.Operation);
            tx.Commit();
        }
    }

    private static Hold FindHold(SqliteConnection db, SqliteTransaction tx, string lotId, long holdId) =>
        QueryHolds(db, tx, lotId, false).FirstOrDefault(h => h.HoldId == holdId)
        ?? throw new MesException(404, "unknown_hold", $"lot {lotId} has no hold #{holdId}");

    /// <summary>解除 hold。冪等：已解除的再解除一次回傳原本的紀錄。最後一筆解除、且之前因 hold 要求過 PAUSE 時排入 RESUME。</summary>
    public Hold ReleaseHold(string lotId, long holdId, string? by, string? comment)
    {
        if (string.IsNullOrWhiteSpace(by))
            throw new MesException(400, "invalid_release", "releasedBy is required");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            var hold = FindHold(db, tx, lotId, holdId);
            if (!hold.Active)
                return hold;
            Execute(db, tx, "UPDATE holds SET released_at = $now, released_by = $by, release_comment = $comment WHERE hold_id = $id",
                ("$now", Now()), ("$by", by), ("$comment", comment), ("$id", holdId));
            if (hold.Source == "MES" && hold.ReasonCode == QTimeHoldReason && hold.RefId == QTimeRef(lot))
                lot = UpdateLot(db, tx, lot, lot with { QTimeReleased = true });
            AddHistory(db, tx, lot, "RELEASE", "API", $"#{holdId} {hold.ReasonCode} by {by}" + (comment is null ? "" : $": {comment}"),
                equipmentId: lot.State == LotState.Running ? lot.EquipmentId : null);
            if (QueryHolds(db, tx, lotId, activeOnly: true).Count == 0 && lot.State == LotState.Running && lot.PauseRequested)
            {
                lot = UpdateLot(db, tx, lot, lot with { PauseRequested = false });
                Enqueue(db, tx, lot, OutboxCommand.Resume, null);
                AddHistory(db, tx, lot, "RESUME_REQUESTED", "MES", "all holds released");
            }
            tx.Commit();
            Notify();
            return QueryHolds(db, null, lotId, false).Single(h => h.HoldId == holdId);
        }
    }

    private Lot RequestPause(SqliteConnection db, SqliteTransaction tx, Lot lot, string why)
    {
        lot = UpdateLot(db, tx, lot, lot with { PauseRequested = true });
        Enqueue(db, tx, lot, OutboxCommand.Pause, null);
        AddHistory(db, tx, lot, "PAUSE_REQUESTED", "MES", why);
        return lot;
    }

    // ───────────────────────────── 事件 ─────────────────────────────

    /// <summary>
    /// 套用 EAP 事件（contracts/eap-events.md）：PROCESS_STARTED → track-in，PROCESS_COMPLETED → track-out。
    /// 以 eventId 去重（和狀態變更同一個交易），RabbitMQ 重送不會重複過站。回傳 true 表示有改變。
    /// </summary>
    public bool ApplyEapEvent(string eventId, string kind, string? lotId, string? equipmentId = null, string? ppid = null, IReadOnlyDictionary<string, uint>? particleCountsByChamber = null)
    {
        if (kind is not ("PROCESS_STARTED" or "PROCESS_COMPLETED") || lotId is null)
            return false;
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault();
            // 不是 MES 建立的批次（例如模擬機台的 --auto-run）：不管。
            if (lot is null || (equipmentId is not null && equipmentId != lot.EquipmentId)
                || (ppid is not null && ppid != lot.Step?.Ppid) || !FirstTime(db, tx, eventId, kind))
                return false;
            if (kind == "PROCESS_STARTED" && lot.State == LotState.Waiting)
            {
                StartWaitingLot(db, tx, lot, "EAP", "equipment started processing", eventId);
            }
            else if (kind == "PROCESS_COMPLETED" && lot.State == LotState.Running)
            {
                TrackOut(db, tx, lot, "EAP", eventId);
                RecordParticleResult(db, tx, lot, eventId, particleCountsByChamber);
            }
            // 一般情況：API track-in 後機台回報開工，記下確認即可
            else if (kind == "PROCESS_STARTED" && lot.State == LotState.Running)
                AddHistory(db, tx, lot, "PROCESS_STARTED", "EAP", "equipment confirmed processing started", eventId,
                    equipmentId: lot.EquipmentId, ppid: lot.Step?.Ppid);
            else
                AddHistory(db, tx, lot, "IGNORED_EVENT", "EAP", $"{kind} while {lot.State}", eventId);
            tx.Commit();
            Notify();
            return true;
        }
    }

    /// <summary>
    /// 套用 FDC 或良率監控的事件：action 為 HOLD_LOT、且批次沒有同一個原因的未解除 hold 時建立 hold
    /// （refId = 訊息 ID，冪等）；其他事件（WARNING、沒有 action 的 ALARM）只記在履歷。
    /// 不同原因各自判斷：FDC hold 還在時，良率監控的 hold 照樣建立，工程師要分別處理。
    /// </summary>
    public bool ApplyHoldSignal(HoldSignal signal)
    {
        if (signal.LotId is null)
            return false;
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", signal.LotId)).FirstOrDefault();
            if (lot is null || !FirstTime(db, tx, signal.MessageId, signal.Kind))
                return false;
            // 同一段異常會連續好幾片 ALARM：已經有同原因的未解除 hold 時只記履歷，不重複 hold；
            // 解除之後再出現 ALARM 就是新的異常，建立新的 hold。
            var active = QueryHolds(db, tx, lot.LotId, activeOnly: true).FirstOrDefault(h => h.ReasonCode == signal.ReasonCode);
            if (signal.Action == "HOLD_LOT" && lot.State != LotState.Completed && active is null)
                PlaceHold(db, tx, lot.LotId, signal.ReasonCode, signal.Source, signal.Summary, signal.WaferId, signal.MessageId, signal.EquipmentId, signal.Chamber, signal.SourceAt);
            else if (active is not null)
                AddHistory(db, tx, lot, signal.Kind, signal.Source, $"{signal.WaferId} {signal.Summary} (already on hold #{active.HoldId})", signal.MessageId, equipmentId: signal.EquipmentId, chamber: signal.Chamber, sourceAt: signal.SourceAt);
            else
                AddHistory(db, tx, lot, signal.Kind, signal.Source, $"{signal.WaferId} {signal.Summary}", signal.MessageId, equipmentId: signal.EquipmentId, chamber: signal.Chamber, sourceAt: signal.SourceAt);
            tx.Commit();
            Notify();
            return true;
        }
    }

    private bool FirstTime(SqliteConnection db, SqliteTransaction tx, string messageId, string kind) =>
        Execute(db, tx, "INSERT OR IGNORE INTO processed_messages (message_id, kind, at) VALUES ($id, $kind, $now)",
            ("$id", messageId), ("$kind", kind), ("$now", Now())) == 1;

    // ───────────────────────────── Outbox ─────────────────────────────

    /// <summary>
    /// 到期、可以送的指令：每個批次只取最早一筆未完成的，前一筆沒送成功之前不送下一筆（PAUSE 一定在 RESUME 之前）。
    /// </summary>
    public IReadOnlyList<OutboxItem> DueOutbox()
    {
        using var db = Open();
        var pending = QueryOutbox(db, "WHERE status = $status ORDER BY id", ("$status", OutboxStatus.Pending));
        var now = Now();
        return [.. pending.GroupBy(i => i.LotId).Select(g => g.First()).Where(i => string.CompareOrdinal(i.NextAttemptAt, now) <= 0)];
    }

    public void CompleteOutbox(long id, string status, string detail)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var item = QueryOutbox(db, tx, "WHERE id = $id", ("$id", id)).Single();
            if (item.Status != OutboxStatus.Pending)
                return;
            Execute(db, tx, "UPDATE outbox SET status = $status, attempts = attempts + 1, completed_at = $now, last_error = $error WHERE id = $id",
                ("$status", status), ("$now", Now()), ("$error", status == OutboxStatus.Done ? null : detail), ("$id", id));
            if (QueryLots(db, tx, "WHERE lot_id = $id", ("$id", item.LotId)).FirstOrDefault() is { } lot)
                AddHistory(db, tx, lot, status == OutboxStatus.Done ? $"EAP_{item.Command}" : $"EAP_{item.Command}_FAILED", "EAP", detail, $"outbox-{id}", equipmentId: item.EquipmentId);
            tx.Commit();
        }
    }

    public void RetryOutbox(long id, string error, TimeSpan delay)
    {
        lock (gate)
        {
            using var db = Open();
            Execute(db, null, "UPDATE outbox SET attempts = attempts + 1, last_error = $error, next_attempt_at = $next WHERE id = $id AND status = $pending",
                ("$error", error), ("$pending", OutboxStatus.Pending), ("$next", (clock.GetUtcNow() + delay).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")), ("$id", id));
        }
    }

    private void Enqueue(SqliteConnection db, SqliteTransaction tx, Lot lot, string command, string? payload)
    {
        var now = Now();
        Execute(db, tx, """
            INSERT INTO outbox (lot_id, command, payload, status, attempts, created_at, next_attempt_at, equipment_id)
            VALUES ($lot, $command, $payload, $status, 0, $now, $now, $equipment)
            """, ("$lot", lot.LotId), ("$command", command), ("$payload", payload), ("$status", OutboxStatus.Pending), ("$now", now), ("$equipment", lot.EquipmentId));
    }

    /// <summary>登記給 EAP 的內容；recipeParameters 是 R2R 給的配方參數，沒有時不帶。</summary>
    public static string RegisterPayload(Lot lot, IReadOnlyDictionary<string, double>? recipeParameters = null) =>
        recipeParameters is { Count: > 0 }
            ? JsonSerializer.Serialize(new { lotId = lot.LotId, carrierId = lot.CarrierId, waferIds = lot.WaferIds, ppid = lot.Step!.Ppid, recipeParameters })
            : JsonSerializer.Serialize(new { lotId = lot.LotId, carrierId = lot.CarrierId, waferIds = lot.WaferIds, ppid = lot.Step!.Ppid });

    /// <summary>只記一筆履歷（例如 track-in 用的 R2R 參數），不改變批次狀態。</summary>
    public void Record(string lotId, string action, string source, string? detail, string? refId = null,
        string? equipmentId = null, string? ppid = null)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            AddHistory(db, tx, lot, action, source, detail, refId, equipmentId: equipmentId, ppid: ppid);
            tx.Commit();
        }
    }

    private void Notify() => OutboxChanged?.Invoke();

    private static MesException UnknownLot(string lotId) => new(404, "unknown_lot", $"lot {lotId} does not exist");
}
