using System.Text.Json;
using Eap.Contracts;

namespace Mes.Api;

public sealed record EquipmentMaintenance(string EquipmentId, MaintenanceReport Report);

public sealed partial class LotService
{
    private static readonly JsonSerializerOptions MaintenanceJson = new(JsonSerializerDefaults.Web);

    internal bool ImportMaintenance(string equipmentId, MaintenanceReport report)
    {
        var payload = JsonSerializer.Serialize(report, MaintenanceJson);
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var inserted = Execute(db, tx, """
                INSERT INTO equipment_maintenance (equipment_id, record_id, chamber, completed_at, report)
                VALUES ($equipment, $id, $chamber, $completed, $report)
                ON CONFLICT(equipment_id, record_id) DO NOTHING
                """, ("$equipment", equipmentId), ("$id", report.RecordId), ("$chamber", report.Chamber),
                ("$completed", report.CompletedAt), ("$report", payload));
            if (inserted == 0)
            {
                using var existing = Command(db, tx, """
                    SELECT report FROM equipment_maintenance WHERE equipment_id = $equipment AND record_id = $id
                    """, ("$equipment", equipmentId), ("$id", report.RecordId));
                if (!string.Equals((string?)existing.ExecuteScalar(), payload, StringComparison.Ordinal))
                    throw new MesException(409, "maintenance_record_conflict", "recordId is already used on this equipment");
            }
            tx.Commit();
            return inserted == 1;
        }
    }

    public IReadOnlyList<EquipmentMaintenance> MaintenanceHistory(string? equipmentId, string? chamber,
        DateOnly? from, DateOnly? to, DateTimeOffset? before, int limit, int offset)
    {
        if ((equipmentId is not null && !MaintenanceReport.ValidId(equipmentId))
            || (chamber is not null && !MaintenanceReport.ValidId(chamber))
            || from > to || limit is < 1 or > 200 || offset < 0)
            throw new MesException(400, "invalid_maintenance_query", "check filters (UTC dates), limit (1–200) and offset (0 or higher)");

        using var db = Open();
        using var command = Command(db, null, """
            SELECT equipment_id, report FROM equipment_maintenance
            WHERE ($equipment IS NULL OR equipment_id = $equipment)
                AND ($chamber IS NULL OR chamber = $chamber)
                AND ($from IS NULL OR completed_at >= $from)
                AND ($to IS NULL OR completed_at <= $to)
                AND ($before IS NULL OR completed_at <= $before)
            ORDER BY completed_at DESC, equipment_id, record_id
            LIMIT $limit OFFSET $offset
            """, ("$equipment", equipmentId), ("$chamber", chamber),
            ("$from", from is { } start ? MaintenanceReport.Utc(new(start, TimeOnly.MinValue, TimeSpan.Zero)) : null),
            ("$to", to is { } end ? MaintenanceReport.Utc(new(end, TimeOnly.MaxValue, TimeSpan.Zero)) : null),
            ("$before", before is { } cutoff ? MaintenanceReport.Utc(cutoff) : null), ("$limit", limit), ("$offset", offset));
        using var reader = command.ExecuteReader();
        var results = new List<EquipmentMaintenance>();
        while (reader.Read())
            results.Add(new(reader.GetString(0), JsonSerializer.Deserialize<MaintenanceReport>(reader.GetString(1), MaintenanceJson)!));
        return results;
    }
}
