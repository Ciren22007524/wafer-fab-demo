using System.Text.Json;
using Eap.Contracts;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Host;

/// <summary>EAP 取回的晶圓圖，同時以 WM-811K 編碼（0 晶圓外、1 良品、2 缺陷）存一份給 defect-inspection。</summary>
public sealed record CollectedWaferMap(
    string WaferId, string? LotId, string EquipmentId, string? Chamber, int Rows, int Columns, string[] Bins,
    int[][] WaferMap, int DefectDies, string ReceivedAt)
{
    public const string Encoding = "WM-811K: 0 off-wafer, 1 good die, 2 defect die";
    public string MapEncoding => Encoding;
}

/// <summary>
/// 晶圓圖收集（SECS Stream 12）：機台回報 WAFER_MAP_READY 後，EAP 送 S12F3 取對位設定（列數、行數、良品與空白 bin 代碼），
/// 再送 S12F15 取 bin 資料，轉成 WM-811K 格式，發布 WAFER_MAP 事件；有設定輸出資料夾時另存成 {waferId}.json。
/// </summary>
public sealed class WaferMapCollector
{
    private readonly EquipmentLink link;
    private readonly IEventSink events;
    private readonly EventSequencer sequence;
    private readonly SecsLog log;
    private readonly string? outputDirectory;
    private readonly SubstrateTracker? substrates;
    private readonly Lock gate = new();
    private readonly Dictionary<string, CollectedWaferMap> latest = [];
    private readonly Queue<string> order = new();

    public WaferMapCollector(EquipmentLink link, IEventSink events, EventSequencer sequence, SecsLog log,
        string? outputDirectory = null, SubstrateTracker? substrates = null)
    {
        (this.link, this.events, this.sequence, this.log, this.outputDirectory, this.substrates) =
            (link, events, sequence, log, outputDirectory, substrates);
        if (outputDirectory is not null)
            Directory.CreateDirectory(outputDirectory);
        link.EventReceived += OnEquipmentEvent;
    }

    /// <summary>背景取圖中的工作（測試用來等待）。</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;

    public CollectedWaferMap? Get(string waferId)
    {
        lock (gate)
            return latest.GetValueOrDefault(waferId);
    }

    private void OnEquipmentEvent(EapEvent value)
    {
        if (value is not { Kind: EventKind.WaferMapReady, WaferId: { } waferId })
            return;
        // 收訊迴圈上不能等回覆，改在背景依序取圖。
        lock (gate)
            Pending = Pending.ContinueWith(_ => CollectAsync(waferId, value.LotId)).Unwrap();
    }

    private async Task CollectAsync(string waferId, string? lotId)
    {
        try
        {
            using var setup = await link.SendAsync(new SecsMessage(12, 3, true)
            {
                Name = "MapSetupDataRequest",
                // MID、IDTYP=0（wafer ID）、MAPFT=1（row 格式）、FNLOC、FFROT、ORLOC、PRAXI、BCEQU、NULBC（空字串表示由機台決定）。
                SecsItem = L(A(waferId), B(0), B(1), U2(0), U2(0), B(0), B(0), A(""), A("")),
            });
            if (setup.SecsItem is not { Format: SecsFormat.List, Count: 15 } s)
                throw new FormatException($"S12F4 has no map for {waferId}");
            var (rows, columns) = ((int)s[9].FirstValue<uint>(), (int)s[10].FirstValue<uint>());
            var (good, empty) = (s[12].GetString(), s[13].GetString());

            using var data = await link.SendAsync(new SecsMessage(12, 15, true) { Name = "MapDataRequestType2", SecsItem = L(A(waferId), B(0)) });
            if (data.SecsItem is not { Format: SecsFormat.List, Count: 4 } d || d[3].Format != SecsFormat.ASCII)
                throw new FormatException($"S12F16 has no map for {waferId}");
            var bins = d[3].GetString();
            if (bins.Length != rows * columns)
                throw new FormatException($"S12F16 has {bins.Length} bins, expected {rows}x{columns}");

            var lines = Enumerable.Range(0, rows).Select(r => bins.Substring(r * columns, columns)).ToArray();
            var map = lines.Select(line => line.Select(bin => empty.Contains(bin) ? 0 : good.Contains(bin) ? 1 : 2).ToArray()).ToArray();
            var defects = map.Sum(row => row.Count(v => v == 2));
            var receivedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var collected = new CollectedWaferMap(waferId, lotId, EquipmentInfo.EquipmentId, substrates?.Get(waferId)?.Chamber,
                rows, columns, lines, map, defects, receivedAt);
            lock (gate)
            {
                if (latest.TryAdd(waferId, collected))
                    order.Enqueue(waferId);
                else
                    latest[waferId] = collected;
                while (order.Count > SubstrateTracker.Capacity)
                    latest.Remove(order.Dequeue());
            }
            if (outputDirectory is not null)
                await File.WriteAllTextAsync(Path.Combine(outputDirectory, $"{Safe(waferId)}.json"),
                    JsonSerializer.Serialize(collected, EapEvent.Json));
            sequence.Publish(events, () => sequence.Next(EquipmentInfo.EquipmentId, EventKind.WaferMap, DateTimeOffset.UtcNow) with
            {
                WaferId = waferId, LotId = lotId, Location = collected.Chamber, WaferMap = lines, DefectDies = defects,
                Secs = new SecsRef(12, 16),
            });
            log.Event("eap.wafer_map", new() { ["waferId"] = waferId, ["rows"] = rows, ["columns"] = columns, ["defectDies"] = defects });
        }
        catch (Exception error) when (error is SecsException or InvalidOperationException or HandshakeException or FormatException
            or IndexOutOfRangeException or IOException)
        {
            log.Event("eap.wafer_map_failed", new() { ["waferId"] = waferId, ["detail"] = error.Message });
        }
    }

    /// <summary>片號當檔名前，把不能用在檔名的字元換掉。</summary>
    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
