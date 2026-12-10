using System.Text.Json;

namespace Mes.Api;

/// <summary>解析 RabbitMQ 的 EAP 事件，批次狀態由 LotService 套用與去重。</summary>
public sealed class EventIntake(LotService lots, Action<string, Dictionary<string, object?>> log)
{
    /// <summary>解析一則訊息並套用；格式不對的訊息記錄後略過（重送也一樣是錯的）。</summary>
    public bool Apply(string routingKey, string payload)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            log("mes.bad_message", new() { ["routingKey"] = routingKey });
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (Str(root, "eventId") is { } eventId && Str(root, "kind") is { } kind)
            return lots.ApplyEapEvent(eventId, kind, Str(root, "lotId"), Str(root, "equipmentId"), Str(root, "ppid"));
        return false;
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
