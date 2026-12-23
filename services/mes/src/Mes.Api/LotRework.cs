namespace Mes.Api;

public sealed record ReworkLotRequest(string? Operation, string? Operator, string? Reason, Guid? RequestId,
    int? ExpectedStepIndex, int? ExpectedReworkCount);

public sealed partial class LotService
{
    private const string ReworkAction = "REWORK";

    public Lot ReworkLot(string lotId, ReworkLotRequest request)
    {
        var actor = request.Operator?.Trim() ?? "";
        var reason = request.Reason?.Trim() ?? "";
        if (!IdPattern().IsMatch(actor) || reason.Length is < 1 or > 1000
            || request.RequestId is null || request.RequestId == Guid.Empty
            || request.ExpectedStepIndex is null or < 1 || request.ExpectedReworkCount is null or < 0 or int.MaxValue)
            throw new MesException(400, "invalid_rework", "provide an operator, reason, request UUID, and current step and rework count");

        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var lot = QueryLots(db, tx, "WHERE lot_id = $id", ("$id", lotId)).FirstOrDefault() ?? throw UnknownLot(lotId);
            var target = lot.Route.Steps.ToList().FindIndex(step => step.Operation == request.Operation);
            var previous = request.ExpectedStepIndex.Value;
            if (target < 0 || target >= previous || previous > lot.Route.Steps.Count)
                throw new MesException(400, "invalid_rework_operation", "choose a previously completed operation on the lot route");
            if (lot.IsQualification)
                throw new MesException(409, "qualification_rework_forbidden", "plan a new verification lot for another qualification attempt");
            var from = previous == lot.Route.Steps.Count ? LotState.Completed : lot.Route.Steps[previous].Operation;
            var count = checked(request.ExpectedReworkCount.Value + 1);
            var detail = FormattableString.Invariant($"#{count} {from} → {request.Operation} by {actor}: {reason}");
            var reference = request.RequestId.Value.ToString("D");
            using var prior = Command(db, tx, """
                SELECT detail FROM history WHERE lot_id = $id AND action = $action AND ref_id = $ref
                """, ("$id", lotId), ("$action", ReworkAction), ("$ref", reference));
            if (prior.ExecuteScalar() is string recorded)
            {
                if (recorded != detail)
                    throw new MesException(409, "rework_request_conflict", "requestId is already used for a different rework");
                return lot;
            }
            if (lot.StepIndex != previous || lot.ReworkCount != request.ExpectedReworkCount)
                throw new MesException(409, "rework_state_changed", "refresh the lot before submitting rework");
            if (lot.State == LotState.Running || lot.SelectedEquipmentId is not null)
                throw new MesException(409, "rework_lot_busy", "wait until the lot has completed or cleared its start reservation");
            if (QueryLots(db, tx, "WHERE lot_id <> $id AND carrier_id = $carrier AND state <> 'COMPLETED'",
                    ("$id", lotId), ("$carrier", lot.CarrierId)).Any())
                throw new MesException(409, "carrier_in_use", "the carrier has been assigned to another active lot");

            var pending = QueryOutbox(db, tx, "WHERE lot_id = $id AND status = $pending",
                ("$id", lotId), ("$pending", OutboxStatus.Pending));
            if (pending.Any(item => item.Command != OutboxCommand.Register))
                throw new MesException(409, "rework_commands_pending", "wait for the lot's outstanding equipment control commands");
            Execute(db, tx, """
                UPDATE outbox SET status = $done, completed_at = $now, last_error = NULL
                WHERE lot_id = $id AND status = $pending AND command = $register
                """, ("$id", lotId), ("$done", OutboxStatus.Done), ("$now", Now()),
                ("$pending", OutboxStatus.Pending), ("$register", OutboxCommand.Register));

            var now = clock.GetUtcNow();
            AddQTimeHold(db, tx, lot, Timestamp(now));
            var due = target > 0 && qTimeSeconds > 0 ? Timestamp(now.AddSeconds(qTimeSeconds)) : null;
            lot = UpdateLot(db, tx, lot, lot with
            {
                StepIndex = target, State = LotState.Waiting, PauseRequested = false, WaitingSince = Timestamp(now),
                QTimeDueAt = due, QTimeReleased = false, ReworkCount = count,
            });
            AddHistory(db, tx, lot, ReworkAction, "API", detail, reference, ppid: lot.Step!.Ppid);
            if (due is not null)
                AddHistory(db, tx, lot, "QTIME_WINDOW", "MES", $"rework operation must start before {due}");
            Enqueue(db, tx, lot, OutboxCommand.Register, RegisterPayload(lot));
            tx.Commit();
            Notify();
            return lot;
        }
    }
}
