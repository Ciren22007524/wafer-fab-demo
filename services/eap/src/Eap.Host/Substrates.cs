using Eap.Contracts;

namespace Eap.Host;

/// <summary>晶圓走過的一站：到達某個位置，或加工狀態改變。</summary>
public sealed record SubstrateStep(string At, string Kind, string? Location, string? LocationState, string? ProcessingState);

/// <summary>
/// 一片晶圓的 E90 追蹤紀錄：目前狀態、在哪個 chamber 加工、量到的壓力，以及完整路徑。
/// 良率分析拿這份紀錄把缺陷 wafer map 對回「哪台機台、哪個 chamber、哪個配方」。
/// </summary>
public sealed record SubstrateHistory(
    string WaferId, string? LotId, int? Slot, string? Chamber, string? LocationState, string? ProcessingState,
    double? Measurement, string? MeasurementUnit, IReadOnlyList<SubstrateStep> Steps);

/// <summary>
/// EAP 端的晶圓追蹤（SEMI E90 的 host 視角）：從機台事件整理每片晶圓的路徑與狀態。
/// 只保留最近 <see cref="Capacity"/> 片，避免長時間執行時記憶體一直長大。
/// </summary>
public sealed class SubstrateTracker
{
    public const int Capacity = 5000;

    private sealed class Entry(string waferId)
    {
        public string WaferId { get; } = waferId;
        public string? LotId, Chamber, LocationState, ProcessingState, Unit;
        public int? Slot;
        public double? Measurement;
        public List<SubstrateStep> Steps { get; } = [];
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> wafers = [];
    private readonly Queue<string> order = new();

    /// <summary>接在 <see cref="EquipmentLink.EventReceived"/> 上。</summary>
    public void Observe(EapEvent value)
    {
        if (value.WaferId is not { } waferId
            || value.Kind is not (EventKind.WaferArrived or EventKind.WaferDeparted or EventKind.SubstrateProcessing or EventKind.Measurement))
            return;
        lock (gate)
        {
            if (!wafers.TryGetValue(waferId, out var entry))
            {
                wafers[waferId] = entry = new Entry(waferId);
                order.Enqueue(waferId);
                while (order.Count > Capacity)
                    wafers.Remove(order.Dequeue());
            }
            entry.LotId = value.LotId ?? entry.LotId;
            entry.Slot = value.Slot ?? entry.Slot;
            entry.LocationState = value.SubstrateLocationState ?? entry.LocationState;
            entry.ProcessingState = value.SubstrateProcessingState ?? entry.ProcessingState;
            var at = value.EquipmentTime ?? value.ReceivedAt;
            switch (value.Kind)
            {
                case EventKind.Measurement:
                    (entry.Measurement, entry.Unit) = (value.Value, value.Unit);
                    break;
                case EventKind.SubstrateProcessing:
                    if (value.SubstrateProcessingState == EapEvent.Name(SubstrateProcessingState.InProcess))
                        entry.Chamber = value.Location;
                    entry.Steps.Add(new(at, value.Kind, value.Location, value.SubstrateLocationState, value.SubstrateProcessingState));
                    break;
                case EventKind.WaferArrived:
                    // 只記到達：離開事件和下一站的到達是同一個動作。
                    entry.Steps.Add(new(at, value.Kind, value.Location, value.SubstrateLocationState, value.SubstrateProcessingState));
                    break;
            }
        }
    }

    public SubstrateHistory? Get(string waferId)
    {
        lock (gate)
            return wafers.TryGetValue(waferId, out var entry) ? Snapshot(entry) : null;
    }

    public IReadOnlyList<SubstrateHistory> ForLot(string lotId)
    {
        lock (gate)
            return wafers.Values.Where(w => w.LotId == lotId).OrderBy(w => w.Slot).Select(Snapshot).ToArray();
    }

    private static SubstrateHistory Snapshot(Entry e) =>
        new(e.WaferId, e.LotId, e.Slot, e.Chamber, e.LocationState, e.ProcessingState, e.Measurement, e.Unit, e.Steps.ToArray());
}
