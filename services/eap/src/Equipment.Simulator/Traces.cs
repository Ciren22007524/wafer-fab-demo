using System.Globalization;
using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Equipment.Simulator;

/// <summary>Host 以 S2F23 要求的一個 trace：每隔 PeriodS 取樣一次，累積 GroupSize 點送一則 S6F1。</summary>
public sealed class TraceRequest(string id, double periodS, uint totalSamples, uint groupSize, uint[] svids)
{
    private readonly List<Item> values = [];
    private int pending;
    private uint taken;

    public string Id => id;
    public double PeriodS => periodS;
    public IReadOnlyList<uint> Svids => svids;
    public bool Finished => taken >= totalSamples;

    /// <summary>取樣一次；湊滿一組（或到達總點數）時回傳要送出的 S6F1。</summary>
    public SecsMessage? Sample(Func<uint, Item> read, string clock)
    {
        if (Finished)
            return null;
        values.AddRange(svids.Select(read));
        pending++;
        taken++;
        return pending >= groupSize || Finished ? Flush(clock) : null;
    }

    /// <summary>S6F1 &lt;L TRID SMPLN STIME &lt;L SV...&gt;&gt;；SMPLN 是這組最後一點的序號。沒有累積的點時為 null。</summary>
    public SecsMessage? Flush(string clock)
    {
        if (pending == 0)
            return null;
        var message = new SecsMessage(6, 1, true)
        {
            Name = "TraceDataSend", SecsItem = L(A(id), U4(taken), A(clock), L(values.ToArray())),
        };
        values.Clear();
        pending = 0;
        return message;
    }
}

public sealed partial class EquipmentProcess
{
    private BoschReplay? replay;
    private int samplesPerTick = 1;

    /// <summary>有設定時，機台重播 BOSCH 資料：只用一個 chamber，每片的感測訊號與蝕刻深度來自資料集。</summary>
    public BoschReplay? Replay => replay;

    /// <param name="speed">重播倍率：60 表示 1 秒播 60 秒的資料。</param>
    /// <param name="gapTicks">一片放回 FOUP 後，等幾個 tick 才拿下一片。資料裡實際間隔 1 分鐘，FDC 與 R2R 在這段時間反應。</param>
    public void UseReplay(BoschReplay data, double speed, TimeSpan tick, int gapTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(speed);
        lock (gate)
        {
            replay = data;
            samplesPerTick = Math.Max(1, (int)Math.Round(speed * tick.TotalSeconds / data.PeriodS));
            replayGapTicks = gapTicks;
            State.TraceVariables = Svid.TraceContext.Concat(data.Sensors.Select((_, i) => Svid.SensorBase + (uint)i)).ToHashSet();
            State.SensorNames = data.Sensors;
            State.TracePeriodS = data.PeriodS;
        }
    }

    private int replayGapTicks;

    /// <summary>這個 tick 播放的取樣點（晶圓在 chamber 裡時）。last 時把剩下的點都送出。</summary>
    private void PlaySamples(Wafer wafer, bool last, List<SecsMessage?> messages)
    {
        if (replay is null || replay.Find(Run!.LotId, wafer.Slot) is not { } data)
            return;
        var clock = State.Clock().ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture);
        var end = last ? data.Samples : Math.Min(data.Samples, wafer.Sample + samplesPerTick);
        for (; wafer.Sample < end; wafer.Sample++)
        {
            float[]? row = null;
            foreach (var trace in State.Traces.Values)
            {
                if (wafer.Sample % (int)Math.Round(trace.PeriodS / replay.PeriodS) != 0)
                    continue;
                row ??= replay.Read(data, wafer.Sample, wafer.TraceFault);
                messages.Add(trace.Sample(svid => svid switch
                {
                    Svid.LotId => A(Run!.LotId),
                    Svid.TraceWaferId => A(wafer.Id),
                    Svid.ProcessTime => F4((float)(wafer.Sample * replay.PeriodS)),
                    _ => F4(row[svid - Svid.SensorBase]),
                }, clock));
            }
        }
        if (last)
            foreach (var trace in State.Traces.Values)
                messages.Add(trace.Flush(clock));  // 一則 S6F1 只含一片晶圓的資料
    }

    /// <summary>晶圓放進 chamber：鎖定這片的蝕刻時間與故障，加工途中的改變從下一片開始生效。</summary>
    private void BeginReplayWafer(Wafer wafer)
    {
        if (replay?.Find(Run!.LotId, wafer.Slot) is not { } data)
            return;
        wafer.EtchTimeS = EtchTimeFor(wafer.Chamber!) ?? BoschReplay.NominalEtchTimeS;
        wafer.TraceFault = fault;
        wafer.TicksLeft = (data.Samples + samplesPerTick - 1) / samplesPerTick;
    }

    /// <summary>
    /// S2F41 ADJUST_ETCH_TIME（LOTID、{chamber}.EtchTimeS）：R2R 在批次加工中調整之後幾片的蝕刻時間。
    /// 範圍和 S16F11 相同（配方標稱值 ±10%）。沒有還沒加工的晶圓時回 HCACK 2。
    /// </summary>
    private HandlerResult AdjustEtchTime(Dictionary<string, Item> parameters)
    {
        if (!parameters.TryGetValue("LOTID", out var lot) || lot.Format != SecsFormat.ASCII)
            return Reply(HcAck.InvalidParameter, [("LOTID", CpAck.IllegalValue)], "LOTID is required");
        if (Run is null || Run.LotId != lot.GetString() || Run.Wafers.All(w => w.Stage != WaferStage.InCarrier))
            return Reply(HcAck.CannotPerformNow, [], "no wafer of this lot is waiting");
        var tuned = new Dictionary<string, double>();
        var recipe = L(U1(2), A(State.CurrentPpid), L(parameters.Where(p => p.Key != "LOTID").Select(p => L(A(p.Key), p.Value))));
        if (ParseRecipeParameters(recipe, State.Recipes[State.CurrentPpid], tuned) is { } error || tuned.Count == 0)
            return Reply(HcAck.InvalidParameter, [("EtchTimeS", CpAck.IllegalValue)], "invalid etch time");
        runParameters = runParameters.Where(p => !tuned.ContainsKey(p.Key)).Concat(tuned).ToDictionary();
        return Reply(HcAck.Ok, [], $"ADJUST_ETCH_TIME {string.Join(", ", tuned.Select(p => $"{p.Key}={p.Value}"))}");
    }
}
