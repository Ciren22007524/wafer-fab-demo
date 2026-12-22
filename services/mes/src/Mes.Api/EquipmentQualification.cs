using Microsoft.Data.Sqlite;

namespace Mes.Api;

public sealed record OpenQualification(string? EquipmentId, string? RecordId, string? Operator);
public sealed record PlanQualification(string? LotId, string? CarrierId, string? Ppid, int WaferCount, string? Operator, int? ParticleUpperLimit = null);
public sealed record QualificationResult(string? Operator, string? Parameter, double? Value, double? Lower, double? Upper, string? Unit, string? Note, string? SourceEventId = null)
{
    public bool Passed => Value >= Lower && Value <= Upper;
}
public sealed record ReleaseQualification(string? Operator, string? Note);
public sealed record QualificationAttempt(string LotId, string PlannedBy, string PlannedAt, string LotState, string Ppid,
    string? RecordedAt, QualificationResult? Result, int? ParticleUpperLimit);
public sealed record Qualification(long Id, string EquipmentId, string RecordId, string WorkOrderId, string Chamber, string OpenedBy,
    string OpenedAt, string? ReleasedAt, string? ReleasedBy, string? ReleaseNote, IReadOnlyList<QualificationAttempt> Attempts);

public sealed partial class LotService
{
    private const string QualificationSchema = """
        CREATE TABLE IF NOT EXISTS equipment_qualification (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            equipment_id TEXT NOT NULL,
            record_id TEXT NOT NULL,
            opened_by TEXT NOT NULL,
            opened_at TEXT NOT NULL,
            released_at TEXT,
            released_by TEXT,
            release_note TEXT,
            UNIQUE (equipment_id, record_id),
            FOREIGN KEY (equipment_id, record_id) REFERENCES equipment_maintenance(equipment_id, record_id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS qualification_active ON equipment_qualification(equipment_id) WHERE released_at IS NULL;
        CREATE TABLE IF NOT EXISTS qualification_attempt (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            qualification_id INTEGER NOT NULL REFERENCES equipment_qualification(id),
            lot_id TEXT NOT NULL UNIQUE REFERENCES lots(lot_id),
            planned_by TEXT NOT NULL,
            planned_at TEXT NOT NULL,
            recorded_at TEXT,
            result TEXT,
            particle_upper_limit INTEGER
        );
        """;

    public IReadOnlyList<Qualification> Qualifications(bool activeOnly)
    {
        using var db = Open();
        return ReadQualifications(db, null, activeOnly ? "WHERE q.released_at IS NULL" : "ORDER BY q.id DESC");
    }

    private static List<Qualification> ReadQualifications(SqliteConnection db, SqliteTransaction? tx, string filter,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, $"""
            SELECT q.id, q.equipment_id, q.record_id, json_extract(m.report, '$.workOrderId'), m.chamber,
                   q.opened_by, q.opened_at, q.released_at, q.released_by, q.release_note
            FROM equipment_qualification q JOIN equipment_maintenance m USING (equipment_id, record_id) {filter}
            """, parameters);
        var results = new List<Qualification>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                results.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), Text(reader, 7), Text(reader, 8), Text(reader, 9), []));
        for (var index = 0; index < results.Count; index++)
        {
            var qualification = results[index];
            results[index] = qualification with { Attempts = ReadAttempts(db, tx, qualification.Id) };
        }
        return results;
    }

    private static List<QualificationAttempt> ReadAttempts(SqliteConnection db, SqliteTransaction? tx, long id)
    {
        using var command = Command(db, tx, """
            SELECT a.lot_id, a.planned_by, a.planned_at, l.state, l.route_id, a.recorded_at, a.result, a.particle_upper_limit
            FROM qualification_attempt a JOIN lots l USING (lot_id) WHERE a.qualification_id = $id ORDER BY a.id
            """, ("$id", id));
        using var reader = command.ExecuteReader();
        var results = new List<QualificationAttempt>();
        while (reader.Read())
            results.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                Routes.All[reader.GetString(4)].Steps[0].Ppid, Text(reader, 5),
                Text(reader, 6) is { } result ? System.Text.Json.JsonSerializer.Deserialize<QualificationResult>(result) : null,
                reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        return results;
    }

    private static Qualification FindQualification(SqliteConnection db, SqliteTransaction? tx, long id) =>
        ReadQualifications(db, tx, "WHERE q.id = $id", ("$id", id)).SingleOrDefault()
        ?? throw new MesException(404, "qualification_not_found", $"qualification #{id} does not exist");

    private static bool PendingQualification(SqliteConnection db, SqliteTransaction? tx, string equipmentId)
    {
        using var command = Command(db, tx, """
            SELECT 1 FROM equipment_qualification WHERE equipment_id = $tool AND released_at IS NULL
            """, ("$tool", equipmentId));
        return command.ExecuteScalar() is not null;
    }

    private static string QualificationActor(string? actor)
    {
        var value = actor?.Trim() ?? "";
        return IdPattern().IsMatch(value) && !value.Contains('\n') ? value
            : throw new MesException(400, "invalid_operator", "enter an operator ID of 1–64 characters");
    }

    public Qualification OpenEquipmentQualification(OpenQualification request)
    {
        var tool = request.EquipmentId;
        var recordId = request.RecordId ?? "";
        var actor = QualificationActor(request.Operator);
        var primary = Routes.EtchDemo.Steps[0].EquipmentId;
        if (tool != primary && !(dualTools && tool == SecondaryEquipment))
            throw new MesException(400, "unknown_equipment", "equipment is not configured");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (ReadQualifications(db, tx, "WHERE q.equipment_id = $tool AND q.record_id = $record",
                    ("$tool", tool), ("$record", recordId)).SingleOrDefault() is { } existing)
                return existing;
            if (PendingQualification(db, tx, tool!))
                throw new MesException(409, "equipment_pending_qualification", $"{tool} already has an open qualification");
            using var maintenance = Command(db, tx, """
                SELECT 1 FROM equipment_maintenance WHERE equipment_id = $tool AND record_id = $record
                """, ("$tool", tool), ("$record", recordId));
            if (maintenance.ExecuteScalar() is null)
                throw new MesException(404, "maintenance_not_found", "maintenance record not found on this equipment");
            if (QueryLots(db, tx, """
                WHERE (selected_equipment_id = $tool AND state <> 'COMPLETED')
                   OR (selected_equipment_id IS NULL AND state = 'RUNNING' AND $tool = $primary)
                """, ("$tool", tool), ("$primary", primary)).Count != 0)
                throw new MesException(409, "equipment_busy", "wait until the equipment has no running or reserved lot");
            var id = Insert(db, tx, """
                INSERT INTO equipment_qualification (equipment_id, record_id, opened_by, opened_at)
                VALUES ($tool, $record, $actor, $at)
                """, ("$tool", tool), ("$record", recordId), ("$actor", actor), ("$at", Now()));
            tx.Commit();
            return FindQualification(db, null, id);
        }
    }

    private Qualification SetupQualificationLot(SqliteConnection db, SqliteTransaction tx, long id)
    {
        var qualification = FindQualification(db, tx, id);
        if (qualification.ReleasedAt is not null)
            throw new MesException(409, "qualification_released", "equipment was already released");
        if (qualification.Attempts.LastOrDefault() is { Result: null })
            throw new MesException(409, "qualification_attempt_pending", "record the current attempt before planning another lot");
        return qualification;
    }

    public Lot PlanEquipmentQualification(long id, PlanQualification plan)
    {
        var actor = QualificationActor(plan.Operator);
        var route = Routes.QualificationRoutes.SingleOrDefault(route => route.Steps[0].Ppid == plan.Ppid)
            ?? throw new MesException(400, "invalid_qualification_recipe", "select ET-DEMO-A or ET-DEMO-B");
        if (plan.ParticleUpperLimit is < 0)
            throw new MesException(400, "invalid_particle_limit", "particle upper limit must be nonnegative");
        return CreateLot(new(plan.LotId, plan.CarrierId, null, plan.WaferCount, "QUALIFICATION", route.RouteId),
            id, actor, plan.ParticleUpperLimit).Lot;
    }

    private static int? ParticleUpperLimit(SqliteConnection db, SqliteTransaction? tx, string lotId)
    {
        using var command = Command(db, tx, "SELECT particle_upper_limit FROM qualification_attempt WHERE lot_id = $lot",
            ("$lot", lotId));
        return command.ExecuteScalar() is long limit ? (int)limit : null;
    }

    internal bool IsAutomaticQualification(Lot lot)
    {
        if (!lot.IsQualification)
            return false;
        using var db = Open();
        return ParticleUpperLimit(db, null, lot.LotId).HasValue;
    }

    private void RecordParticleResult(SqliteConnection db, SqliteTransaction tx, Lot lot, string eventId,
        IReadOnlyDictionary<string, uint>? counts)
    {
        if (!lot.IsQualification || ParticleUpperLimit(db, tx, lot.LotId) is not { } limit)
            return;
        using var command = Command(db, tx, """
            SELECT m.chamber FROM qualification_attempt a JOIN equipment_qualification q ON q.id = a.qualification_id
            JOIN equipment_maintenance m ON m.equipment_id = q.equipment_id AND m.record_id = q.record_id
            WHERE a.lot_id = $lot
            """, ("$lot", lot.LotId));
        var chamber = (string)command.ExecuteScalar()!;
        uint? count = counts?.TryGetValue(chamber, out var value) == true ? value : null;
        var result = new QualificationResult("EAP", "particle", count, 0, limit, "particles/wafer",
            count.HasValue ? $"Maximum simulated particle count on {chamber}"
                : $"Missing particle measurement on {chamber}. Repeat verification.", eventId);
        Execute(db, tx, """
            UPDATE qualification_attempt SET result = $result, recorded_at = $at WHERE lot_id = $lot AND result IS NULL
            """, ("$result", System.Text.Json.JsonSerializer.Serialize(result)), ("$at", Now()), ("$lot", lot.LotId));
        AddHistory(db, tx, lot, "QUALIFICATION_PARTICLE_RESULT", "EAP",
            count.HasValue ? $"{chamber} max particle count: {count} (limit {limit})" : $"Missing particle measurement on {chamber}",
            eventId, equipmentId: lot.EquipmentId, ppid: lot.Step?.Ppid);
    }

    public Qualification SaveQualificationResult(long id, string lotId, QualificationResult result)
    {
        var actor = QualificationActor(result.Operator);
        if (result.Value is not { } value || result.Lower is not { } lower || result.Upper is not { } upper
            || !double.IsFinite(value) || !double.IsFinite(lower) || !double.IsFinite(upper) || lower > upper
            || result.Parameter?.Trim().Length is not (>= 1 and <= 100)
            || result.Unit?.Trim().Length is not (>= 1 and <= 40)
            || result.Note?.Trim().Length is not (>= 1 and <= 1000))
            throw new MesException(400, "invalid_qualification_result", "provide a measurement, valid limits, a unit and a note");
        result = result with { Operator = actor, Parameter = result.Parameter!.Trim(), Unit = result.Unit!.Trim(),
            Note = result.Note!.Trim(), SourceEventId = null };
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var qualification = FindQualification(db, tx, id);
            var attempt = qualification.Attempts.LastOrDefault(a => a.LotId == lotId)
                ?? throw new MesException(404, "qualification_attempt_not_found", "lot does not belong to this qualification");
            if (attempt.ParticleUpperLimit.HasValue)
                throw new MesException(409, "equipment_result_required", "this qualification uses the equipment particle result");
            if (attempt.Result == result)
                return qualification;
            if (qualification.ReleasedAt is not null || attempt.Result is not null || attempt.LotState != LotState.Completed)
                throw new MesException(409, "qualification_result_unavailable", "record one result after the verification lot completes");
            if (result.Passed && QueryHolds(db, tx, lotId, activeOnly: true).Count != 0)
                throw new MesException(409, "lot_on_hold", "review all active holds before recording a pass");
            Execute(db, tx, "UPDATE qualification_attempt SET result = $result, recorded_at = $at WHERE lot_id = $lot",
                ("$result", System.Text.Json.JsonSerializer.Serialize(result)), ("$at", Now()), ("$lot", lotId));
            tx.Commit();
            return FindQualification(db, null, id);
        }
    }

    public Qualification ReleaseEquipmentQualification(long id, ReleaseQualification request)
    {
        var actor = QualificationActor(request.Operator);
        var note = request.Note?.Trim();
        if (note?.Length is not (>= 1 and <= 1000))
            throw new MesException(400, "invalid_qualification_release", "enter a release note");
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var qualification = FindQualification(db, tx, id);
            if (qualification.ReleasedAt is not null)
                return qualification;
            if (qualification.Attempts.LastOrDefault() is not { Result.Passed: true } attempt
                || QueryHolds(db, tx, attempt.LotId, activeOnly: true).Count != 0)
                throw new MesException(409, "qualification_not_passed", "latest verification must pass and have no active hold");
            Execute(db, tx, """
                UPDATE equipment_qualification SET released_at = $at, released_by = $actor, release_note = $note WHERE id = $id
                """, ("$at", Now()), ("$actor", actor), ("$note", note), ("$id", id));
            tx.Commit();
            return FindQualification(db, null, id);
        }
    }
}
