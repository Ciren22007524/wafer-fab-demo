using Eap.Contracts;

namespace Equipment.Simulator;

/// <summary>晶圓在蝕刻機裡的階段。</summary>
public enum WaferStage
{
    /// <summary>還在 FOUP 裡，尚未加工。</summary>
    InCarrier,
    /// <summary>機械手臂拿著，正要送進 chamber。</summary>
    ToChamber,
    /// <summary>在 chamber 裡加工中，或加工完等手臂來拿。</summary>
    InChamber,
    /// <summary>機械手臂拿著，正要放回 FOUP。</summary>
    ToCarrier,
    /// <summary>已放回原本的 slot，這片完成。</summary>
    Returned,
}

/// <summary>晶圓離開或到達某個位置（load port、手臂、chamber）。</summary>
public sealed record Transition(string WaferId, int Slot, string Location, bool Arrived);

/// <summary>某片晶圓在某個 chamber 加工完成。</summary>
public sealed record ProcessDone(string WaferId, int Slot, string Chamber);

public sealed class Wafer
{
    public required string Id { get; init; }
    /// <summary>在 FOUP 裡的 slot（1–25），加工完放回同一格。</summary>
    public required int Slot { get; init; }
    public WaferStage Stage { get; set; } = WaferStage.InCarrier;
    /// <summary>指派的 chamber；手臂拿起時就預約，避免兩片搶同一個 chamber。</summary>
    public string? Chamber { get; set; }
    /// <summary>在 chamber 裡還要加工幾個 tick；0 表示加工完成、等手臂來拿。</summary>
    public int TicksLeft { get; set; }
    public double Since { get; set; }

    /// <summary>E90 加工狀態：放進 chamber 時 IN_PROCESS，加工時間到 PROCESSED。</summary>
    public SubstrateProcessingState ProcessingState { get; set; } = SubstrateProcessingState.NeedsProcessing;

    /// <summary>重播感測訊號時：已播到第幾個取樣點、這片用的蝕刻時間與故障（進 chamber 時決定）。</summary>
    public int Sample { get; set; }
    public double? EtchTimeS { get; set; }
    public string? TraceFault { get; set; }

    /// <summary>展示用：這片會在晶圓圖上留下的缺陷形狀（Edge-Ring、Scratch），null 為正常。</summary>
    public string? Pattern { get; set; }

    /// <summary>E90 位置狀態：還沒離開 FOUP 為 AT_SOURCE，放回 FOUP 為 AT_DESTINATION，其餘在機台內 AT_WORK。</summary>
    public SubstrateLocationState LocationState => Stage switch
    {
        WaferStage.InCarrier => SubstrateLocationState.AtSource,
        WaferStage.Returned => SubstrateLocationState.AtDestination,
        _ => SubstrateLocationState.AtWork,
    };
}

/// <summary>
/// 單一 load port、一支機械手臂（TM）、兩個 process chamber（PM1、PM2）的蝕刻機。
/// 每片晶圓：FOUP → 手臂 → chamber 加工 → 手臂 → 放回原 slot。
/// 手臂每個 tick 只做一個動作，優先順序：放回 FOUP → 放進 chamber → 從 chamber 取出 → 從 FOUP 取新片。
/// 先清出已加工的晶圓，chamber 才不會被占住而卡死。
/// </summary>
public sealed class EtchRun
{
    public const string LoadPort = "LP1";
    public const string Robot = "TM";
    public static readonly string[] Chambers = ["PM1", "PM2"];
    /// <summary>每片在 chamber 加工幾個 tick。</summary>
    public const int ProcessTicks = 3;
    public const int FoupSlots = 25;

    public required string LotId { get; init; }
    public required IReadOnlyList<Wafer> Wafers { get; init; }
    public int Tick { get; private set; }
    /// <summary>可用的 chamber；重播 BOSCH 資料時只有一個。</summary>
    public IReadOnlyList<string> ActiveChambers { get; init; } = Chambers;
    /// <summary>一片放回 FOUP 後，等幾個 tick 才拿下一片。</summary>
    public int GapTicks { get; init; }
    /// <summary>true 時不再從 FOUP 拿新片，已在機台內的晶圓照常做完、放回（host PAUSE）。</summary>
    public bool HoldNewWafers { get; set; }
    private int gapLeft;
    /// <summary>目前只有 "jam"（手臂拿著晶圓停住不動）；null 表示正常。</summary>
    public string? Fault { get; set; }

    /// <param name="waferIds">依 slot 順序排列的片號（1–25 片）；未指定時為 {lotId}-01..03。</param>
    /// <param name="slots">每片所在的 slot（由 load port 掃描的 slot map 決定）；未指定時為 1..N。</param>
    public static EtchRun Create(string lotId, double now, IReadOnlyList<string>? waferIds = null, IReadOnlyList<int>? slots = null,
        IReadOnlyList<string>? chambers = null, int gapTicks = 0)
    {
        waferIds ??= Enumerable.Range(1, 3).Select(n => $"{lotId}-{n:00}").ToArray();
        if (waferIds.Count is 0 or > FoupSlots)
            throw new ArgumentException($"A FOUP holds 1 to {FoupSlots} wafers", nameof(waferIds));
        slots ??= Enumerable.Range(1, waferIds.Count).ToArray();
        if (slots.Count != waferIds.Count)
            throw new ArgumentException("Each wafer needs exactly one slot", nameof(slots));
        return new()
        {
            LotId = lotId,
            ActiveChambers = chambers ?? Chambers,
            GapTicks = gapTicks,
            Wafers = waferIds.Select((id, index) => new Wafer { Id = id, Slot = slots[index], Since = now }).ToArray(),
        };
    }

    public bool AllCompleted => Wafers.All(w => w.Stage == WaferStage.Returned);

    /// <summary>手臂上的晶圓；沒有時為 null。</summary>
    public Wafer? OnRobot => Wafers.FirstOrDefault(w => w.Stage is WaferStage.ToChamber or WaferStage.ToCarrier);

    /// <summary>手臂因故障拿著晶圓停住。</summary>
    public bool Jammed => Fault == "jam" && OnRobot is not null;

    /// <summary>前進一個 tick，回傳這個 tick 的位置變化與加工完成的晶圓。</summary>
    public (List<Transition> Moves, List<ProcessDone> Done) Advance(double now)
    {
        Tick++;
        var moves = new List<Transition>();
        var done = new List<ProcessDone>();

        // 1. chamber 加工計時。
        foreach (var processing in Wafers.Where(w => w is { Stage: WaferStage.InChamber, TicksLeft: > 0 }))
        {
            processing.TicksLeft--;
            if (processing.TicksLeft == 0)
            {
                processing.ProcessingState = SubstrateProcessingState.Processed;
                done.Add(new(processing.Id, processing.Slot, processing.Chamber!));
            }
        }

        if (gapLeft > 0)
            gapLeft--;
        // 2. 手臂動作（卡住時不動）。
        if (!Jammed && NextRobotMove() is var (wafer, from, to, stage))
        {
            moves.Add(new(wafer.Id, wafer.Slot, from, Arrived: false));
            moves.Add(new(wafer.Id, wafer.Slot, to, Arrived: true));
            wafer.Stage = stage;
            wafer.Since = now;
            if (stage == WaferStage.Returned)
                gapLeft = GapTicks;
            if (stage == WaferStage.InChamber)
            {
                wafer.TicksLeft = ProcessTicks;
                wafer.ProcessingState = SubstrateProcessingState.InProcess;
            }
        }
        return (moves, done);
    }

    private (Wafer Wafer, string From, string To, WaferStage Stage)? NextRobotMove()
    {
        if (OnRobot is { } held)
            return held.Stage == WaferStage.ToCarrier
                ? (held, Robot, LoadPort, WaferStage.Returned)
                : (held, Robot, held.Chamber!, WaferStage.InChamber);

        if (Wafers.FirstOrDefault(w => w is { Stage: WaferStage.InChamber, TicksLeft: 0 }) is { } finished)
            return (finished, finished.Chamber!, Robot, WaferStage.ToCarrier);

        if (HoldNewWafers || gapLeft > 0)
            return null;
        var free = ActiveChambers.FirstOrDefault(c => !Wafers.Any(w => w.Chamber == c && w.Stage is WaferStage.ToChamber or WaferStage.InChamber));
        if (free is not null && Wafers.FirstOrDefault(w => w.Stage == WaferStage.InCarrier) is { } next)
        {
            next.Chamber = free;
            return (next, LoadPort, Robot, WaferStage.ToChamber);
        }
        return null;
    }
}
