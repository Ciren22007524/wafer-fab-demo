using System.Text.Json;
using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Host;

/// <summary>
/// EAP 端定義的事件報告（GEM 動態事件報告）。機台只認得 VID 與 CEID，報告內容由 EAP 連線後以
/// S2F33／S2F35 下載，因此新增欄位只需改這裡，不必改機台程式。
/// </summary>
public static class EventReports
{
    public const uint DataId = 1;

    /// <summary>RPTID → VID。每份報告第一個變數都是 Clock，作為 equipmentTime。</summary>
    public static readonly IReadOnlyDictionary<uint, uint[]> Reports = new Dictionary<uint, uint[]>
    {
        [10] = [Svid.Clock, Svid.LotId, Dvid.WaferId, Dvid.Slot, Dvid.Location, Dvid.SubstrateLocationState, Dvid.SubstrateProcessingState],
        [20] = [Svid.Clock, Svid.LotId, Svid.CurrentPpid],
        [21] = [Svid.Clock, Svid.LotId, Svid.CurrentPpid, Dvid.ParticleCountsByChamber],
        [30] = [Svid.Clock, Svid.LotId, Dvid.WaferId, Dvid.Slot, Dvid.Location, Dvid.MeasurementValue, Dvid.MeasurementUnit],
        // integrated metrology：蝕刻深度與實際用的蝕刻時間（R2R 用），配方取自 CurrentPpid。
        [31] = [Svid.Clock, Svid.LotId, Svid.CurrentPpid, Dvid.WaferId, Dvid.Slot, Dvid.Location, Dvid.MeasurementValue, Dvid.MeasurementUnit, Dvid.EtchTime],
        [40] = [Svid.Clock, Svid.ProcessState],
        // E87：carrier 與 load port 狀態；slot map 只在 SLOT_MAP_READ 帶。
        [50] = [Svid.Clock, Dvid.CarrierId, Dvid.PortId, Dvid.CarrierIdStatus, Dvid.SlotMapStatus, Dvid.CarrierAccessStatus, Dvid.PortTransferState],
        // E90：加工狀態改變。
        [60] = [Svid.Clock, Svid.LotId, Dvid.WaferId, Dvid.Slot, Dvid.Location, Dvid.SubstrateLocationState, Dvid.SubstrateProcessingState],
        // E40／E94：process job 與 control job 狀態。
        [70] = [Svid.Clock, Dvid.PrJobId, Dvid.PrJobState, Dvid.CtrlJobId, Dvid.CarrierId],
        [71] = [Svid.Clock, Dvid.CtrlJobId, Dvid.CtrlJobState],
        // Stream 12：晶圓圖可以取了。
        [80] = [Svid.Clock, Svid.LotId, Dvid.WaferId, Dvid.Slot],
        [90] = [Svid.Clock, Dvid.MaintenanceRecord],
        [51] = [Svid.Clock, Dvid.CarrierId, Dvid.PortId, Dvid.CarrierIdStatus, Dvid.SlotMapStatus, Dvid.CarrierAccessStatus, Dvid.PortTransferState, Dvid.SlotMap],
    };

    /// <summary>CEID → RPTID。</summary>
    public static readonly IReadOnlyDictionary<uint, uint[]> Links = new Dictionary<uint, uint[]>
    {
        [Ceid.WaferArrived] = [10],
        [Ceid.WaferDeparted] = [10],
        [Ceid.ProcessStarted] = [20],
        [Ceid.ProcessCompleted] = [21],
        [Ceid.MeasurementCollected] = [30],
        [Ceid.MetrologyCollected] = [31],
        [Ceid.ProcessStateChanged] = [40],
        [Ceid.CarrierIdRead] = [50],
        [Ceid.SlotMapRead] = [51],
        [Ceid.CarrierStateChanged] = [50],
        [Ceid.PortStateChanged] = [50],
        [Ceid.SubstrateProcessingChanged] = [60],
        [Ceid.ProcessJobStateChanged] = [70],
        [Ceid.ControlJobStateChanged] = [71],
        [Ceid.WaferMapReady] = [80],
        [Ceid.MaintenanceRecorded] = [90],
    };

    public static SecsMessage DisableAllEvents() => new(2, 37, true) { Name = "EnableDisableEventReport", SecsItem = L(Boolean(false), L()) };
    public static SecsMessage EnableAllEvents() => new(2, 37, true) { Name = "EnableDisableEventReport", SecsItem = L(Boolean(true), L()) };
    public static SecsMessage DeleteAllReports() => new(2, 33, true) { Name = "DefineReport", SecsItem = L(U4(DataId), L()) };

    public static SecsMessage DefineReports() => new(2, 33, true)
    {
        Name = "DefineReport",
        SecsItem = L(U4(DataId), L(Reports.Select(r => L(U4(r.Key), L(r.Value.Select(vid => U4(vid))))))),
    };

    public static SecsMessage LinkEvents() => new(2, 35, true)
    {
        Name = "LinkEventReport",
        SecsItem = L(U4(DataId), L(Links.Select(l => L(U4(l.Key), L(l.Value.Select(rptid => U4(rptid))))))),
    };

    /// <summary>S5F3：ALED=0x80 啟用、ALID 零長度代表全部警報。</summary>
    public static SecsMessage EnableAllAlarms() => new(5, 3, true) { Name = "EnableDisableAlarmSend", SecsItem = L(B(0x80), U4()) };
}

/// <summary>把 S6F11／S5F1 轉成 <see cref="EapEvent"/>；格式不符時拋出 <see cref="FormatException"/>。</summary>
public sealed class EventTranslator(string equipmentId, EventSequencer sequencer)
{
    public EapEvent FromEventReport(SecsMessage s6f11, DateTimeOffset receivedAt)
    {
        if (s6f11.SecsItem is not { Format: SecsFormat.List, Count: 3 } body || body[2].Format != SecsFormat.List)
            throw new FormatException("S6F11 must be <L DATAID CEID <L reports>>");
        var ceid = body[1].FirstValue<uint>();
        var values = new Dictionary<uint, Item>();
        foreach (var report in body[2].Items)
        {
            var rptid = report[0].FirstValue<uint>();
            if (!EventReports.Reports.TryGetValue(rptid, out var vids) || report[1].Count != vids.Length)
                throw new FormatException($"S6F11 report {rptid} does not match the downloaded definition");
            for (var i = 0; i < vids.Length; i++)
                values[vids[i]] = report[1][i];
        }
        string? Text(uint vid) => values.TryGetValue(vid, out var item) && item.Format == SecsFormat.ASCII ? item.GetString() : null;
        byte? Byte(uint vid) => values.TryGetValue(vid, out var item) && item is { Format: SecsFormat.U1, Count: 1 } ? item.FirstValue<byte>() : null;
        string? Enum<T>(uint vid) where T : struct, System.Enum => Byte(vid) is { } b ? EapEvent.Name((T)(object)b) : null;
        var common = sequencer.Next(equipmentId, ceid switch
        {
            Ceid.WaferArrived => EventKind.WaferArrived,
            Ceid.WaferDeparted => EventKind.WaferDeparted,
            Ceid.ProcessStarted => EventKind.ProcessStarted,
            Ceid.ProcessCompleted => EventKind.ProcessCompleted,
            Ceid.MeasurementCollected => EventKind.Measurement,
            Ceid.MetrologyCollected => EventKind.Metrology,
            Ceid.ProcessStateChanged => EventKind.ProcessState,
            Ceid.CarrierIdRead => EventKind.CarrierIdRead,
            Ceid.SlotMapRead => EventKind.SlotMapRead,
            Ceid.CarrierStateChanged => EventKind.CarrierState,
            Ceid.PortStateChanged => EventKind.PortState,
            Ceid.SubstrateProcessingChanged => EventKind.SubstrateProcessing,
            Ceid.ProcessJobStateChanged => EventKind.ProcessJobState,
            Ceid.ControlJobStateChanged => EventKind.ControlJobState,
            Ceid.WaferMapReady => EventKind.WaferMapReady,
            Ceid.MaintenanceRecorded => EventKind.MaintenanceRecorded,
            _ => throw new FormatException($"Unknown CEID {ceid}"),
        }, receivedAt);
        return common with
        {
            EquipmentTime = ParseClock(Text(Svid.Clock)),
            LotId = Text(Svid.LotId),
            WaferId = Text(Dvid.WaferId),
            Location = Text(Dvid.Location),
            Slot = Byte(Dvid.Slot),
            Value = values.TryGetValue(Dvid.MeasurementValue, out var value) && value.Format == SecsFormat.F4
                ? Math.Round(value.FirstValue<float>(), 3) : null,
            Unit = Text(Dvid.MeasurementUnit),
            EtchTimeS = values.TryGetValue(Dvid.EtchTime, out var etchTime) && etchTime.Format == SecsFormat.F4
                ? Math.Round(etchTime.FirstValue<float>(), 3) : null,
            Ppid = Text(Svid.CurrentPpid),
            ProcessState = values.TryGetValue(Svid.ProcessState, out var state) && state.Format == SecsFormat.U1
                ? ((ProcessState)state.FirstValue<byte>()).ToString().ToUpperInvariant() : null,
            CarrierId = Text(Dvid.CarrierId) is { Length: > 0 } carrierId ? carrierId : null,
            PortId = Byte(Dvid.PortId),
            SlotMap = values.TryGetValue(Dvid.SlotMap, out var map) && map.Format == SecsFormat.List
                ? map.Items.Select(s => EapEvent.Name((SlotState)s.FirstValue<byte>())).ToArray() : null,
            CarrierIdStatus = Enum<VerificationStatus>(Dvid.CarrierIdStatus),
            SlotMapStatus = Enum<VerificationStatus>(Dvid.SlotMapStatus),
            CarrierAccessStatus = Enum<CarrierAccessStatus>(Dvid.CarrierAccessStatus),
            PortTransferState = Enum<PortTransferState>(Dvid.PortTransferState),
            SubstrateLocationState = Enum<SubstrateLocationState>(Dvid.SubstrateLocationState),
            SubstrateProcessingState = Enum<SubstrateProcessingState>(Dvid.SubstrateProcessingState),
            PrJobId = Text(Dvid.PrJobId),
            PrJobState = Enum<ProcessJobState>(Dvid.PrJobState),
            CtrlJobId = Text(Dvid.CtrlJobId) is { Length: > 0 } ctrlJobId ? ctrlJobId : null,
            CtrlJobState = Enum<ControlJobState>(Dvid.CtrlJobState),
            ParticleCountsByChamber = values.TryGetValue(Dvid.ParticleCountsByChamber, out var particles)
                ? ReadParticleCounts(particles) : null,
            Maintenance = ceid == Ceid.MaintenanceRecorded
                ? DecodeMaintenance(values.GetValueOrDefault(Dvid.MaintenanceRecord)) : null,
            Secs = new SecsRef(6, 11, ceid),
        };
    }

    private static IReadOnlyDictionary<string, uint>? ReadParticleCounts(Item item)
    {
        if (item.Format != SecsFormat.List || item.Count == 0)
            return null;
        var counts = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var entry in item.Items)
        {
            if (entry is not { Format: SecsFormat.List, Count: 2 } || entry[0].Format != SecsFormat.ASCII
                || entry[1] is not { Format: SecsFormat.U4, Count: 1 }
                || !counts.TryAdd(entry[0].GetString(), entry[1].FirstValue<uint>()))
                return null;
        }
        return counts;
    }

    private static MaintenanceReport DecodeMaintenance(Item? item)
    {
        if (item is not { Format: SecsFormat.Binary })
            throw new FormatException("maintenance report must contain a binary UTF-8 JSON record");
        try
        {
            return JsonSerializer.Deserialize<MaintenanceReport>(item.GetMemory<byte>().Span, EapEvent.Json)?.Normalize()
                ?? throw new FormatException("invalid maintenance record");
        }
        catch (JsonException error)
        {
            throw new FormatException("invalid maintenance record JSON", error);
        }
    }

    public EapEvent FromAlarm(SecsMessage s5f1, DateTimeOffset receivedAt)
    {
        if (s5f1.SecsItem is not { Format: SecsFormat.List, Count: 3 } body)
            throw new FormatException("S5F1 must be <L ALCD ALID ALTX>");
        var set = (body[0].FirstValue<byte>() & 0x80) != 0;
        return sequencer.Next(equipmentId, set ? EventKind.AlarmSet : EventKind.AlarmClear, receivedAt) with
        {
            Alid = body[1].FirstValue<uint>(),
            AlarmText = body[2].GetString(),
            Secs = new SecsRef(5, 1),
        };
    }

    /// <summary>GEM Clock 16 字元 YYYYMMDDhhmmsscc（UTC）轉 ISO-8601。</summary>
    public static string? ParseClock(string? clock) =>
        clock is { Length: 16 } && DateTime.TryParseExact(clock[..14], "yyyyMMddHHmmss", null,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var time)
            ? new DateTimeOffset(time.AddMilliseconds(int.Parse(clock[14..]) * 10), TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ss.ffZ")
            : null;
}

/// <summary>
/// 事件序號：每次 EAP 啟動產生新的 epoch，seq 從 1 開始遞增。monitor 以 (epoch, seq) 判斷重複與倒退，
/// epoch 改變即代表 EAP 重新啟動。選擇 epoch 而非持久化 seq：不需磁碟狀態，也能明確辨識重啟。
/// </summary>
public sealed class EventSequencer(string? epoch = null)
{
    private long seq;
    private readonly Lock publishing = new();
    public string Epoch { get; } = epoch ?? $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}"[..27];

    /// <summary>
    /// 取號與發布放在同一個鎖裡：心跳、事件收訊、指令在不同執行緒，若分開做，後取號的可能先發布，
    /// 訂閱端就會看到 seq 倒退。create 內呼叫 <see cref="Next"/>。
    /// </summary>
    public EapEvent Publish(IEventSink sink, Func<EapEvent> create)
    {
        lock (publishing)
        {
            var value = create();
            sink.Publish(value);
            return value;
        }
    }

    public EapEvent Next(string equipmentId, string kind, DateTimeOffset receivedAt) => new()
    {
        EventId = Guid.NewGuid().ToString(),
        Epoch = Epoch,
        Seq = Interlocked.Increment(ref seq),
        EquipmentId = equipmentId,
        Kind = kind,
        ReceivedAt = receivedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };
}
