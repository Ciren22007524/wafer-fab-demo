using System.Globalization;
using System.Text.Json;

namespace Mes.Api;

/// <summary>
/// R2R 對一次 track-in 的建議：要帶給機台的配方參數（例如 PM1.EtchTimeS）。
/// Available 為 false 表示 R2R 沒回應，track-in 照常用配方的標稱值，履歷記 R2R_UNAVAILABLE。
/// 這一站不受 R2R 控制時 Parameters 為空。
/// </summary>
public sealed record R2rAdvice(bool Available, IReadOnlyDictionary<string, double> Parameters, string? RecommendationId, string Detail)
{
    public static R2rAdvice Unavailable(string detail) => new(false, new Dictionary<string, double>(), null, detail);

    /// <summary>給履歷看的一行，例如「PM1.EtchTimeS=51.2, PM2.EtchTimeS=52.04」。</summary>
    public string Describe() => string.Join(", ", Parameters.OrderBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => $"{p.Key}={p.Value.ToString("0.###", CultureInfo.InvariantCulture)}"));
}

public interface IR2rAdvisor
{
    Task<R2rAdvice> RecommendAsync(Lot lot, RouteStep step, CancellationToken cancellation);
}

internal static class R2rPayload
{
    internal static object Request(Lot lot, RouteStep step) => new
    {
        lotId = lot.LotId, equipmentId = step.EquipmentId, ppid = step.Ppid, operation = step.Operation, waferCount = lot.WaferIds.Count,
    };

    internal static R2rAdvice Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return R2rAdvice.Unavailable("invalid R2R reply");
        var parameters = new Dictionary<string, double>();
        if (root.TryGetProperty("parameters", out var values) && values.ValueKind == JsonValueKind.Object)
            foreach (var value in values.EnumerateObject())
                if (value.Value.ValueKind == JsonValueKind.Number && double.IsFinite(value.Value.GetDouble()))
                    parameters[value.Name] = value.Value.GetDouble();
        var id = root.TryGetProperty("recommendationId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        return new(true, parameters, id, parameters.Count > 0 ? "" : "not controlled by R2R");
    }
}
