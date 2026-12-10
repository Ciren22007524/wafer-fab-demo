namespace Mes.Api;

/// <summary>
/// 把 outbox 裡的指令依序送給 EAP。
/// 成功（或機台回「已經是這個狀態」）標成 DONE；EAP 或機台暫時連不上時退避重送（1 秒起、每次加倍、最多 60 秒）；
/// EAP 明確拒絕（例如批次已經不在加工）標成 FAILED 並記在履歷，不再重送。
/// 同一個批次前一筆沒完成前不送下一筆，所以 PAUSE 一定比之後的 RESUME 先送。
/// </summary>
public sealed class OutboxDispatcher(LotService lots, IEapCommands eap, Action<string, Dictionary<string, object?>>? log = null)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim wake = new(0);

    public static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, Math.Min(attempts, 10))));

    public async Task RunAsync(CancellationToken cancellation)
    {
        lots.OutboxChanged += Signal;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await DispatchDueAsync(cancellation);
                try
                {
                    await wake.WaitAsync(PollInterval, cancellation);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            lots.OutboxChanged -= Signal;
        }
    }

    private void Signal()
    {
        if (wake.CurrentCount == 0)
            wake.Release();
    }

    /// <summary>送出目前所有到期的指令；回傳送出的筆數（測試用）。</summary>
    public async Task<int> DispatchDueAsync(CancellationToken cancellation)
    {
        var sent = 0;
        // 一筆完成後同一批次的下一筆可能也到期了（例如 PAUSE 之後的 RESUME），所以重複到沒有可送的為止。
        for (var due = lots.DueOutbox(); due.Count > 0 && !cancellation.IsCancellationRequested; due = lots.DueOutbox())
        {
            var progressed = false;
            foreach (var item in due)
            {
                var commandId = FormattableString.Invariant($"mes-outbox-{item.Id}");
                var reply = item.Command == OutboxCommand.Register
                    ? await eap.RegisterAsync(item.Payload!, cancellation, commandId, item.EquipmentId)
                    : await eap.CommandAsync(item.Command, item.LotId, cancellation, commandId, item.EquipmentId);
                sent++;
                if (reply.Ok || reply.AlreadyDone)
                {
                    lots.CompleteOutbox(item.Id, OutboxStatus.Done, reply.ToString());
                    progressed = true;
                }
                else if (reply.Transient)
                    lots.RetryOutbox(item.Id, reply.ToString(), Backoff(item.Attempts));
                else
                {
                    lots.CompleteOutbox(item.Id, OutboxStatus.Failed, reply.ToString());
                    progressed = true;
                }
                log?.Invoke("mes.outbox", new()
                {
                    ["id"] = item.Id, ["lotId"] = item.LotId, ["command"] = item.Command, ["attempt"] = item.Attempts + 1,
                    ["status"] = reply.Status, ["result"] = reply.ToString(),
                });
            }
            if (!progressed)
                break;
        }
        return sent;
    }
}
