namespace Eap.Contracts;

/// <summary>模擬機台的固定識別資料（全部是展示值）。</summary>
public static class EquipmentInfo
{
    public const string EquipmentId = "ETCH-DEMO-01";
    /// <summary>機台所屬區域（AMQP routing key 第二段）。</summary>
    public const string Area = "etch";
    /// <summary>GEM MDLN：最多 20 字元。</summary>
    public const string ModelName = "ETCH-DEMO-ICP";
    /// <summary>GEM SOFTREV：最多 6 字元。</summary>
    public const string SoftwareRevision = "1.0.0";
    public const ushort DeviceId = 0;
    public const int HsmsPort = 5000;
}

/// <summary>狀態變數 ID（S1F3 / S1F4）。</summary>
public static class Svid
{
    public const uint ControlState = 1001;
    public const uint ProcessState = 1002;
    public const uint CurrentPpid = 1003;
    /// <summary>靜電吸盤（ESC chuck）溫度，°C。</summary>
    public const uint ChuckTemperature = 1004;
    public const uint LotId = 1005;
    /// <summary>GEM Clock，格式 YYYYMMDDhhmmsscc（16 字元）。</summary>
    public const uint Clock = 1006;

    // ---- 感測訊號 trace（S2F23／S6F1），只有重播 BOSCH 資料的機台才有 ----
    /// <summary>chamber 裡正在加工的晶圓。</summary>
    public const uint TraceWaferId = 1007;
    /// <summary>這片從紀錄開始經過的秒數（F4）。</summary>
    public const uint ProcessTime = 1008;
    /// <summary>第 i 個感測器的 SVID 是 SensorBase + i，順序見機台的 S1F11／S1F12。</summary>
    public const uint SensorBase = 3001;
    public static readonly uint[] TraceContext = [LotId, TraceWaferId, ProcessTime];

    /// <summary>S1F3 帶空清單時回報的全部 SVID，順序固定。</summary>
    public static readonly uint[] All = [ControlState, ProcessState, CurrentPpid, ChuckTemperature, LotId];
}

/// <summary>事件資料變數（DVVAL），只在對應事件發生時有值。</summary>
public static class Dvid
{
    public const uint WaferId = 2001;
    /// <summary>晶圓所在位置：LP1（load port 上的 FOUP）、TM（機械手臂）、PM1／PM2（chamber）。</summary>
    public const uint Location = 2002;
    public const uint MeasurementValue = 2003;
    public const uint MeasurementUnit = 2004;
    /// <summary>晶圓在 FOUP 裡的 slot（1–25）。</summary>
    public const uint Slot = 2005;

    // ---- SEMI E87 載具管理 ----
    public const uint CarrierId = 2006;
    /// <summary>Load port 編號（PTN），U1。</summary>
    public const uint PortId = 2007;
    /// <summary>25 個 slot 的狀態，<L U1...>，值見 <see cref="SlotState"/>。</summary>
    public const uint SlotMap = 2008;
    /// <summary>值見 <see cref="VerificationStatus"/>。</summary>
    public const uint CarrierIdStatus = 2009;
    /// <summary>值見 <see cref="VerificationStatus"/>。</summary>
    public const uint SlotMapStatus = 2010;
    /// <summary>值見 <see cref="CarrierAccessStatus"/>。</summary>
    public const uint CarrierAccessStatus = 2011;
    /// <summary>值見 <see cref="PortTransferState"/>。</summary>
    public const uint PortTransferState = 2012;

    // ---- SEMI E90 晶圓追蹤 ----
    /// <summary>值見 <see cref="SubstrateLocationState"/>。</summary>
    public const uint SubstrateLocationState = 2013;
    /// <summary>值見 <see cref="SubstrateProcessingState"/>。</summary>
    public const uint SubstrateProcessingState = 2014;

    // ---- SEMI E40 / E94 工作 ----
    public const uint PrJobId = 2015;
    /// <summary>值見 <see cref="ProcessJobState"/>。</summary>
    public const uint PrJobState = 2016;
    public const uint CtrlJobId = 2017;
    /// <summary>值見 <see cref="ControlJobState"/>。</summary>
    public const uint CtrlJobState = 2018;

    // ---- 量測（integrated metrology） ----
    /// <summary>這片實際用的蝕刻時間（秒，F4）：配方的 etchTimeS，或 process job 帶的 R2R 調整值。</summary>
    public const uint EtchTime = 2019;
    public const uint MaintenanceRecord = 2020;
    public const uint ParticleCountsByChamber = 2021;
}

/// <summary>
/// E40 process job 可調的配方參數（PRRECIPEMETHOD=2，RCPPARNM）。每個 chamber 各自一個蝕刻時間，
/// 名稱為 "{chamber}.EtchTimeS"，值必須在配方 etchTimeS 的 ±<see cref="MaxDeviation"/> 內。
/// </summary>
public static class RecipeParameter
{
    public const string EtchTimeSuffix = ".EtchTimeS";
    /// <summary>機台端的安全範圍：相對配方標稱值最多偏離 10%。</summary>
    public const double MaxDeviation = 0.10;

    public static string EtchTime(string chamber) => chamber + EtchTimeSuffix;
}

/// <summary>E40 Process Job 狀態（數值依 E40）。</summary>
public enum ProcessJobState : byte
{
    Queued = 0,
    SettingUp = 1,
    WaitingForStart = 2,
    Processing = 3,
    ProcessComplete = 4,
    Pausing = 6,
    Paused = 7,
    Stopping = 8,
    Aborting = 9,
}

/// <summary>E94 Control Job 狀態（數值依 E94）。</summary>
public enum ControlJobState : byte
{
    Queued = 0,
    Selected = 1,
    WaitingForStart = 2,
    Executing = 3,
    Paused = 4,
    Completed = 5,
}

/// <summary>E87 S3F17 的 carrier 屬性名稱。</summary>
public static class CarrierAttribute
{
    /// <summary>每個 slot 的 &lt;L &lt;A LOTID&gt; &lt;A SUBSTRATEID&gt;&gt;，空 slot 為空字串。</summary>
    public const string ContentMap = "ContentMap";
}

/// <summary>E94 S14F9 Control Job 屬性名稱。</summary>
public static class ControlJobAttribute
{
    public const string ObjectType = "ControlJob";
    public const string ObjId = "ObjID";
    /// <summary>&lt;L &lt;A PRJOBID&gt;...&gt;：這個 control job 依序執行的 process job。</summary>
    public const string ProcessingCtrlSpec = "ProcessingCtrlSpec";
    /// <summary>Boolean：true 為自動開始（material 到齊就開始）。</summary>
    public const string StartMethod = "StartMethod";
}

/// <summary>E90 Substrate Location State：晶圓在來源 FOUP、機台內、或已回到目的 FOUP。</summary>
public enum SubstrateLocationState : byte
{
    AtSource = 0,
    AtWork = 1,
    AtDestination = 2,
}

/// <summary>E90 Substrate Processing State。</summary>
public enum SubstrateProcessingState : byte
{
    NeedsProcessing = 0,
    InProcess = 1,
    Processed = 2,
    Aborted = 3,
    Stopped = 4,
    Rejected = 5,
    Lost = 6,
    Skipped = 7,
}

/// <summary>E87 Carrier ID Status 與 Slot Map Status 共用的驗證狀態。</summary>
public enum VerificationStatus : byte
{
    NotRead = 0,
    WaitingForHost = 1,
    VerificationOk = 2,
    VerificationFailed = 3,
}

/// <summary>E87 Carrier Accessing Status。</summary>
public enum CarrierAccessStatus : byte
{
    NotAccessed = 0,
    InAccess = 1,
    CarrierComplete = 2,
    CarrierStopped = 3,
}

/// <summary>E87 Load Port Transfer State。</summary>
public enum PortTransferState : byte
{
    OutOfService = 0,
    TransferBlocked = 1,
    ReadyToLoad = 2,
    ReadyToUnload = 3,
}

/// <summary>E87 Slot Map 每格的狀態。</summary>
public enum SlotState : byte
{
    Undefined = 0,
    Empty = 1,
    NotEmpty = 2,
    CorrectlyOccupied = 3,
    DoubleSlotted = 4,
    CrossSlotted = 5,
}

/// <summary>S3F17 CARRIERACTION。</summary>
public static class CarrierAction
{
    public const string ProceedWithCarrier = "ProceedWithCarrier";
    public const string CancelCarrier = "CancelCarrier";
}

/// <summary>S3F18 CAACK。</summary>
public static class CaAck
{
    public const byte Ok = 0;
    public const byte InvalidCommand = 1;
    public const byte CannotPerformNow = 2;
    public const byte InvalidData = 3;
}

/// <summary>集合事件 ID（S6F11）。</summary>
public static class Ceid
{
    /// <summary>晶圓到達某個位置。</summary>
    public const uint WaferArrived = 100;
    /// <summary>晶圓離開某個位置。</summary>
    public const uint WaferDeparted = 101;
    public const uint ProcessStarted = 200;
    public const uint ProcessCompleted = 201;
    /// <summary>一片晶圓在 chamber 加工完成，帶 chamber 壓力量測值。</summary>
    public const uint MeasurementCollected = 300;
    /// <summary>integrated metrology 量完一片的蝕刻深度（nm），帶實際用的蝕刻時間。</summary>
    public const uint MetrologyCollected = 310;
    public const uint ProcessStateChanged = 400;

    // ---- SEMI E87 載具管理 ----
    /// <summary>Load port 讀到 carrier ID，等待 host 驗證。</summary>
    public const uint CarrierIdRead = 500;
    /// <summary>讀到 slot map，等待 host 驗證。</summary>
    public const uint SlotMapRead = 501;
    /// <summary>Carrier 的 ID／slot map／存取狀態改變。</summary>
    public const uint CarrierStateChanged = 502;
    /// <summary>Load port 的搬送狀態改變（可放入、占用、可取走）。</summary>
    public const uint PortStateChanged = 503;

    // ---- SEMI E90 晶圓追蹤 ----
    /// <summary>晶圓的加工狀態改變（開始加工、加工完成）。</summary>
    public const uint SubstrateProcessingChanged = 600;

    // ---- SEMI E40 / E94 工作 ----
    public const uint ProcessJobStateChanged = 700;
    public const uint ControlJobStateChanged = 710;

    // ---- SECS Stream 12 晶圓圖 ----
    /// <summary>晶圓放回 FOUP，檢測結果（晶圓圖）可以用 S12F3／S12F15 取得。</summary>
    public const uint WaferMapReady = 800;

    public const uint MaintenanceRecorded = 900;

    public static readonly uint[] All =
    [
        WaferArrived, WaferDeparted, ProcessStarted, ProcessCompleted, MeasurementCollected, MetrologyCollected, ProcessStateChanged,
        CarrierIdRead, SlotMapRead, CarrierStateChanged, PortStateChanged, SubstrateProcessingChanged,
        ProcessJobStateChanged, ControlJobStateChanged, WaferMapReady, MaintenanceRecorded,
    ];
}

/// <summary>警報 ID（S5F1）。量測超限由 FDC 判斷，不是機台警報。</summary>
public static class Alid
{
    /// <summary>機械手臂拿著晶圓停住（交接失敗）。</summary>
    public const uint WaferJam = 1;
    public const uint ChuckTempSensorFail = 2;

    public static readonly IReadOnlyDictionary<uint, string> Text = new Dictionary<uint, string>
    {
        [WaferJam] = "ROBOT_WAFER_JAM",
        [ChuckTempSensorFail] = "CHUCK_TEMP_SENSOR_FAIL",
    };
}

/// <summary>S2F41 遠端指令。</summary>
public static class Rcmd
{
    public const string Start = "START";
    public const string Pause = "PAUSE";
    public const string Resume = "RESUME";
    /// <summary>自訂指令：批次加工中調整之後幾片的蝕刻時間（LOTID、{chamber}.EtchTimeS）。</summary>
    public const string AdjustEtchTime = "ADJUST_ETCH_TIME";
}

/// <summary>S2F42 HCACK。</summary>
public static class HcAck
{
    public const byte Ok = 0;
    public const byte InvalidCommand = 1;
    public const byte CannotPerformNow = 2;
    public const byte InvalidParameter = 3;
    public const byte AlreadyInState = 5;
    public const byte NoSuchObject = 6;

    public static string Describe(byte code) => code switch
    {
        Ok => "accepted",
        InvalidCommand => "command does not exist",
        CannotPerformNow => "cannot perform now",
        InvalidParameter => "at least one parameter is invalid",
        AlreadyInState => "rejected, already in desired condition",
        NoSuchObject => "no such object exists",
        _ => $"HCACK {code}",
    };
}

/// <summary>S2F42 CPACK（參數錯誤原因）。</summary>
public static class CpAck
{
    public const byte NameDoesNotExist = 1;
    public const byte IllegalValue = 2;
    public const byte IllegalFormat = 3;
}

/// <summary>S2F34 DRACK、S2F36 LRACK、S2F38 ERACK、S5F2／S5F4 ACKC5、S6F12 ACKC6 共用的「接受」值。</summary>
public static class Ack
{
    public const byte Accepted = 0;
}

/// <summary>SVID 1001，數值沿用 GEM 控制狀態編號。</summary>
public enum ControlState : byte
{
    EquipmentOffline = 1,
    OnlineRemote = 5,
}

/// <summary>SVID 1002，本專案自訂的展示用製程狀態。</summary>
public enum ProcessState : byte
{
    Idle = 0,
    Ready = 1,
    Executing = 2,
    Paused = 3,
    Alarm = 4,
}

/// <summary>S1F14 COMMACK。</summary>
public static class CommAck
{
    public const byte Accepted = 0;
    public const byte Denied = 1;
}

/// <summary>S1F18 ONLACK。</summary>
public static class OnlineAck
{
    public const byte Accepted = 0;
    public const byte NotAllowed = 1;
    public const byte AlreadyOnline = 2;
}
