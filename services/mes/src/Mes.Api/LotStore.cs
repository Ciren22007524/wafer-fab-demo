using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mes.Api;

/// <summary>LotService 的 SQLite 存取：資料表、查詢與寫入的小工具。</summary>
public sealed partial class LotService
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS lots (
            lot_id TEXT PRIMARY KEY,
            carrier_id TEXT NOT NULL,
            product TEXT NOT NULL,
            route_id TEXT NOT NULL,
            step_index INTEGER NOT NULL,
            state TEXT NOT NULL,
            wafer_ids TEXT NOT NULL,
            pause_requested INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            priority INTEGER NOT NULL DEFAULT 3,
            due_at TEXT,
            waiting_since TEXT,
            selected_equipment_id TEXT,
            q_time_due_at TEXT,
            q_time_released INTEGER NOT NULL DEFAULT 0,
            rework_count INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS lots_carrier ON lots (carrier_id, state);
        CREATE TABLE IF NOT EXISTS holds (
            hold_id INTEGER PRIMARY KEY AUTOINCREMENT,
            lot_id TEXT NOT NULL REFERENCES lots (lot_id),
            reason_code TEXT NOT NULL,
            source TEXT NOT NULL,
            comment TEXT,
            wafer_id TEXT,
            ref_id TEXT,
            operation TEXT,
            created_at TEXT NOT NULL,
            released_at TEXT,
            released_by TEXT,
            release_comment TEXT
        );
        CREATE INDEX IF NOT EXISTS holds_lot ON holds (lot_id);
        CREATE UNIQUE INDEX IF NOT EXISTS holds_ref ON holds (lot_id, ref_id) WHERE ref_id IS NOT NULL;
        CREATE TABLE IF NOT EXISTS history (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            lot_id TEXT NOT NULL REFERENCES lots (lot_id),
            at TEXT NOT NULL,
            action TEXT NOT NULL,
            operation TEXT,
            state TEXT NOT NULL,
            source TEXT NOT NULL,
            detail TEXT,
            ref_id TEXT,
            equipment_id TEXT,
            ppid TEXT,
            chamber TEXT,
            source_at TEXT
        );
        CREATE INDEX IF NOT EXISTS history_lot ON history (lot_id, id);
        CREATE TABLE IF NOT EXISTS outbox (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            lot_id TEXT NOT NULL REFERENCES lots (lot_id),
            command TEXT NOT NULL,
            payload TEXT,
            status TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            next_attempt_at TEXT NOT NULL,
            last_error TEXT,
            completed_at TEXT,
            equipment_id TEXT
        );
        CREATE INDEX IF NOT EXISTS outbox_status ON outbox (status, id);
        CREATE TABLE IF NOT EXISTS equipment_maintenance (
            equipment_id TEXT NOT NULL,
            record_id TEXT NOT NULL,
            chamber TEXT NOT NULL,
            completed_at TEXT NOT NULL,
            report TEXT NOT NULL,
            PRIMARY KEY (equipment_id, record_id)
        );
        CREATE INDEX IF NOT EXISTS equipment_maintenance_completed ON equipment_maintenance (completed_at DESC);
        CREATE TABLE IF NOT EXISTS processed_messages (
            message_id TEXT PRIMARY KEY,
            kind TEXT NOT NULL,
            at TEXT NOT NULL
        );
        """;

    private void Migrate()
    {
        using var db = Open();
        // WAL：讀取（API 查詢）不會被寫入擋住。
        Execute(db, null, "PRAGMA journal_mode = WAL;");
        Execute(db, null, Schema);
        Execute(db, null, QualificationSchema);
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('qualification_attempt') WHERE name = 'particle_upper_limit'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE qualification_attempt ADD COLUMN particle_upper_limit INTEGER;");
        // 加入派工欄位之前建立的資料庫：補上欄位，等待起點先用最後更新時間。
        var columns = new HashSet<string>();
        using (var info = Command(db, null, "PRAGMA table_info(lots)"))
        using (var reader = info.ExecuteReader())
            while (reader.Read())
                columns.Add(reader.GetString(1));
        if (!columns.Contains("priority"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN priority INTEGER NOT NULL DEFAULT 3");
        if (!columns.Contains("due_at"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN due_at TEXT");
        if (!columns.Contains("waiting_since"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN waiting_since TEXT; UPDATE lots SET waiting_since = updated_at;");
        if (!columns.Contains("selected_equipment_id"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN selected_equipment_id TEXT;");
        if (!columns.Contains("q_time_due_at"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN q_time_due_at TEXT;");
        if (!columns.Contains("q_time_released"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN q_time_released INTEGER NOT NULL DEFAULT 0;");
        if (!columns.Contains("rework_count"))
            Execute(db, null, "ALTER TABLE lots ADD COLUMN rework_count INTEGER NOT NULL DEFAULT 0;");
        Execute(db, null, "CREATE INDEX IF NOT EXISTS lots_q_time_due ON lots (q_time_due_at) WHERE state = 'WAITING' AND q_time_released = 0;");
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('outbox') WHERE name = 'equipment_id'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE outbox ADD COLUMN equipment_id TEXT;");
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('history') WHERE name = 'equipment_id'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE history ADD COLUMN equipment_id TEXT;");
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('history') WHERE name = 'ppid'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE history ADD COLUMN ppid TEXT;");
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('history') WHERE name = 'chamber'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE history ADD COLUMN chamber TEXT;");
        using (var info = Command(db, null, "SELECT name FROM pragma_table_info('history') WHERE name = 'source_at'"))
            if (info.ExecuteScalar() is null)
                Execute(db, null, "ALTER TABLE history ADD COLUMN source_at TEXT;");
        Execute(db, null, "DELETE FROM processed_messages WHERE at < $cutoff",
            ("$cutoff", (clock.GetUtcNow() - ProcessedRetention).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")));
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        Execute(db, null, "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static long Insert(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql + " RETURNING rowid", parameters);
        return (long)command.ExecuteScalar()!;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static List<Lot> QueryLots(SqliteConnection db, SqliteTransaction? tx, string where, params (string, object?)[] parameters)
    {
        using var command = Command(db, tx, $"""
            SELECT lot_id, carrier_id, product, route_id, step_index, state, wafer_ids, pause_requested, created_at, updated_at,
                   priority, due_at, waiting_since, selected_equipment_id, q_time_due_at, q_time_released, rework_count
            FROM lots {where}
            """, parameters);
        using var reader = command.ExecuteReader();
        var list = new List<Lot>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                reader.GetString(5), JsonSerializer.Deserialize<string[]>(reader.GetString(6))!, reader.GetInt64(7) != 0,
                reader.GetString(8), reader.GetString(9), reader.GetInt32(10), Text(reader, 11), Text(reader, 12), Text(reader, 13), Text(reader, 14), reader.GetInt64(15) != 0, reader.GetInt32(16)));
        return list;
    }

    private static List<Hold> QueryHolds(SqliteConnection db, SqliteTransaction? tx, string lotId, bool activeOnly)
    {
        using var command = Command(db, tx, $"""
            SELECT hold_id, lot_id, reason_code, source, comment, wafer_id, ref_id, operation, created_at, released_at, released_by, release_comment
            FROM holds WHERE lot_id = $lot {(activeOnly ? "AND released_at IS NULL" : "")} ORDER BY hold_id
            """, ("$lot", lotId));
        using var reader = command.ExecuteReader();
        var list = new List<Hold>();
        while (reader.Read())
            list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(reader, 4), Text(reader, 5),
                Text(reader, 6), Text(reader, 7), reader.GetString(8), Text(reader, 9), Text(reader, 10), Text(reader, 11)));
        return list;
    }

    private static List<OutboxItem> QueryOutbox(SqliteConnection db, string where, params (string, object?)[] parameters) =>
        QueryOutbox(db, null, where, parameters);

    private static List<OutboxItem> QueryOutbox(SqliteConnection db, SqliteTransaction? tx, string where, params (string, object?)[] parameters)
    {
        using var command = Command(db, tx, $"""
            SELECT id, lot_id, command, payload, status, attempts, created_at, next_attempt_at, last_error, completed_at, equipment_id
            FROM outbox {where}
            """, parameters);
        using var reader = command.ExecuteReader();
        var list = new List<OutboxItem>();
        while (reader.Read())
            list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), reader.GetString(7), Text(reader, 8), Text(reader, 9), Text(reader, 10)));
        return list;
    }

    private Lot UpdateLot(SqliteConnection db, SqliteTransaction tx, Lot before, Lot after)
    {
        after = after with { UpdatedAt = Now() };
        Execute(db, tx, """
            UPDATE lots SET step_index = $step, state = $state, pause_requested = $pause, updated_at = $now,
                            priority = $priority, due_at = $due, waiting_since = $waiting, selected_equipment_id = $equipment,
                            q_time_due_at = $qtime, q_time_released = $qreleased, rework_count = $reworks
            WHERE lot_id = $id
            """, ("$step", after.StepIndex), ("$state", after.State), ("$pause", after.PauseRequested ? 1 : 0), ("$now", after.UpdatedAt),
            ("$priority", after.Priority), ("$due", after.DueAt), ("$waiting", after.WaitingSince), ("$equipment", after.SelectedEquipmentId), ("$qtime", after.QTimeDueAt),
            ("$qreleased", after.QTimeReleased ? 1 : 0), ("$reworks", after.ReworkCount), ("$id", before.LotId));
        return after;
    }

    private void AddHistory(SqliteConnection db, SqliteTransaction tx, Lot lot, string action, string source, string? detail,
        string? refId = null, string? operation = null, string? equipmentId = null, string? ppid = null, string? chamber = null, DateTimeOffset? sourceAt = null) =>
        Execute(db, tx, """
            INSERT INTO history (lot_id, at, action, operation, state, source, detail, ref_id, equipment_id, ppid, chamber, source_at)
            VALUES ($lot, $now, $action, $op, $state, $source, $detail, $ref, $equipment, $ppid, $chamber, $source_at)
            """, ("$lot", lot.LotId), ("$now", Now()), ("$action", action), ("$op", operation ?? lot.Step?.Operation),
            ("$state", lot.State), ("$source", source), ("$detail", detail), ("$ref", refId),
            ("$equipment", equipmentId), ("$ppid", ppid), ("$chamber", chamber), ("$source_at", sourceAt is { } at ? Timestamp(at) : null));
}
