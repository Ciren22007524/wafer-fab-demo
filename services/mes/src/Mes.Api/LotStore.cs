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
            updated_at TEXT NOT NULL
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
            ref_id TEXT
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
            completed_at TEXT
        );
        CREATE INDEX IF NOT EXISTS outbox_status ON outbox (status, id);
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
            SELECT lot_id, carrier_id, product, route_id, step_index, state, wafer_ids, pause_requested, created_at, updated_at
            FROM lots {where}
            """, parameters);
        using var reader = command.ExecuteReader();
        var list = new List<Lot>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                reader.GetString(5), JsonSerializer.Deserialize<string[]>(reader.GetString(6))!, reader.GetInt64(7) != 0,
                reader.GetString(8), reader.GetString(9)));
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
            SELECT id, lot_id, command, payload, status, attempts, created_at, next_attempt_at, last_error, completed_at
            FROM outbox {where}
            """, parameters);
        using var reader = command.ExecuteReader();
        var list = new List<OutboxItem>();
        while (reader.Read())
            list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), reader.GetString(7), Text(reader, 8), Text(reader, 9)));
        return list;
    }

    private Lot UpdateLot(SqliteConnection db, SqliteTransaction tx, Lot before, Lot after)
    {
        after = after with { UpdatedAt = Now() };
        Execute(db, tx, """
            UPDATE lots SET step_index = $step, state = $state, pause_requested = $pause, updated_at = $now WHERE lot_id = $id
            """, ("$step", after.StepIndex), ("$state", after.State), ("$pause", after.PauseRequested ? 1 : 0), ("$now", after.UpdatedAt),
            ("$id", before.LotId));
        return after;
    }

    private void AddHistory(SqliteConnection db, SqliteTransaction tx, Lot lot, string action, string source, string? detail,
        string? refId = null, string? operation = null) =>
        Execute(db, tx, """
            INSERT INTO history (lot_id, at, action, operation, state, source, detail, ref_id)
            VALUES ($lot, $now, $action, $op, $state, $source, $detail, $ref)
            """, ("$lot", lot.LotId), ("$now", Now()), ("$action", action), ("$op", operation ?? lot.Step?.Operation),
            ("$state", lot.State), ("$source", source), ("$detail", detail), ("$ref", refId));
}
