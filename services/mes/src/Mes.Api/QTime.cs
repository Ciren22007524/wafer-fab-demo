using Microsoft.Data.Sqlite;

namespace Mes.Api;

public sealed partial class LotService
{
    public const string QTimeHoldReason = "QTIME_EXPIRED";
    private const string QTimeRefPrefix = "qtime:";
    private readonly int qTimeSeconds;
    private static readonly TimeSpan QTimeWarning = TimeSpan.FromMinutes(1);

    public string? QTimeStatus(Lot lot)
    {
        if (lot.State != LotState.Waiting || lot.QTimeDueAt is not { } due)
            return null;
        if (lot.QTimeReleased)
            return "RELEASED";
        var now = clock.GetUtcNow();
        return string.CompareOrdinal(due, Timestamp(now)) <= 0 ? "EXPIRED"
            : string.CompareOrdinal(due, Timestamp(now.Add(QTimeWarning))) <= 0 ? "DUE_SOON"
            : "OPEN";
    }

    internal async Task WatchQTimeAsync(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        try
        {
            do
            {
                ExpireQTime();
            }
            while (await timer.WaitForNextTickAsync(cancellation));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    internal int ExpireQTime()
    {
        lock (gate)
        {
            using var db = Open();
            var now = Now();
            using var tx = db.BeginTransaction();
            var expired = QueryLots(db, tx, """
                WHERE state = 'WAITING' AND q_time_released = 0 AND q_time_due_at <= $now
                    AND NOT EXISTS (
                        SELECT 1 FROM holds h WHERE h.lot_id = lots.lot_id AND h.ref_id = $prefix || lots.step_index
                            || CASE WHEN lots.rework_count = 0 THEN '' ELSE ':rework:' || lots.rework_count END
                    )
                """, ("$now", now), ("$prefix", QTimeRefPrefix));
            foreach (var lot in expired)
                AddQTimeHold(db, tx, lot, now);
            tx.Commit();
            return expired.Count;
        }
    }

    private static string QTimeRef(Lot lot) => lot.ReworkCount == 0
        ? FormattableString.Invariant($"{QTimeRefPrefix}{lot.StepIndex}")
        : FormattableString.Invariant($"{QTimeRefPrefix}{lot.StepIndex}:rework:{lot.ReworkCount}");

    private void AddQTimeHold(SqliteConnection db, SqliteTransaction tx, Lot lot, string now)
    {
        if (lot.State == LotState.Waiting && !lot.QTimeReleased && lot.QTimeDueAt is { } due
            && string.CompareOrdinal(due, now) <= 0)
            PlaceHold(db, tx, lot.LotId, QTimeHoldReason, "MES", $"Q-time deadline {due} passed", null, QTimeRef(lot));
    }
}
