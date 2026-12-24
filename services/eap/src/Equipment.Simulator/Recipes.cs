using System.Text.Json;

namespace Equipment.Simulator;

/// <summary>機台上保存的展示配方（PPID → 內容）。內容為自訂的展示參數，不代表任何真實蝕刻製程。</summary>
public static class Recipes
{
    public static Dictionary<string, string> Defaults() => new()
    {
        ["ET-DEMO-A"] = """{"ppid":"ET-DEMO-A","step":"main-etch","rfPowerW":800,"pressureMtorr":30,"gas":{"CF4Sccm":50,"O2Sccm":5},"chuckTempC":60,"etchTimeS":50,"note":"demo only"}""",
        ["ET-DEMO-B"] = """{"ppid":"ET-DEMO-B","step":"over-etch","rfPowerW":600,"pressureMtorr":40,"gas":{"CF4Sccm":40,"O2Sccm":10},"chuckTempC":60,"etchTimeS":20,"note":"demo only"}""",
        // 循環數與時間出自 BOSCH 資料集的說明；其他設定原始資料沒有提供。
        [BoschReplay.Ppid] = """{"ppid":"BOSCH-DSIE","step":"deep-silicon-etch","cycles":100,"cycle":{"SF6S":4.5,"C4F8S":1.5},"etchTimeS":600,"note":"Zenodo 17122442"}""",
    };

    /// <summary>展示故障 recipe-tamper：在機台上直接改動配方內容，用來展示 RMS 擋下開工。</summary>
    public static string Tampered(string body) => body.Replace("\"rfPowerW\":800", "\"rfPowerW\":950");

    /// <summary>配方的標稱蝕刻時間（秒）；內容不是 JSON 或沒有 etchTimeS 時為 null。</summary>
    public static double? EtchTime(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("etchTimeS", out var value) && value.TryGetDouble(out var seconds) ? seconds : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
