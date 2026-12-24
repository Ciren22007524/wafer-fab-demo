using System.Net;
using System.Net.Sockets;
using Eap.Contracts;
using Microsoft.Extensions.Options;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Host;

public sealed record EapOptions
{
    public string EquipmentId { get; init; } = EquipmentInfo.EquipmentId;
    public string EquipmentHost { get; init; } = "127.0.0.1";
    public int EquipmentPort { get; init; } = EquipmentInfo.HsmsPort;
    public ushort DeviceId { get; init; } = EquipmentInfo.DeviceId;
    /// <summary>應用層心跳（S1F1）間隔。</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>連續幾次心跳失敗就視為斷線並重連。</summary>
    public int HeartbeatFailureLimit { get; init; } = 3;
    /// <summary>HSMS Linktest 間隔（連線層心跳）。</summary>
    public TimeSpan LinkTestInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>重連等待時間：從 Initial 開始每次加倍，最多 Max。</summary>
    public TimeSpan ReconnectInitial { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReconnectMax { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>單次連線從開始到 HSMS Selected 的上限，逾時視為這次連線失敗。</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>T3：等待回覆的逾時。</summary>
    public TimeSpan T3 { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>RabbitMQ 的 AMQP URL（例如 amqp://eap:…@127.0.0.1:5672/%2Ffab）；有設定就同時發布到 RabbitMQ。</summary>
    public string? Amqp { get; init; }
    /// <summary>指令 HTTP 監聽位址；預設只綁本機（8083 為 SSO 測試頁，故使用 8085）。</summary>
    public string CommandUrl { get; init; } = "http://127.0.0.1:8085";
    /// <summary>晶圓圖 JSON 輸出資料夾（給 defect-inspection）；null 表示不寫檔。</summary>
    public string? WaferMapDirectory { get; init; }
}

/// <summary>EAP 透過 S1F3 讀到的機台狀態。</summary>
public sealed record EquipmentStatus(ControlState ControlState, ProcessState ProcessState, string CurrentPpid,
    float ChuckTemperature, string LotId);

/// <summary>EAP 回覆格式不符或機台拒絕時的例外。</summary>
public sealed class HandshakeException(string message) : Exception(message);

/// <summary>
/// EAP 與單一機台的連線（HSMS Active）。
/// 連上後依序 S1F13 建立通訊 → S1F17 要求 Online → S1F3 讀取全部 SVID → 下載事件報告與啟用警報，
/// 之後定期送 S1F1 心跳，並把機台送來的 S6F11／S5F1 轉成標準事件交給 <see cref="IEventSink"/>。
/// 連線中斷、心跳連續失敗或交握失敗時，丟棄整個 HSMS 連線，依指數退避等待後重建並重新交握。
/// EAP 不做 FDC 判斷，只負責通訊與翻譯。
/// </summary>
public sealed class EquipmentLink(EapOptions options, SecsLog log, IEventSink? sink = null, EventSequencer? sequencer = null,
    TraceCollector? traces = null)
{
    private readonly IEventSink events = sink ?? new LogEventSink(log);
    private readonly EventSequencer sequence = sequencer ?? new EventSequencer();
    public string EquipmentId => options.EquipmentId;
    private EventTranslator Translator => new(EquipmentId, sequence);
    private readonly Lock gate = new();
    private SecsGem? current;
    private TaskCompletionSource<EquipmentStatus> online = NewOnline();

    public EquipmentStatus? Status { get; private set; }
    public int OnlineCount { get; private set; }
    public int ConnectAttempts { get; private set; }
    public bool IsOnline => Status is not null && current is not null;

    /// <summary>每個由機台事件轉成的標準事件發布後觸發（在收訊迴圈上執行，處理者不可阻塞）。</summary>
    public event Action<EapEvent>? EventReceived;

    private static TaskCompletionSource<EquipmentStatus> NewOnline() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>等待下一次（或目前已完成的）交握結果。</summary>
    public Task<EquipmentStatus> WaitOnlineAsync(CancellationToken cancellation = default)
    {
        lock (gate) return online.Task.WaitAsync(cancellation);
    }

    public async Task RunAsync(CancellationToken cancellation)
    {
        var delay = options.ReconnectInitial;
        while (!cancellation.IsCancellationRequested)
        {
            ConnectAttempts++;
            var reached = await ConnectOnceAsync(cancellation);
            if (cancellation.IsCancellationRequested)
                break;
            if (reached)
                delay = options.ReconnectInitial;
            log.Event("eap.reconnect_wait", new() { ["delayMs"] = (int)delay.TotalMilliseconds, ["attempt"] = ConnectAttempts });
            try
            {
                await Task.Delay(delay, cancellation);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.ReconnectMax.Ticks));
        }
    }

    /// <summary>
    /// 把機台位址轉成 IP 字串；secs4net 只接受 IP，Docker Compose 等環境給的是主機名稱（例如 <c>equipment</c>）。
    /// 每次連線前重新解析，機台容器重啟換 IP 時仍連得到。查不到時回傳 null。
    /// </summary>
    public static async Task<string?> ResolveAsync(string host, CancellationToken cancellation = default)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal.ToString();
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellation);
            // 模擬機台只監聽 IPv4，有 IPv4 就優先使用。
            var chosen = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            return chosen?.ToString();
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>建立一次 HSMS 連線並維持到中斷為止；回傳是否曾完成交握（用來重設退避時間）。</summary>
    private async Task<bool> ConnectOnceAsync(CancellationToken cancellation)
    {
        var address = await ResolveAsync(options.EquipmentHost, cancellation);
        if (address is null)
        {
            // 機台容器還沒起來時 DNS 可能暫時查不到，視為這次連線失敗，交給重連退避。
            log.Event("eap.resolve_failed", new() { ["host"] = options.EquipmentHost, ["attempt"] = ConnectAttempts });
            return false;
        }
        var secs = Options.Create(new SecsGemOptions
        {
            DeviceId = options.DeviceId, IsActive = true, IpAddress = address, Port = options.EquipmentPort,
            T3 = (int)options.T3.TotalMilliseconds, LinkTestInterval = (int)options.LinkTestInterval.TotalMilliseconds,
            // 重連時間由本類別控制；函式庫內建的 T5 重試設很長，連線失敗時直接丟棄重建。
            T5 = (int)TimeSpan.FromMinutes(10).TotalMilliseconds,
        });
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // secs4net 連線失敗時只透過 logger 回報錯誤並自行等待 T5，不會改變狀態；
        // 因此在 select 完成前收到的 HSMS 錯誤視為這次連線失敗。
        var attemptLog = new AttemptLogger(log, () => { if (!selected.Task.IsCompleted) lost.TrySetResult(); });
        await using var connection = new HsmsConnection(secs, attemptLog);
        using var gem = new SecsGem(secs, connection, attemptLog);
        connection.ConnectionChanged += (_, state) =>
        {
            log.Event("hsms.state", new() { ["state"] = state.ToString(), ["role"] = "active" });
            if (state == ConnectionState.Selected)
                selected.TrySetResult();
            else if (state == ConnectionState.Retry)
                lost.TrySetResult();
        };
        connection.LinkTestEnabled = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connection.Start(stop.Token);
        var drain = Task.Run(() => DrainPrimaryAsync(gem, stop.Token));
        var reached = false;
        try
        {
            var first = await Task.WhenAny(selected.Task, lost.Task, Task.Delay(options.ConnectTimeout, cancellation));
            cancellation.ThrowIfCancellationRequested();
            if (first != selected.Task)
            {
                log.Event("eap.connect_failed", new() { ["timedOut"] = first != lost.Task, ["attempt"] = ConnectAttempts });
                return false;
            }
            lock (gate) current = gem;
            var status = await HandshakeAsync(cancellation);
            await ConfigureEventsAsync(cancellation);
            if (traces is not null)
                await traces.ConfigureAsync(SendAsync, cancellation);
            reached = true;
            lock (gate)
            {
                Status = status;
                OnlineCount++;
                online.TrySetResult(status);
            }
            log.Event("eap.online", new()
            {
                ["equipmentId"] = EquipmentId, ["controlState"] = status.ControlState.ToString(),
                ["processState"] = status.ProcessState.ToString(), ["ppid"] = status.CurrentPpid,
                ["chuckTemperature"] = status.ChuckTemperature, ["lotId"] = status.LotId, ["onlineCount"] = OnlineCount,
            });
            sequence.Publish(events, () => sequence.Next(EquipmentId, EventKind.Connection, DateTimeOffset.UtcNow) with
            {
                Connected = true, LotId = status.LotId, Ppid = status.CurrentPpid,
                ProcessState = status.ProcessState.ToString().ToUpperInvariant(),
            });
            await HeartbeatAsync(lost.Task, cancellation);
        }
        catch (Exception error) when (error is SecsException or HandshakeException or InvalidOperationException)
        {
            log.Event("eap.link_failed", new() { ["error"] = error.GetType().Name, ["detail"] = error.Message });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                current = null;
                Status = null;
                if (online.Task.IsCompleted)
                    online = NewOnline();
            }
            await stop.CancelAsync();
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            log.Event("eap.offline", new() { ["reachedOnline"] = reached });
            if (reached)
                sequence.Publish(events, () => sequence.Next(EquipmentId, EventKind.Connection, DateTimeOffset.UtcNow) with { Connected = false });
        }
        return reached;
    }

    private async Task<EquipmentStatus> HandshakeAsync(CancellationToken cancellation)
    {
        using (var s1f14 = await SendAsync(new SecsMessage(1, 13, true) { Name = "EstablishCommunicationsRequest", SecsItem = L() }, cancellation))
        {
            var commack = s1f14.SecsItem is { Format: SecsFormat.List, Count: 2 } body ? body[0].FirstValue<byte>() : byte.MaxValue;
            if (commack != CommAck.Accepted)
                throw new HandshakeException($"S1F14 COMMACK={commack}");
        }
        using (var s1f18 = await SendAsync(new SecsMessage(1, 17, true) { Name = "RequestOnLine" }, cancellation))
        {
            var onlack = s1f18.SecsItem is { Format: SecsFormat.Binary, Count: 1 } ack ? ack.FirstValue<byte>() : byte.MaxValue;
            if (onlack is not (OnlineAck.Accepted or OnlineAck.AlreadyOnline))
                throw new HandshakeException($"S1F18 ONLACK={onlack}");
        }
        using var s1f4 = await SendAsync(new SecsMessage(1, 3, true) { Name = "SelectedEquipmentStatusRequest", SecsItem = L() }, cancellation);
        return ParseStatus(s1f4);
    }

    /// <summary>
    /// GEM 動態事件報告：先停用全部事件並刪除舊報告，再定義報告、連結事件、啟用事件與警報。
    /// 每次重連都重做，確保機台端設定與 EAP 一致。
    /// </summary>
    private async Task ConfigureEventsAsync(CancellationToken cancellation)
    {
        foreach (var message in new[]
        {
            EventReports.DisableAllEvents(), EventReports.DeleteAllReports(), EventReports.DefineReports(),
            EventReports.LinkEvents(), EventReports.EnableAllEvents(), EventReports.EnableAllAlarms(),
        })
        {
            var name = SecsLog.Name(message);
            using var reply = await SendAsync(message, cancellation);
            var code = reply.SecsItem is { Format: SecsFormat.Binary, Count: 1 } ack ? ack.FirstValue<byte>() : byte.MaxValue;
            if (code != Ack.Accepted)
                throw new HandshakeException($"{name} rejected with {SecsLog.Name(reply)} code {code}");
        }
        log.Event("eap.events_configured", new()
        {
            ["reports"] = EventReports.Reports.Count, ["events"] = EventReports.Links.Count,
        });
    }

    /// <summary>S1F4 依 <see cref="Svid.All"/> 的順序回傳五個值，格式不符就拒絕。</summary>
    public static EquipmentStatus ParseStatus(SecsMessage s1f4)
    {
        if (s1f4 is not { S: 1, F: 4 } || s1f4.SecsItem is not { Format: SecsFormat.List } list || list.Count != Svid.All.Length)
            throw new HandshakeException("S1F4 must contain the five SVID values");
        Item At(int index, SecsFormat format) => list[index] is { } item && item.Format == format
            ? item : throw new HandshakeException($"S1F4 item {index} must be {format}, got {list[index].Format}");
        var control = At(0, SecsFormat.U1).FirstValue<byte>();
        var process = At(1, SecsFormat.U1).FirstValue<byte>();
        if (!Enum.IsDefined((ControlState)control) || !Enum.IsDefined((ProcessState)process))
            throw new HandshakeException($"S1F4 has unknown state values {control}/{process}");
        return new((ControlState)control, (ProcessState)process, At(2, SecsFormat.ASCII).GetString(),
            At(3, SecsFormat.F4).FirstValue<float>(), At(4, SecsFormat.ASCII).GetString());
    }

    private async Task HeartbeatAsync(Task lost, CancellationToken cancellation)
    {
        var failures = 0;
        while (true)
        {
            if (await Task.WhenAny(Task.Delay(options.HeartbeatInterval, cancellation), lost) == lost)
                return;
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var reply = await SendAsync(new SecsMessage(1, 1, true) { Name = "AreYouThere" }, cancellation);
                failures = 0;
                sequence.Publish(events, () => sequence.Next(EquipmentId, EventKind.Heartbeat, DateTimeOffset.UtcNow));
            }
            catch (SecsException) when (++failures < options.HeartbeatFailureLimit)
            {
            }
            catch (SecsException)
            {
                log.Event("eap.heartbeat_lost", new() { ["failures"] = failures });
                return;
            }
        }
    }

    /// <summary>送出主要訊息並等待回覆；T3 逾時、SxF0 或 S9Fx 會以 <see cref="SecsException"/> 拋出並記錄。</summary>
    public async Task<SecsMessage> SendAsync(SecsMessage message, CancellationToken cancellation = default)
    {
        SecsGem gem;
        lock (gate) gem = current ?? throw new InvalidOperationException("Equipment link is not selected");
        try
        {
            return await gem.SendAsync(message, cancellation) ?? throw new HandshakeException($"{SecsLog.Name(message)} expects a reply");
        }
        catch (SecsException error)
        {
            // T3 逾時時 SecsMessage 是原本送出的訊息；SxF0／S9Fx 時則是機台的回應。
            var t3 = error.Message.StartsWith("T3", StringComparison.OrdinalIgnoreCase);
            log.Event(t3 ? "secs.t3_timeout" : "secs.transaction_failed", new()
            {
                ["sxfy"] = SecsLog.Name(message), ["name"] = message.Name, ["reason"] = error.Message,
                ["reply"] = !t3 && error.SecsMessage is { } reply ? SecsLog.Name(reply) : null,
                ["t3Ms"] = (int)options.T3.TotalMilliseconds,
            });
            throw;
        }
        finally
        {
            message.Dispose();
        }
    }

    /// <summary>機台主動送來的 S6F11 事件與 S5F1 警報：轉成標準事件、回 ACK；其他主要訊息回 SxF0。</summary>
    private async Task DrainPrimaryAsync(SecsGem gem, CancellationToken cancellation)
    {
        try
        {
            await foreach (var wrapper in gem.GetPrimaryMessageAsync(cancellation))
            {
                using var primary = wrapper.PrimaryMessage;
                var receivedAt = DateTimeOffset.UtcNow;
                SecsMessage reply;
                if ((primary.S, primary.F) is (6, 11) or (5, 1))
                {
                    byte ack = Ack.Accepted;
                    try
                    {
                        var translated = sequence.Publish(events, () =>
                            primary.S == 6 ? Translator.FromEventReport(primary, receivedAt) : Translator.FromAlarm(primary, receivedAt));
                        traces?.OnEvent(translated);
                        try { EventReceived?.Invoke(translated); }
                        catch (Exception error) { log.Event("eap.event_handler_failed", new() { ["kind"] = translated.Kind, ["detail"] = error.Message }); }
                    }
                    catch (Exception error) when (error is FormatException or IndexOutOfRangeException or InvalidOperationException)
                    {
                        ack = 1;
                        log.Event("eap.event_rejected", new() { ["sxfy"] = SecsLog.Name(primary), ["detail"] = error.Message });
                    }
                    reply = new SecsMessage(primary.S, (byte)(primary.F + 1), false)
                    {
                        Name = primary.S == 6 ? "EventReportAcknowledge" : "AlarmReportAcknowledge", SecsItem = Item.B(ack),
                    };
                }
                else if ((primary.S, primary.F) is (6, 1) && traces is not null)
                {
                    byte ack = Ack.Accepted;
                    try { traces.OnTrace(primary, receivedAt); }
                    catch (Exception error) when (error is FormatException or IndexOutOfRangeException or InvalidOperationException)
                    {
                        ack = 1;
                        log.Event("eap.trace_message_rejected", new() { ["detail"] = error.Message });
                    }
                    reply = new SecsMessage(6, 2, false) { Name = "TraceDataAcknowledge", SecsItem = Item.B(ack) };
                }
                else
                {
                    log.Event("eap.unhandled_primary", new() { ["sxfy"] = SecsLog.Name(primary), ["systemBytes"] = wrapper.Id });
                    if (!primary.ReplyExpected)
                        continue;
                    reply = new SecsMessage(primary.S, 0, false);
                }
                using (reply)
                    if (primary.ReplyExpected)
                        await wrapper.TryReplyAsync(reply, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }
}

/// <summary>轉送給 <see cref="SecsLog"/>，並把 HSMS 錯誤通知連線監控。</summary>
internal sealed class AttemptLogger(SecsLog inner, Action onError) : ISecsGemLogger
{
    public void MessageIn(SecsMessage msg, int id) => inner.MessageIn(msg, id);
    public void MessageOut(SecsMessage msg, int id) => inner.MessageOut(msg, id);
    public void Debug(string msg) => inner.Debug(msg);
    public void Info(string msg) => inner.Info(msg);
    public void Warning(string msg) => inner.Warning(msg);
    public void Error(string msg) { inner.Error(msg); onError(); }
    public void Error(string msg, Exception ex) { inner.Error(msg, ex); onError(); }
    public void Error(string msg, SecsMessage? message, Exception? ex) { inner.Error(msg, message, ex); onError(); }
}
