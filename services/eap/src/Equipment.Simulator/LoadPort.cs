using Eap.Contracts;

namespace Equipment.Simulator;

/// <summary>放在 load port 上的 FOUP。</summary>
public sealed class Carrier
{
    public required string Id { get; init; }
    /// <summary>25 格的實際狀態（機台掃描前 host 不知道）。</summary>
    public required SlotState[] Slots { get; init; }
    public VerificationStatus IdStatus { get; set; } = VerificationStatus.NotRead;
    public VerificationStatus SlotMapStatus { get; set; } = VerificationStatus.NotRead;
    public CarrierAccessStatus AccessStatus { get; set; } = CarrierAccessStatus.NotAccessed;
    /// <summary>E87 ContentMap：host 確認 slot map 時一併告知每個 slot 的批號與片號；索引 0 為 slot 1。</summary>
    public (string LotId, string SubstrateId)[]? ContentMap { get; set; }

    /// <summary>有晶圓的 slot 編號（1–25），由小到大。</summary>
    public int[] OccupiedSlots => Slots.Select((state, index) => (state, slot: index + 1))
        .Where(s => s.state == SlotState.CorrectlyOccupied).Select(s => s.slot).ToArray();

    /// <summary>可以開始加工：ID 與 slot map 都已由 host 驗證通過，且還沒開始存取。</summary>
    public bool ReadyToProcess => IdStatus == VerificationStatus.VerificationOk
        && SlotMapStatus == VerificationStatus.VerificationOk && AccessStatus == CarrierAccessStatus.NotAccessed;
}

/// <summary>
/// SEMI E87 load port（簡化版，單一 port）。
/// 放入 carrier → 讀 ID（等待 host）→ host ProceedWithCarrier → 掃描 slot map（等待 host）→ host ProceedWithCarrier
/// → 可開始加工 → 加工完 READY_TO_UNLOAD → 取走 carrier 回到 READY_TO_LOAD。
/// host 任何時候回 CancelCarrier，carrier 就停止並等待取走。
/// 讀 ID、掃描 slot map 各在下一個 tick 完成，用來模擬實際讀取需要時間。
/// </summary>
public sealed class LoadPort
{
    public const byte PortId = 1;
    public const int Slots = 25;

    public PortTransferState TransferState { get; private set; } = PortTransferState.ReadyToLoad;
    public Carrier? Carrier { get; private set; }

    /// <summary>這個 tick 之後要回報的變化。</summary>
    public enum Change { PortState, IdRead, SlotMapRead, CarrierState }

    /// <summary>展示用：模擬 AMHS 把 FOUP 放到 load port。occupied 為有晶圓的 slot。</summary>
    public List<Change> Place(string carrierId, IEnumerable<int> occupied)
    {
        if (TransferState != PortTransferState.ReadyToLoad)
            throw new InvalidOperationException($"Load port is {TransferState}");
        var slots = Enumerable.Repeat(SlotState.Empty, Slots).ToArray();
        foreach (var slot in occupied)
        {
            if (slot is < 1 or > Slots)
                throw new ArgumentOutOfRangeException(nameof(occupied), $"slot {slot} is outside 1..{Slots}");
            slots[slot - 1] = SlotState.CorrectlyOccupied;
        }
        Carrier = new Carrier { Id = carrierId, Slots = slots };
        TransferState = PortTransferState.TransferBlocked;
        return [Change.PortState];
    }

    /// <summary>展示用：取走 carrier。只有 READY_TO_UNLOAD 時可以。</summary>
    public List<Change> Remove()
    {
        if (TransferState != PortTransferState.ReadyToUnload)
            throw new InvalidOperationException($"Load port is {TransferState}");
        Carrier = null;
        TransferState = PortTransferState.ReadyToLoad;
        return [Change.PortState];
    }

    /// <summary>每個 tick：讀 ID 或掃描 slot map（各需要一個 tick）。</summary>
    public List<Change> Tick()
    {
        if (Carrier is not { } carrier)
            return [];
        if (carrier.IdStatus == VerificationStatus.NotRead)
        {
            carrier.IdStatus = VerificationStatus.WaitingForHost;
            return [Change.IdRead];
        }
        if (carrier.IdStatus == VerificationStatus.VerificationOk && carrier.SlotMapStatus == VerificationStatus.NotRead)
        {
            carrier.SlotMapStatus = VerificationStatus.WaitingForHost;
            return [Change.SlotMapRead];
        }
        return [];
    }

    /// <summary>S3F17 的處理；回傳 CAACK、原因與要回報的變化。contentMap 只在確認 slot map 時採用。</summary>
    public (byte CaAck, string Reason, List<Change> Changes) Action(string action, string carrierId, byte port,
        (string LotId, string SubstrateId)[]? contentMap = null)
    {
        if (port != PortId)
            return (CaAck.InvalidData, $"unknown port {port}", []);
        if (Carrier is not { } carrier || carrier.Id != carrierId)
            return (CaAck.InvalidData, $"carrier {carrierId} is not on port {port}", []);
        switch (action)
        {
            case CarrierAction.ProceedWithCarrier when carrier.IdStatus == VerificationStatus.WaitingForHost:
                carrier.IdStatus = VerificationStatus.VerificationOk;
                return (CaAck.Ok, "carrier ID verified", [Change.CarrierState]);
            case CarrierAction.ProceedWithCarrier when carrier.SlotMapStatus == VerificationStatus.WaitingForHost:
                if (contentMap is not null && contentMap.Length != Slots)
                    return (CaAck.InvalidData, $"ContentMap needs {Slots} entries", []);
                carrier.SlotMapStatus = VerificationStatus.VerificationOk;
                carrier.ContentMap = contentMap;
                return (CaAck.Ok, "slot map verified", [Change.CarrierState]);
            case CarrierAction.ProceedWithCarrier:
                return (CaAck.CannotPerformNow, "carrier is not waiting for the host", []);
            case CarrierAction.CancelCarrier when carrier.AccessStatus == CarrierAccessStatus.InAccess:
                return (CaAck.CannotPerformNow, "carrier is being processed", []);
            case CarrierAction.CancelCarrier:
                if (carrier.IdStatus == VerificationStatus.WaitingForHost)
                    carrier.IdStatus = VerificationStatus.VerificationFailed;
                else if (carrier.SlotMapStatus == VerificationStatus.WaitingForHost)
                    carrier.SlotMapStatus = VerificationStatus.VerificationFailed;
                carrier.AccessStatus = CarrierAccessStatus.CarrierStopped;
                TransferState = PortTransferState.ReadyToUnload;
                return (CaAck.Ok, "carrier cancelled", [Change.CarrierState, Change.PortState]);
            default:
                return (CaAck.InvalidCommand, $"unknown CARRIERACTION {action}", []);
        }
    }

    /// <summary>開始加工時呼叫。</summary>
    public List<Change> BeginAccess()
    {
        Carrier!.AccessStatus = CarrierAccessStatus.InAccess;
        return [Change.CarrierState];
    }

    /// <summary>全部晶圓放回 FOUP 後呼叫。</summary>
    public List<Change> CompleteAccess()
    {
        Carrier!.AccessStatus = CarrierAccessStatus.CarrierComplete;
        TransferState = PortTransferState.ReadyToUnload;
        return [Change.CarrierState, Change.PortState];
    }
}
