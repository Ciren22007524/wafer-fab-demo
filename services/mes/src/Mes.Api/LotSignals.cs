using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mes.Api;

/// <summary>
/// 送給 MES 的批次訊號（通用格式，contracts/lot-signals.md；ADR 0001 第 4.4 節）。
/// 摘要由送出的服務產生，MES 不解析各來源自己的欄位。
/// </summary>
public sealed record LotSignal(
    string SignalId, string Source, string Kind, string Action, string ReasonCode, string LotId, string? WaferId,
    string? EquipmentId, string? Chamber, string Summary, string? SourceEventId, string? At)
{
    public const string HoldLot = "HOLD_LOT";
    public const string Record = "RECORD";
    public const int MaxSummary = 500;
    public const int MaxId = 128;

    /// <summary>解析並檢查格式；不合格式時回傳 null 與原因。</summary>
    public static (LotSignal? Signal, string? Error) Parse(string payload)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, "bad_json");
        }
        if (root.ValueKind != JsonValueKind.Object)
            return (null, "not_an_object");
        var signalId = Str(root, "signalId");
        var source = Str(root, "source");
        var kind = Str(root, "kind");
        var action = Str(root, "action");
        var reasonCode = Str(root, "reasonCode");
        var lotId = Str(root, "lotId");
        var summary = Str(root, "summary") ?? "";
        if (string.IsNullOrEmpty(signalId) || signalId.Length > MaxId)
            return (null, "signalId");
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(lotId))
            return (null, "missing_field");
        if (action is not (HoldLot or Record))
            return (null, "action");
        if (reasonCode is null || !LotSignalSources.ReasonCodePattern().IsMatch(reasonCode))
            return (null, "reasonCode");
        if (summary.Length > MaxSummary)
            return (null, "summary");
        return (new LotSignal(signalId, source, kind, action, reasonCode, lotId, Str(root, "waferId"), Str(root, "equipmentId"),
            Str(root, "chamber"), summary, Str(root, "sourceEventId"), Str(root, "at")), null);
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// 來源對應表：哪個帳號可以送批次訊號、能用哪些 hold 原因碼。設定檔是 JSON 物件，例如
/// <c>{"fdc": ["FDC_OOC"], "yield": ["YIELD_PATTERN"]}</c>（帳號小寫）。
/// 加一個新來源 = 在 infra/rabbitmq 加帳號與權限、在這裡加一行，MES 程式碼不用改。
/// </summary>
public sealed partial class LotSignalSources
{
    public const string DefaultFile = "lot-signal-sources.json";
    private readonly Dictionary<string, HashSet<string>> sources;

    public LotSignalSources(IReadOnlyDictionary<string, IReadOnlyCollection<string>> sources)
    {
        this.sources = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sender, codes) in sources)
        {
            foreach (var code in codes)
                if (!ReasonCodePattern().IsMatch(code))
                    throw new ArgumentException($"bad reason code {code} for {sender}");
            this.sources[sender] = new HashSet<string>(codes, StringComparer.Ordinal);
        }
    }

    public IReadOnlyCollection<string> Senders => sources.Keys;

    public bool Allows(string sender, string reasonCode) => sources.TryGetValue(sender, out var codes) && codes.Contains(reasonCode);

    public static LotSignalSources Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("lot signal sources must be a JSON object");
        var map = new Dictionary<string, IReadOnlyCollection<string>>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
                throw new FormatException($"{property.Name}: expected an array of reason codes");
            map[property.Name] = [.. property.Value.EnumerateArray().Select(code =>
                code.ValueKind == JsonValueKind.String ? code.GetString()! : throw new FormatException($"{property.Name}: reason codes must be strings"))];
        }
        return new LotSignalSources(map);
    }

    public static LotSignalSources Load(string path) => Parse(File.ReadAllText(path));

    [GeneratedRegex("^[A-Z][A-Z0-9_]{2,31}$")]
    internal static partial Regex ReasonCodePattern();
}

/// <summary>
/// 套用批次訊號：檢查寄件者、來源與原因碼，再交給 <see cref="LotService.ApplyHoldSignal"/>（以 signalId 去重）。
/// 寄件者在 RabbitMQ 是 broker 驗證過的 AMQP <c>user_id</c>；沒有 RabbitMQ 時（過渡用的 MQTT topic <see cref="MqttTopic"/>）是 topic 第三段，沒有驗證。
/// 格式錯誤、寄件者不符、不在對應表、找不到批次：記錄後回傳 false（重送也一樣是錯的）；資料庫錯誤照常丟例外，由收訊端重送。
/// </summary>
public sealed class LotSignalIntake(LotService lots, LotSignalSources sources, Action<string, Dictionary<string, object?>> log)
{
    /// <summary>過渡用（ADR 0001 階段 5 移除）：<c>fab/mes/{寄件者}/lot-signal</c>。</summary>
    public const string MqttTopic = "fab/mes/+/lot-signal";

    /// <summary><c>fab/mes/{寄件者}/lot-signal</c> → 寄件者；其他 topic 回傳 null。</summary>
    public static string? SenderFromTopic(string topic) =>
        topic.Split('/') is ["fab", "mes", { Length: > 0 } sender, "lot-signal"] ? sender : null;

    public bool Apply(string? sender, string payload)
    {
        var (signal, error) = LotSignal.Parse(payload);
        if (signal is null)
        {
            log(error == "bad_json" ? "mes.bad_message" : "mes.signal_rejected", new() { ["sender"] = sender, ["reason"] = error });
            return false;
        }
        string? rejected = null;
        if (string.IsNullOrEmpty(sender))
            rejected = "unverified_sender";
        else if (!string.Equals(sender, signal.Source, StringComparison.OrdinalIgnoreCase))
            rejected = "source_mismatch";
        else if (!sources.Allows(sender, signal.ReasonCode))
            rejected = "reason_not_allowed";
        if (rejected is not null)
        {
            log("mes.signal_rejected", new()
            {
                ["sender"] = sender, ["source"] = signal.Source, ["reasonCode"] = signal.ReasonCode, ["signalId"] = signal.SignalId, ["reason"] = rejected,
            });
            return false;
        }
        var applied = lots.ApplyHoldSignal(new HoldSignal(signal.Source.ToUpperInvariant(), signal.ReasonCode, signal.SignalId, signal.Kind,
            signal.Action, signal.LotId, signal.WaferId, signal.EquipmentId, signal.Chamber, signal.Summary));
        if (applied)
            log("mes.signal", new()
            {
                ["source"] = signal.Source, ["lotId"] = signal.LotId, ["kind"] = signal.Kind, ["action"] = signal.Action, ["waferId"] = signal.WaferId,
            });
        return applied;
    }
}
