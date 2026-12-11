using System.Text.Json;
using Eap.Contracts;

namespace Mes.Api;

/// <summary>解析 RabbitMQ 的 EAP 事件，批次狀態由 LotService 套用與去重。</summary>
public sealed class EventIntake(LotService lots, Action<string, Dictionary<string, object?>> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>解析一則訊息並套用；格式不對的訊息記錄後略過（重送也一樣是錯的）。</summary>
    public bool Apply(string routingKey, string payload, string? sender = null)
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
        var kind = Str(root, "kind");
        if (kind == MaintenanceReport.Kind)
            return ApplyMaintenance(root, routingKey, sender);
        if (Str(root, "eventId") is { } eventId && kind is not null)
            return lots.ApplyEapEvent(eventId, kind, Str(root, "lotId"), Str(root, "equipmentId"), Str(root, "ppid"));
        return false;
    }

    private bool ApplyMaintenance(JsonElement root, string route, string? sender)
    {
        var equipment = Str(root, "equipmentId");
        var routeParts = route.Split('.', 3);
        if (sender != "eap" || !MaintenanceReport.ValidId(equipment)
            || routeParts is not ["eap", { Length: > 0 }, _] || routeParts[2] != equipment
            || !root.TryGetProperty("maintenance", out var record))
        {
            log("mes.maintenance_rejected", new() { ["routingKey"] = route, ["reason"] = "invalid_source_or_envelope" });
            return false;
        }
        try
        {
            var report = record.Deserialize<MaintenanceReport>(Json)?.Normalize();
            if (report is null)
                throw new JsonException("invalid maintenance record");
            return lots.ImportMaintenance(equipment!, report);
        }
        catch (JsonException)
        {
            log("mes.maintenance_rejected", new() { ["routingKey"] = route, ["reason"] = "invalid_record" });
            return false;
        }
        catch (MesException error) when (error.Error == "maintenance_record_conflict")
        {
            log("mes.maintenance_rejected", new() { ["routingKey"] = route, ["reason"] = error.Error });
            return false;
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
