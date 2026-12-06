namespace Equipment.Simulator;

/// <summary>
/// 展示用的蝕刻深度模型（integrated metrology 量到的值），數值都是自訂的展示值，不代表任何真實製程：
/// 深度 = chamber 蝕刻速率 × 配方係數 × 蝕刻時間 + 量測雜訊。
/// <list type="bullet">
/// <item>兩個 chamber 的基準速率不同（PM2 慢 1.5%），所以同一個蝕刻時間做出來的深度不同。</item>
/// <item>chamber 每加工一片，壁上沉積物多一點，速率慢 0.04%（老化）；PM 清潔後回到基準。</item>
/// <item>etch-rate 故障：PM1 速率掉 7%（例如 RF 輸出衰減），配方不變時深度會超出規格。</item>
/// </list>
/// 機台只回報量到的深度與實際用的蝕刻時間，目標值與規格是 R2R 的事。
/// </summary>
public sealed class EtchModel
{
    public static readonly IReadOnlyDictionary<string, double> BaseRate = new Dictionary<string, double>
    {
        ["PM1"] = 10.0,
        ["PM2"] = 9.85,
    };

    /// <summary>每個配方的速率係數：主蝕刻 1.0，過蝕刻 0.2。</summary>
    public static readonly IReadOnlyDictionary<string, double> RecipeScale = new Dictionary<string, double>
    {
        ["ET-DEMO-A"] = 1.0,
        ["ET-DEMO-B"] = 0.2,
    };

    public const double AgingPerWafer = 0.0004;
    public const string RateFaultChamber = "PM1";
    public const double RateFaultFactor = 0.93;
    public const double NoiseSigma = 2.5;
    public const string Unit = "nm";

    private readonly Dictionary<string, int> sinceClean = BaseRate.Keys.ToDictionary(c => c, _ => 0);

    /// <summary>上次 PM 清潔後加工了幾片。</summary>
    public int WafersSinceClean(string chamber) => sinceClean.GetValueOrDefault(chamber);

    /// <summary>目前的蝕刻速率（nm/s，配方係數 1.0 時）。</summary>
    public double Rate(string chamber, string? fault) =>
        BaseRate.GetValueOrDefault(chamber, 10.0) * (1 - AgingPerWafer * WafersSinceClean(chamber))
        * (fault == "etch-rate" && chamber == RateFaultChamber ? RateFaultFactor : 1.0);

    /// <summary>加工一片：回傳量到的深度（nm，四捨五入到 0.1），並把這個 chamber 的老化加一片。</summary>
    public double Process(string waferId, string chamber, string ppid, double etchTimeS, string? fault)
    {
        var depth = Rate(chamber, fault) * RecipeScale.GetValueOrDefault(ppid, 1.0) * etchTimeS + Noise(waferId) * NoiseSigma;
        sinceClean[chamber] = WafersSinceClean(chamber) + 1;
        return Math.Round(depth, 1);
    }

    /// <summary>PM 清潔：老化歸零。未知的 chamber 回傳 false。</summary>
    public bool Clean(string chamber)
    {
        if (!sinceClean.ContainsKey(chamber))
            return false;
        sinceClean[chamber] = 0;
        return true;
    }

    /// <summary>以片號當種子的近似標準常態雜訊（12 個均勻亂數相加減 6），同一片每次相同。</summary>
    public static double Noise(string waferId)
    {
        var random = new Random(WaferMap.StableHash(waferId + "/depth"));
        var sum = 0.0;
        for (var i = 0; i < 12; i++)
            sum += random.NextDouble();
        return sum - 6.0;
    }
}
