using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Equipment.Simulator;

/// <summary>一片的重播資料：依時間排列的感測值，與實際量到的平均蝕刻深度（沒量測的為 null）。</summary>
public sealed class ReplayWafer(int samples, int sensors, ReadOnlyMemory<float> values, double? depthUm)
{
    public int Samples => samples;
    public double? DepthUm => depthUm;
    public ReadOnlySpan<float> Row(int sample) => values.Span.Slice(sample * sensors, sensors);
}

/// <summary>
/// BOSCH 電漿蝕刻資料（Zenodo 17122442，CC BY 4.0）的重播檔，由 services/fdc/bosch_data.py 產生。
/// 批號 BOSCH-L03（後面可以加 -xxx，用來重跑）對應資料的第 3 批，FOUP 的 slot n 對應第 n 片。
/// </summary>
public sealed partial class BoschReplay
{
    public const string Ppid = "BOSCH-DSIE";
    public const string Chamber = "PM1";
    public const string DepthUnit = "um";
    /// <summary>主蝕刻的標稱時間：100 個循環 ×（SF6 4.5 秒 + C4F8 1.5 秒），出自資料集說明。</summary>
    public const double NominalEtchTimeS = 600;
    private const string SourcePower = "SourceRFLoadPower";
    private const float MainEtchW = 1500;

    /// <summary>展示故障：主蝕刻期間把某個真實訊號乘上倍率。原始資料沒有故障標記，所以故障都是注入的。</summary>
    public static readonly IReadOnlyDictionary<string, (string Sensor, float Factor)> Faults =
        new Dictionary<string, (string, float)>
        {
            ["pressure-high"] = ("Pressure", 1.05f),
            ["rf-reflected"] = ("SourceRFReflectedPower", 1.10f),
            ["he-leak"] = ("HeliumBPFlow", 2.0f),
            ["gas-low"] = ("Gas5Flow", 0.97f),
        };

    private readonly Dictionary<(int Lot, int Wafer), ReplayWafer> wafers = [];
    private readonly int powerIndex;

    public double PeriodS { get; }
    public IReadOnlyList<string> Sensors { get; }
    public IReadOnlyCollection<(int Lot, int Wafer)> Keys => wafers.Keys;

    private sealed record Entry(int Lot, int Wafer, long Offset, int Samples, double? DepthUm);
    private sealed record Manifest(double PeriodS, string[] Sensors, Entry[] Wafers);

    private BoschReplay(Manifest manifest, float[] values)
    {
        (PeriodS, Sensors) = (manifest.PeriodS, manifest.Sensors);
        powerIndex = Array.IndexOf(manifest.Sensors, SourcePower);
        if (powerIndex < 0)
            throw new FormatException($"replay data has no {SourcePower}");
        foreach (var w in manifest.Wafers)
            wafers[(w.Lot, w.Wafer)] = new(w.Samples, Sensors.Count,
                values.AsMemory(checked((int)(w.Offset * Sensors.Count)), w.Samples * Sensors.Count), w.DepthUm);
    }

    public static BoschReplay Load(string directory)
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("replay.bin is little-endian");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(directory, "replay.json")), JsonSerializerOptions.Web)
            ?? throw new FormatException("empty replay.json");
        return new(manifest, MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(Path.Combine(directory, "replay.bin"))).ToArray());
    }

    [GeneratedRegex("^BOSCH-L([0-9]{2})(-.+)?$")]
    private static partial Regex LotPattern();

    /// <summary>這一批、這個 slot 要重播的資料；批號格式不對或沒有這片時為 null。</summary>
    public ReplayWafer? Find(string lotId, int slot) =>
        LotPattern().Match(lotId) is { Success: true } match ? wafers.GetValueOrDefault((int.Parse(match.Groups[1].Value), slot)) : null;

    /// <summary>第 sample 個取樣點的感測值，主蝕刻期間套用故障。</summary>
    public float[] Read(ReplayWafer wafer, int sample, string? fault)
    {
        var row = wafer.Row(sample).ToArray();
        if (fault is not null && Faults.TryGetValue(fault, out var change) && row[powerIndex] > MainEtchW)
            for (var i = 0; i < row.Length; i++)
                if (Sensors[i] == change.Sensor)
                    row[i] *= change.Factor;
        return row;
    }

    /// <summary>
    /// 蝕刻時間改變後的深度，假設深度和主蝕刻時間成正比：真實深度 × 時間 / 標稱時間。
    /// 時間等於標稱值時就是資料裡的真實量測；調整過的是推算值，不是量測。
    /// </summary>
    public static double ScaledDepth(double measuredUm, double etchTimeS) => measuredUm * etchTimeS / NominalEtchTimeS;
}
