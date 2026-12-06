using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eap.Contracts;

/// <summary>EAP 發布到 MQTT 的標準事件，格式見 contracts/eap-events.md。</summary>
public static class Topics
{
    /// <summary>fab/{area}/{equipmentId}/events：事件，QoS 1。</summary>
    public static string Events(string equipmentId, string area = EquipmentInfo.Area) => $"fab/{area}/{equipmentId}/events";
    /// <summary>fab/{area}/{equipmentId}/status：ONLINE／OFFLINE，retained。</summary>
    public static string Status(string equipmentId, string area = EquipmentInfo.Area) => $"fab/{area}/{equipmentId}/status";
}

public sealed record EapEvent
{
    public required string EventId { get; init; }
    /// <summary>EAP 每次啟動產生新的 epoch；同一個 epoch 內 seq 從 1 開始單調遞增。</summary>
    public required string Epoch { get; init; }
    public required long Seq { get; init; }
    public required string EquipmentId { get; init; }
    public required string Kind { get; init; }
    public string? EquipmentTime { get; init; }
    public required string ReceivedAt { get; init; }
    public string? LotId { get; init; }
    public string? WaferId { get; init; }
    /// <summary>WAFER_ARRIVED／WAFER_DEPARTED／MEASUREMENT：LP1、TM、PM1、PM2。</summary>
    public string? Location { get; init; }
    /// <summary>晶圓在 FOUP 裡的 slot（1–25）。</summary>
    public int? Slot { get; init; }
    public double? Value { get; init; }
    public string? Unit { get; init; }
    /// <summary>METROLOGY：這片實際用的蝕刻時間（秒）。</summary>
    public double? EtchTimeS { get; init; }
    public uint? Alid { get; init; }
    public string? AlarmText { get; init; }
    public string? ProcessState { get; init; }
    public string? Ppid { get; init; }
    public bool? Connected { get; init; }
    // ---- SEMI E87 載具管理 ----
    public string? CarrierId { get; init; }
    public int? PortId { get; init; }
    /// <summary>SLOT_MAP_READ：25 格，值為 E87 SlotState 名稱（EMPTY、CORRECTLY_OCCUPIED…）。</summary>
    public string[]? SlotMap { get; init; }
    public string? CarrierIdStatus { get; init; }
    public string? SlotMapStatus { get; init; }
    public string? CarrierAccessStatus { get; init; }
    public string? PortTransferState { get; init; }
    // ---- SEMI E90 晶圓追蹤 ----
    /// <summary>AT_SOURCE、AT_WORK、AT_DESTINATION。</summary>
    public string? SubstrateLocationState { get; init; }
    /// <summary>NEEDS_PROCESSING、IN_PROCESS、PROCESSED…</summary>
    public string? SubstrateProcessingState { get; init; }
    // ---- SEMI E40 / E94 工作 ----
    public string? PrJobId { get; init; }
    /// <summary>QUEUED、SETTING_UP、PROCESSING、PROCESS_COMPLETE…</summary>
    public string? PrJobState { get; init; }
    public string? CtrlJobId { get; init; }
    /// <summary>QUEUED、SELECTED、EXECUTING、COMPLETED…</summary>
    public string? CtrlJobState { get; init; }
    // ---- SECS Stream 12 晶圓圖 ----
    /// <summary>WAFER_MAP：每列一個字串，'1' 良品、'X' 缺陷、'.' 晶圓外。</summary>
    public string[]? WaferMap { get; init; }
    public int? DefectDies { get; init; }
    /// <summary>RMS_CHECK：配方檢查是否通過；Reason 為未通過原因。</summary>
    public bool? Ok { get; init; }
    public string? Reason { get; init; }
    public SecsRef? Secs { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>列舉名稱轉成事件裡用的大寫底線格式：VerificationOk → VERIFICATION_OK。</summary>
    public static string Name<T>(T value) where T : struct, Enum =>
        string.Concat(value.ToString().Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + c : c.ToString())).ToUpperInvariant();
}

public sealed record SecsRef(int Stream, int Function, uint? Ceid = null);

/// <summary>事件種類。</summary>
public static class EventKind
{
    public const string WaferArrived = "WAFER_ARRIVED";
    public const string WaferDeparted = "WAFER_DEPARTED";
    public const string Measurement = "MEASUREMENT";
    /// <summary>integrated metrology：蝕刻深度（nm）與實際用的蝕刻時間。</summary>
    public const string Metrology = "METROLOGY";
    public const string AlarmSet = "ALARM_SET";
    public const string AlarmClear = "ALARM_CLEAR";
    public const string ProcessStarted = "PROCESS_STARTED";
    public const string ProcessCompleted = "PROCESS_COMPLETED";
    public const string ProcessState = "PROCESS_STATE";
    public const string Heartbeat = "HEARTBEAT";
    public const string Connection = "CONNECTION";
    public const string RmsCheck = "RMS_CHECK";
    public const string CarrierIdRead = "CARRIER_ID_READ";
    public const string SlotMapRead = "SLOT_MAP_READ";
    public const string CarrierState = "CARRIER_STATE";
    public const string PortState = "PORT_STATE";
    /// <summary>EAP 對 carrier ID／slot map 的驗證結果（EAP 自己發布，Ok／Reason）。</summary>
    public const string CarrierCheck = "CARRIER_CHECK";
    /// <summary>E90：晶圓開始加工或加工完成。</summary>
    public const string SubstrateProcessing = "SUBSTRATE_PROCESSING";
    public const string ProcessJobState = "PROCESS_JOB_STATE";
    public const string ControlJobState = "CONTROL_JOB_STATE";
    /// <summary>機台通知晶圓圖可以取了。</summary>
    public const string WaferMapReady = "WAFER_MAP_READY";
    /// <summary>EAP 用 Stream 12 取回的晶圓圖（EAP 自己發布）。</summary>
    public const string WaferMap = "WAFER_MAP";
}
