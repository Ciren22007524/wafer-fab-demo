namespace Mes.Api;

/// <summary>批次的製程狀態。hold 和這個狀態分開：任何狀態都可以有 hold，有 hold 時不能 track-in。</summary>
public static class LotState
{
    /// <summary>在目前這一站等待加工。</summary>
    public const string Waiting = "WAITING";
    /// <summary>已 track-in，機台加工中（或被 PAUSE）。</summary>
    public const string Running = "RUNNING";
    /// <summary>走完整條路線。</summary>
    public const string Completed = "COMPLETED";
}

/// <summary>路線上的一站：在哪台機台、用哪個配方。</summary>
public sealed record RouteStep(string Operation, string EquipmentId, string Ppid);

public sealed record Route(string RouteId, IReadOnlyList<RouteStep> Steps);

public static class Routes
{
    /// <summary>展示路線：兩站都在模擬蝕刻機上，配方不同（主蝕刻、過蝕刻）。</summary>
    public static readonly Route EtchDemo = new("ETCH-DEMO", [
        new("1100-MAIN-ETCH", "ETCH-DEMO-01", "ET-DEMO-A"),
        new("1200-OVER-ETCH", "ETCH-DEMO-01", "ET-DEMO-B"),
    ]);

    /// <summary>重播 BOSCH 資料的矽深蝕刻，只有一站。</summary>
    public static readonly Route BoschEtch = new("BOSCH-ETCH", [new("DEEP-SI-ETCH", "ETCH-DEMO-01", "BOSCH-DSIE")]);

    public static readonly Route[] QualificationRoutes =
    [
        new("QUAL-ETCH-A", [EtchDemo.Steps[0]]),
        new("QUAL-ETCH-B", [EtchDemo.Steps[1]]),
    ];

    public static readonly IReadOnlyDictionary<string, Route> All =
        QualificationRoutes.Prepend(BoschEtch).Prepend(EtchDemo).ToDictionary(route => route.RouteId);
}

/// <summary>
/// 一個 FOUP 一批，片號依 slot 由小到大。StepIndex 等於路線長度時表示已完成。
/// Priority（1 急件～5）、DueAt（交期）給派工用；WaitingSince 是開始在目前這一站等待的時間（建立或上一站 track-out）。
/// </summary>
public sealed record Lot(
    string LotId, string CarrierId, string Product, string RouteId, int StepIndex, string State,
    IReadOnlyList<string> WaferIds, bool PauseRequested, string CreatedAt, string UpdatedAt,
    int Priority = LotService.DefaultPriority, string? DueAt = null, string? WaitingSince = null, string? SelectedEquipmentId = null,
    string? QTimeDueAt = null, bool QTimeReleased = false, int ReworkCount = 0)
{
    public bool IsQualification => Routes.QualificationRoutes.Any(route => route.RouteId == RouteId);
    public string? EquipmentId => SelectedEquipmentId ?? Step?.EquipmentId;
    public Route Route => Routes.All[RouteId];
    public RouteStep? Step => StepIndex < Route.Steps.Count ? Route.Steps[StepIndex] : null;
}

public sealed record Hold(
    long HoldId, string LotId, string ReasonCode, string Source, string? Comment, string? WaferId, string? RefId,
    string? Operation, string CreatedAt, string? ReleasedAt, string? ReleasedBy, string? ReleaseComment)
{
    public bool Active => ReleasedAt is null;
}

public sealed record HistoryEntry(
    long Id, string LotId, string At, string Action, string? Operation, string State, string Source, string? Detail, string? RefId, string? EquipmentId = null, string? Ppid = null, string? Chamber = null, string? SourceAt = null);

/// <summary>待送給 EAP 的指令（outbox）：和造成它的狀態變更在同一個交易寫入，由背景依序送出。</summary>
public sealed record OutboxItem(
    long Id, string LotId, string Command, string? Payload, string Status, int Attempts, string CreatedAt,
    string NextAttemptAt, string? LastError, string? CompletedAt, string? EquipmentId = null);

public static class OutboxCommand
{
    /// <summary>把批次登記給 EAP（片號、FOUP、配方），FOUP 放上 load port 時 EAP 才能驗證。</summary>
    public const string Register = "REGISTER";
    public const string Pause = "PAUSE";
    public const string Resume = "RESUME";
}

public static class OutboxStatus
{
    public const string Pending = "PENDING";
    public const string Done = "DONE";
    /// <summary>EAP 明確拒絕（不是暫時性錯誤），不再重送。</summary>
    public const string Failed = "FAILED";
}

/// <summary>業務規則不允許時丟出，API 轉成對應的 HTTP 狀態碼。</summary>
public sealed class MesException(int status, string error, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Error { get; } = error;
}
