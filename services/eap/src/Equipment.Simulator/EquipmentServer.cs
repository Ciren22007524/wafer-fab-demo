using System.Text.Json;
using Eap.Contracts;
using Microsoft.Extensions.Options;
using Secs4Net;

namespace Equipment.Simulator;

/// <summary>
/// HSMS Passive 端：在指定位址等待 EAP 連線，把收到的主要訊息交給 <see cref="EquipmentHandler"/>，
/// 並每個 tick 推進 <see cref="EquipmentProcess"/>，送出產生的 S6F11／S5F1。
/// HSMS 中斷期間產生的事件先暫存（spool），EAP 重新啟用事件後依序補送。
/// </summary>
public sealed class EquipmentServer : IAsyncDisposable
{
    private const int SpoolLimit = 500;
    private readonly SecsLog log;
    private readonly IOptions<SecsGemOptions> options;
    private readonly EquipmentHandler handler;
    private readonly CancellationTokenSource stopping = new();
    private readonly TimeSpan tick;
    private readonly bool autoRun;
    private readonly Lock sessionGate = new();
    private readonly Queue<SecsMessage> spool = new();
    private readonly SemaphoreSlim sending = new(1, 1);
    private Session? session;
    private Task? ticking;
    private int autoLots;
    private int disposed;
    private DateTimeOffset reconnectAt;

    /// <summary>一次 HSMS 監聽：連線物件與訊息處理迴圈，斷線注入時整組丟棄重建。</summary>
    public string EquipmentId { get; }

    private sealed class Session(HsmsConnection connection, SecsGem gem, CancellationTokenSource stop)
    {
        public HsmsConnection Connection { get; } = connection;
        public SecsGem Gem { get; } = gem;
        public CancellationTokenSource Stop { get; } = stop;
        public Task Messages { get; set; } = Task.CompletedTask;
    }

    /// <param name="tick">機台動作週期，預設 2 秒。</param>
    /// <param name="autoRun">展示用：EAP 完成事件設定後自動開始一批，完成後再開下一批。</param>
    public EquipmentServer(int port, SecsLog log, string bindAddress = "0.0.0.0", EquipmentState? state = null,
        TimeSpan? tick = null, bool autoRun = false, string equipmentId = EquipmentInfo.EquipmentId)
    {
        EquipmentId = equipmentId;
        this.log = log;
        this.tick = tick ?? TimeSpan.FromSeconds(2);
        this.autoRun = autoRun;
        options = Options.Create(new SecsGemOptions
        {
            DeviceId = EquipmentInfo.DeviceId, IsActive = false, IpAddress = bindAddress, Port = port,
        });
        handler = new EquipmentHandler(state ?? new EquipmentState());
        Process = new EquipmentProcess(handler, Now);
    }

    public EquipmentState State => handler.State;
    public EquipmentProcess Process { get; }
    public ConnectionState ConnectionState { get { lock (sessionGate) return session?.Connection.State ?? ConnectionState.Retry; } }
    public int SpooledCount { get { lock (spool) return spool.Count; } }

    public void Start()
    {
        log.Event("equipment.start", new() { ["equipmentId"] = EquipmentId, ["port"] = options.Value.Port });
        OpenSession();
        ticking = Task.Run(() => TickAsync(stopping.Token));
    }

    private void OpenSession()
    {
        var connection = new HsmsConnection(options, log);
        var gem = new SecsGem(options, connection, log);
        var created = new Session(connection, gem, CancellationTokenSource.CreateLinkedTokenSource(stopping.Token));
        connection.ConnectionChanged += (_, value) =>
        {
            // 連線中斷就回到「未建立通訊」，EAP 重連後必須重新送 S1F13。
            if (value != ConnectionState.Selected)
                lock (State.Sync)
                    State.Communicating = false;
            log.Event("hsms.state", new() { ["state"] = value.ToString(), ["role"] = "passive" });
        };
        connection.Start(created.Stop.Token);
        created.Messages = Task.Run(() => HandleMessagesAsync(created, created.Stop.Token));
        lock (sessionGate)
            session = created;
    }

    private async Task CloseSessionAsync()
    {
        Session? closing;
        lock (sessionGate)
            (closing, session) = (session, null);
        if (closing is null)
            return;
        lock (State.Sync)
            State.Communicating = false;
        await closing.Stop.CancelAsync();
        await closing.Messages.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        closing.Gem.Dispose();
        await closing.Connection.DisposeAsync();
        closing.Stop.Dispose();
    }

    /// <summary>展示故障 disconnect：主動斷開 HSMS 並在指定秒數內不接受連線。</summary>
    public async Task DisconnectForAsync(TimeSpan duration)
    {
        log.Event("equipment.disconnect", new() { ["seconds"] = duration.TotalSeconds });
        reconnectAt = DateTimeOffset.UtcNow + duration;
        await CloseSessionAsync();
    }

    /// <summary>開始一批並立即送出 ProcessStarted 等事件（測試與 --auto-run 使用；正式流程由 S2F41 START 觸發）。</summary>
    public Task StartLotAsync(string lotId, string ppid, IReadOnlyList<string>? waferIds = null) =>
        SendAllAsync(Process.StartLot(lotId, ppid, Now(), waferIds), stopping.Token);

    /// <summary>展示用：模擬 AMHS 把 FOUP 放上 load port（occupiedSlots 為有晶圓的 slot）。load port 不是 READY_TO_LOAD 時拋出例外。</summary>
    public Task PlaceCarrierAsync(string carrierId, IEnumerable<int> occupiedSlots) =>
        SendAllAsync(Process.PlaceCarrier(carrierId, occupiedSlots), stopping.Token);

    /// <summary>展示用：模擬 AMHS 取走 FOUP。load port 不是 READY_TO_UNLOAD 時拋出例外。</summary>
    public Task RemoveCarrierAsync() => SendAllAsync(Process.RemoveCarrier(), stopping.Token);

    public async Task<bool> ReportMaintenanceAsync(MaintenanceReport report)
    {
        SecsMessage? message;
        lock (State.Sync)
        {
            // 把原始 UTF-8 JSON 放在 SECS Binary，保留維修說明中的中文。
            if (!State.Links.TryGetValue(Ceid.MaintenanceRecorded, out var reportIds)
                || !reportIds.Any(id => State.Reports.TryGetValue(id, out var variables) && variables.Contains(Dvid.MaintenanceRecord)))
                return false;
            var data = Item.B(JsonSerializer.SerializeToUtf8Bytes(report, EapEvent.Json));
            message = handler.EventReport(Ceid.MaintenanceRecorded, new Dictionary<uint, Item> { [Dvid.MaintenanceRecord] = data });
            if (message is null)
                data.Dispose();
        }
        if (message is null)
            return false;
        await SendAllAsync([message], stopping.Token);
        return true;
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private async Task HandleMessagesAsync(Session current, CancellationToken cancellation)
    {
        try
        {
            await foreach (var wrapper in current.Gem.GetPrimaryMessageAsync(cancellation))
            {
                using var primary = wrapper.PrimaryMessage;
                HandlerResult result;
                bool eventsEnabled;
                lock (State.Sync)
                {
                    result = handler.Handle(primary, wrapper.Id, EquipmentInfo.DeviceId);
                    eventsEnabled = State.EnabledEvents.Count > 0;
                }
                log.Event("equipment.handled", new() { ["sxfy"] = SecsLog.Name(primary), ["systemBytes"] = wrapper.Id, ["outcome"] = result.Outcome });
                if (result.Reply is { } reply)
                    using (reply)
                        await wrapper.TryReplyAsync(reply, cancellation);
                if (result.S9 is { } s9)
                    using (s9)
                        await current.Gem.SendAsync(s9, cancellation);
                if (result.After is { Count: > 0 } after)
                    await SendAllAsync(after, cancellation);
                // EAP 重新啟用事件後補送斷線期間暫存的事件。
                if (primary is { S: 2, F: 37 } && eventsEnabled)
                    _ = Task.Run(() => FlushSpoolAsync(cancellation), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task TickAsync(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(tick);
        var idleTicks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                bool closed;
                lock (sessionGate)
                    closed = session is null;
                if (closed && DateTimeOffset.UtcNow >= reconnectAt)
                {
                    log.Event("equipment.accepting");
                    OpenSession();
                }
                await SendAllAsync(Process.Tick(Now()), cancellation);
                bool ready;
                lock (State.Sync)
                    ready = State.Communicating && State.EnabledEvents.Count > 0 && State.LoadPort.Carrier is null;
                if (!autoRun || Process.Run is not null || !ready)
                {
                    idleTicks = 0;
                    continue;
                }
                if (++idleTicks >= 2)
                {
                    idleTicks = 0;
                    // 展示用：一整個 FOUP（25 片）。
                    var lotId = $"SIM-AUTO-{++autoLots:0000}";
                    await StartLotAsync(lotId, "ET-DEMO-A",
                        Enumerable.Range(1, EtchRun.FoupSlots).Select(n => $"{lotId}-{n:00}").ToArray());
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    /// <summary>依序送出並等待 S6F12／S5F2；未建立通訊時改放進 spool。</summary>
    private async Task SendAllAsync(List<SecsMessage> pending, CancellationToken cancellation)
    {
        if (pending.Count == 0)
            return;
        await sending.WaitAsync(cancellation);
        try
        {
            foreach (var message in pending)
                await SendOrSpoolAsync(message, cancellation);
        }
        finally
        {
            sending.Release();
        }
    }

    private async Task FlushSpoolAsync(CancellationToken cancellation)
    {
        await sending.WaitAsync(cancellation);
        try
        {
            var count = 0;
            while (true)
            {
                SecsMessage? next;
                lock (spool)
                    if (!spool.TryDequeue(out next))
                        break;
                if (!await SendOrSpoolAsync(next, cancellation, requeue: true))
                    break;
                count++;
            }
            if (count > 0)
                log.Event("equipment.spool_flushed", new() { ["count"] = count });
        }
        finally
        {
            sending.Release();
        }
    }

    /// <summary>回傳是否已送出；未送出時訊息已放回 spool。</summary>
    private async Task<bool> SendOrSpoolAsync(SecsMessage message, CancellationToken cancellation, bool requeue = false)
    {
        SecsGem? gem;
        lock (sessionGate)
            gem = session is { Connection.State: ConnectionState.Selected } current ? current.Gem : null;
        bool communicating;
        lock (State.Sync)
            communicating = State.Communicating && State.EnabledEvents.Count > 0;
        // trace 是即時資料，斷線時不暫存（會把事件擠出 spool）；FDC 會看到缺點並標成無法判斷。
        if (message is { S: 6, F: 1 } && (gem is null || !communicating))
        {
            log.Event("equipment.trace_dropped", new() { ["name"] = message.Name });
            message.Dispose();
            return true;
        }
        if (gem is null || !communicating || (!requeue && SpooledCount > 0))
        {
            Spool(message, requeue);
            return false;
        }
        try
        {
            using var ack = await gem.SendAsync(message, cancellation);
            var code = ack?.SecsItem?.FirstValue<byte>();
            if (code != Ack.Accepted)
                log.Event("equipment.event_nak", new() { ["sxfy"] = SecsLog.Name(message), ["ack"] = code });
            message.Dispose();
            return true;
        }
        catch (SecsException error)
        {
            log.Event("equipment.event_failed", new() { ["sxfy"] = SecsLog.Name(message), ["reason"] = error.Message });
            if (message is { S: 6, F: 1 })
                return true;
            Spool(message, requeue);
            return false;
        }
    }

    private void Spool(SecsMessage message, bool front)
    {
        lock (spool)
        {
            if (front)
            {
                // 放回最前面，維持事件順序。
                var rest = spool.ToArray();
                spool.Clear();
                spool.Enqueue(message);
                foreach (var item in rest)
                    spool.Enqueue(item);
            }
            else
            {
                spool.Enqueue(message);
            }
            while (spool.Count > SpoolLimit)
                spool.Dequeue().Dispose();
        }
        if (!front)
            log.Event("equipment.event_spooled", new() { ["sxfy"] = SecsLog.Name(message), ["spooled"] = SpooledCount });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;
        await stopping.CancelAsync();
        if (ticking is not null)
            await ticking.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await CloseSessionAsync();
        stopping.Dispose();
        lock (spool)
            while (spool.TryDequeue(out var message))
                message.Dispose();
        log.Event("equipment.stop");
    }
}
