using System.Text.Json;
using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Host;

/// <summary>送到 RabbitMQ fab.trace 的一則訊息，格式見 contracts/trace-data.md。</summary>
public sealed record TraceMessage
{
    public const string Data = "TRACE";
    public const string End = "TRACE_END";

    public required string TraceId { get; init; }
    public required string Epoch { get; init; }
    public required long Seq { get; init; }
    public required string Kind { get; init; }
    public required string EquipmentId { get; init; }
    public string? LotId { get; init; }
    public string? WaferId { get; init; }
    public string? Chamber { get; init; }
    public int? Slot { get; init; }
    public string? Ppid { get; init; }
    public required string ReceivedAt { get; init; }
    public double? PeriodS { get; init; }
    public IReadOnlyList<string>? Sensors { get; init; }
    /// <summary>每個取樣點從這片紀錄開始經過的秒數。</summary>
    public double[]? T { get; init; }
    /// <summary>每個取樣點一列，欄位順序同 Sensors。</summary>
    public float[][]? Values { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, EapEvent.Json);
}

/// <summary>
/// 感測訊號收集：上線後以 S1F11 問機台有哪些感測器、S2F23 要求每 0.2 秒取樣，機台用 S6F1 一組一組送回。
/// 和事件分開走 fab.trace：資料量大，不能讓它把事件擠出佇列。晶圓加工完成（E90 PROCESSED）時補一則 TRACE_END，
/// 讓 FDC 知道這片收完了。<see cref="publish"/> 依呼叫順序送出，兩者都在收訊迴圈上，所以 TRACE_END 一定在最後。
/// </summary>
public sealed class TraceCollector(string equipmentId, string epoch, Action<TraceMessage> publish, SecsLog log)
{
    public const string TraceId = "ETCH-SENSORS";
    public const double PeriodS = 0.2;
    /// <summary>25 點 × 0.2 秒 = 每 5 秒製程時間一則 S6F1。</summary>
    public const uint GroupSize = 25;

    private uint[] svids = [];
    private string[] sensors = [];
    private long seq;
    private string? ppid;

    public IReadOnlyList<string> Sensors => sensors;

    /// <summary>連線交握的最後一步。機台沒有感測訊號、或拒絕時只記錄，不影響事件與指令。</summary>
    public async Task ConfigureAsync(Func<SecsMessage, CancellationToken, Task<SecsMessage>> send, CancellationToken cancellation)
    {
        try
        {
            using (var names = await send(new SecsMessage(1, 11, true) { Name = "StatusVariableNamelistRequest", SecsItem = L() }, cancellation))
            {
                var found = (names.SecsItem is { Format: SecsFormat.List } list ? list.Items : [])
                    .Select(v => (Svid: v[0].FirstValue<uint>(), Name: v[1].GetString())).Where(v => v.Svid >= Svid.SensorBase).ToArray();
                (svids, sensors) = ([.. found.Select(v => v.Svid)], [.. found.Select(v => v.Name)]);
            }
            if (svids.Length == 0)
            {
                log.Event("eap.trace_unavailable", new() { ["reason"] = "equipment has no sensor variables" });
                return;
            }
            using var reply = await send(new SecsMessage(2, 23, true)
            {
                Name = "TraceInitializeSend",
                SecsItem = L(A(TraceId), A(TracePeriod.Format(PeriodS)), U4(uint.MaxValue), U4(GroupSize),
                    L(Svid.TraceContext.Concat(svids).Select(svid => U4(svid)))),
            }, cancellation);
            var tiaack = reply.SecsItem is { Format: SecsFormat.Binary, Count: 1 } ack ? ack.FirstValue<byte>() : byte.MaxValue;
            log.Event(tiaack == Ack.Accepted ? "eap.trace_configured" : "eap.trace_rejected",
                new() { ["trid"] = TraceId, ["sensors"] = sensors.Length, ["periodS"] = PeriodS, ["tiaack"] = tiaack });
        }
        catch (SecsException error)
        {
            log.Event("eap.trace_rejected", new() { ["detail"] = error.Message });
        }
    }

    /// <summary>S6F1 → 一則 TRACE。格式不符丟 FormatException，由收訊迴圈回拒絕。</summary>
    public void OnTrace(SecsMessage s6f1, DateTimeOffset receivedAt)
    {
        var width = Svid.TraceContext.Length + svids.Length;
        if (s6f1.SecsItem is not { Format: SecsFormat.List, Count: 4 } body || body[0].Format != SecsFormat.ASCII || body[0].GetString() != TraceId
            || body[3] is not { Format: SecsFormat.List, Count: > 0 } sv || sv.Count % width != 0)
            throw new FormatException("S6F1 does not match the requested trace");
        var items = sv.Items;
        var count = items.Length / width;
        var (times, rows) = (new double[count], new float[count][]);
        for (var n = 0; n < count; n++)
        {
            var row = items.AsSpan(n * width, width);
            if (row[0].GetString() != items[0].GetString() || row[1].GetString() != items[1].GetString())
                throw new FormatException("one S6F1 must contain samples of a single wafer");
            times[n] = Math.Round(row[2].FirstValue<float>(), 2);
            rows[n] = new float[svids.Length];
            for (var i = 0; i < svids.Length; i++)
                rows[n][i] = row[Svid.TraceContext.Length + i].FirstValue<float>();
        }
        publish(New(TraceMessage.Data, receivedAt) with
        {
            LotId = items[0].GetString(), WaferId = items[1].GetString(), PeriodS = PeriodS, Sensors = sensors, T = times, Values = rows,
        });
    }

    public void OnEvent(EapEvent value)
    {
        if (value.Kind == EventKind.ProcessStarted)
            ppid = value.Ppid;
        if (sensors.Length > 0 && value.Kind == EventKind.SubstrateProcessing
            && value.SubstrateProcessingState == EapEvent.Name(SubstrateProcessingState.Processed))
            publish(New(TraceMessage.End, DateTimeOffset.UtcNow) with
            {
                LotId = value.LotId, WaferId = value.WaferId, Chamber = value.Location, Slot = value.Slot, Ppid = ppid,
            });
    }

    private TraceMessage New(string kind, DateTimeOffset at) => new()
    {
        TraceId = Guid.NewGuid().ToString(), Epoch = epoch, Seq = Interlocked.Increment(ref seq), Kind = kind, EquipmentId = equipmentId,
        ReceivedAt = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };
}
