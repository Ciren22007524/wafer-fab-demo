using System.Globalization;
using System.Text.RegularExpressions;

namespace Eap.Contracts;

/// <summary>Completed maintenance reported by the equipment. EAP supplies the equipment ID.</summary>
public sealed partial record MaintenanceReport(
    string? RecordId, string? WorkOrderId, string? Chamber, string? StartedAt, string? CompletedAt,
    string? Action, string? Result, string? PartsReplaced = null)
{
    public const string Kind = "MAINTENANCE_RECORDED";

    public MaintenanceReport? Normalize()
    {
        if (!ValidId(RecordId) || !ValidId(WorkOrderId) || !ValidId(Chamber)
            || !TryInstant(StartedAt, out var start) || !TryInstant(CompletedAt, out var end) || start > end
            || Action?.Trim().Length is not (>= 1 and <= 1000)
            || Result?.Trim().Length is not (>= 1 and <= 1000) || PartsReplaced?.Length > 1000)
            return null;
        return this with
        {
            StartedAt = Utc(start), CompletedAt = Utc(end), Action = Action!.Trim(), Result = Result!.Trim(),
            PartsReplaced = string.IsNullOrWhiteSpace(PartsReplaced) ? null : PartsReplaced.Trim(),
        };
    }

    public static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public static bool ValidId(string? value) => value is not null && IdPattern().IsMatch(value);

    private static bool TryInstant(string? value, out DateTimeOffset instant)
    {
        instant = default;
        return value is not null && InstantPattern().IsMatch(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z")]
    private static partial Regex InstantPattern();
}
