namespace Equipment.Simulator;

/// <summary>
/// 機台檢測後的晶圓圖（展示值）。每格一個 bin 字元，row-major：
/// <see cref="Good"/> 良品 die、<see cref="Defect"/> 缺陷 die、<see cref="Null"/> 晶圓外（沒有 die）。
/// 與 WM-811K 的 0（晶圓外）／1（良品）／2（缺陷）一一對應，defect-inspection 的模型可以直接分類。
/// </summary>
public sealed record WaferMap(string WaferId, int Rows, int Columns, string Bins, string? Pattern)
{
    public const char Good = '1';
    public const char Defect = 'X';
    public const char Null = '.';
    public const int Size = 26;
    /// <summary>die 尺寸（µm），只用在 S12F4 回報。</summary>
    public const float DieSize = 7000f;

    public int GoodDies => Bins.Count(b => b == Good);
    public int DefectDies => Bins.Count(b => b == Defect);

    /// <summary>
    /// 產生晶圓圖：大部分是零星隨機缺陷；pattern 為 Edge-Ring（chamber 壓力異常）或 Scratch（手臂卡片）時加上對應形狀。
    /// 以片號當亂數種子，同一片晶圓每次產生的結果相同。
    /// </summary>
    public static WaferMap Generate(string waferId, string? pattern)
    {
        var random = new Random(StableHash(waferId));
        var bins = new char[Size * Size];
        var center = (Size - 1) / 2.0;
        var radius = Size / 2.0;
        // 刮傷：從晶圓一側斜穿過去的一條線。
        var angle = random.NextDouble() * Math.PI;
        var (dx, dy) = (Math.Cos(angle), Math.Sin(angle));
        var offset = (random.NextDouble() - 0.5) * radius;
        for (var row = 0; row < Size; row++)
        {
            for (var column = 0; column < Size; column++)
            {
                var (x, y) = (column - center, row - center);
                var r = Math.Sqrt(x * x + y * y) / radius;
                char bin;
                if (r > 0.98)
                    bin = Null;
                else if (pattern == "Edge-Ring" && r > 0.8 && random.NextDouble() < 0.85)
                    bin = Defect;
                else if (pattern == "Scratch" && Math.Abs(x * dy - y * dx - offset) < 0.7 && random.NextDouble() < 0.9)
                    bin = Defect;
                else
                    bin = random.NextDouble() < 0.015 ? Defect : Good;
                bins[row * Size + column] = bin;
            }
        }
        return new(waferId, Size, Size, new string(bins), pattern);
    }

    /// <summary>string.GetHashCode 每次執行都不同，這裡要固定的種子。</summary>
    /// <summary>FNV-1a：不同於 string.GetHashCode，每次執行結果都相同。</summary>
    internal static int StableHash(string text)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in text)
                hash = (hash ^ c) * 16777619;
            return hash;
        }
    }
}
