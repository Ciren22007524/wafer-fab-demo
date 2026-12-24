using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Eap.Contracts;
using RabbitMQ.Client;

namespace Eap.Host;

/// <summary>
/// 發布到 RabbitMQ（docs/adr/0001-rabbitmq-message-bus.md）：事件送到 topic exchange <c>fab.events</c>，
/// routing key <c>eap.{area}.{equipmentId}</c>；每 5 秒發一筆心跳到 <c>fab.status</c>，routing key <c>eap.{equipmentId}</c>。
/// 用 publisher confirm：broker 確認收下才從佇列移除。broker 斷線期間事件暫存在記憶體佇列（最多 1 萬筆、滿了丟最舊的），
/// 重連後依序補送；EAP 本身當掉時佇列裡的事件會遺失（ADR 的已知限制）。
/// </summary>
public sealed class AmqpEventSink : IEventSink
{
    public const string EventsExchange = "fab.events";
    public const string TraceExchange = "fab.trace";
    public const string StatusExchange = "fab.status";
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly CreateChannelOptions ConfirmedChannel = new(true, true, null, null);

    private readonly ConnectionFactory factory;
    private readonly string equipmentId;
    private readonly string epoch;
    private readonly string userId;
    private readonly SecsLog log;
    private readonly record struct Pending(string Json, string Id, string Kind);
    private readonly string exchange;
    private readonly Channel<Pending> queue = Channel.CreateBounded<Pending>(new BoundedChannelOptions(10_000)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true,
    });
    private readonly CancellationTokenSource stopping = new();
    // 同一個 channel 上的 publish 依序進行（事件與心跳共用）
    private readonly SemaphoreSlim publishing = new(1, 1);
    private readonly Task worker;
    private readonly Task heartbeat;
    private IConnection? connection;
    private IChannel? channel;
    private int disposed;

    /// <param name="exchange">事件用 fab.events；感測訊號另開一個 sink 送 fab.trace，有自己的連線與暫存，不會擠掉事件。只有送事件的那個發心跳。</param>
    public AmqpEventSink(Uri uri, string equipmentId, string epoch, SecsLog log, string area = EquipmentInfo.Area,
        string exchange = EventsExchange)
    {
        this.exchange = exchange;
        (this.equipmentId, this.epoch, this.log) = (equipmentId, epoch, log);
        RoutingKey = $"eap.{area}.{equipmentId}";
        StatusKey = $"eap.{equipmentId}";
        userId = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
        // 自己處理重連，不用 client 的自動復原：斷線期間 publish 會丟例外，由下面的迴圈重試同一筆
        factory = new ConnectionFactory { Uri = uri, ClientProvidedName = $"eap-{equipmentId}-{exchange}", AutomaticRecoveryEnabled = false };
        worker = Task.Run(() => RunAsync(stopping.Token));
        heartbeat = exchange == EventsExchange ? Task.Run(() => HeartbeatAsync(stopping.Token)) : Task.CompletedTask;
    }

    public string RoutingKey { get; }
    public string StatusKey { get; }
    public bool Connected => channel is { IsOpen: true };

    public void Publish(EapEvent value) => Enqueue(new(value.ToJson(), value.EventId, value.Kind));

    public void Publish(TraceMessage value) => Enqueue(new(value.ToJson(), value.TraceId, value.Kind));

    private void Enqueue(Pending value)
    {
        if (!queue.Writer.TryWrite(value))
            log.Event("amqp.queue_full", new() { ["exchange"] = exchange, ["id"] = value.Id });
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        Pending? pending = null;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await EnsureChannelAsync(cancellation);
                delay = TimeSpan.FromSeconds(1);
                pending ??= await queue.Reader.ReadAsync(cancellation);
                await PublishAsync(exchange, RoutingKey, pending.Value.Json, pending.Value.Id, pending.Value.Kind, cancellation);
                pending = null;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (ChannelClosedException)
            {
                // 關閉時佇列已送完（包含先前取出的事件）。
                break;
            }
            catch (Exception error)
            {
                log.Event("amqp.publish_failed", new() { ["error"] = error.GetType().Name, ["detail"] = error.Message, ["retryMs"] = (int)delay.TotalMilliseconds });
                await ResetAsync();
                try { await Task.Delay(delay, cancellation); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(10).Ticks));
            }
        }
    }

    private async Task HeartbeatAsync(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        do
        {
            if (!Connected)
                continue;
            try
            {
                await PublishAsync(StatusExchange, StatusKey, Status("ONLINE"), null, "HEARTBEAT", cancellation);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 連線問題由事件迴圈處理與記錄
            }
        }
        while (await WaitAsync(timer, cancellation));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellation)
    {
        try { return await timer.WaitForNextTickAsync(cancellation); }
        catch (OperationCanceledException) { return false; }
    }

    private string Status(string state) => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["service"] = "eap", ["equipmentId"] = equipmentId, ["epoch"] = epoch, ["state"] = state,
        ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    });

    private async Task EnsureChannelAsync(CancellationToken cancellation)
    {
        if (channel is { IsOpen: true })
            return;
        await publishing.WaitAsync(cancellation);
        try
        {
            if (channel is { IsOpen: true })
                return;
            await ResetCoreAsync();
            connection = await factory.CreateConnectionAsync(cancellation);
            channel = await connection.CreateChannelAsync(ConfirmedChannel, cancellation);
            log.Event("amqp.connected", new() { ["broker"] = $"{factory.HostName}:{factory.Port}{factory.VirtualHost}", ["routingKey"] = RoutingKey });
        }
        finally
        {
            publishing.Release();
        }
    }

    /// <summary>送出並等 broker 確認；被拒（nack）或連線中斷時丟例外。</summary>
    private async Task PublishAsync(string exchange, string routingKey, string payload, string? messageId, string type, CancellationToken cancellation)
    {
        var properties = new BasicProperties
        {
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            MessageId = messageId,
            Type = type,
            UserId = userId,
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?> { ["x-schema-version"] = 1 },
        };
        await publishing.WaitAsync(cancellation);
        try
        {
            var current = channel ?? throw new InvalidOperationException("AMQP channel is not open");
            await current.BasicPublishAsync(exchange, routingKey, false, properties, Encoding.UTF8.GetBytes(payload), cancellation);
        }
        finally
        {
            publishing.Release();
        }
    }

    private async Task ResetAsync()
    {
        await publishing.WaitAsync();
        try { await ResetCoreAsync(); }
        finally { publishing.Release(); }
    }

    private async Task ResetCoreAsync()
    {
        var (oldChannel, oldConnection) = (channel, connection);
        (channel, connection) = (null, null);
        try
        {
            if (oldChannel is { IsOpen: true })
                await oldChannel.CloseAsync(CancellationToken.None);
        }
        catch (Exception) { /* 已經斷了 */ }
        try
        {
            if (oldConnection is { IsOpen: true })
                await oldConnection.CloseAsync(CancellationToken.None);
        }
        catch (Exception) { /* 已經斷了 */ }
        oldChannel?.Dispose();
        oldConnection?.Dispose();
    }

    /// <summary>正常結束：送完佇列中的事件（broker 連不上時最多等 3 秒），發布 OFFLINE 心跳後斷線。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;
        queue.Writer.TryComplete();
        try
        {
            await worker.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            log.Event("amqp.drain_timeout", new() { ["remaining"] = queue.Reader.Count });
        }
        await stopping.CancelAsync();
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (Connected && exchange == EventsExchange)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await PublishAsync(StatusExchange, StatusKey, Status("OFFLINE"), null, "HEARTBEAT", timeout.Token);
            }
            catch (Exception error)
            {
                log.Event("amqp.offline_failed", new() { ["error"] = error.GetType().Name });
            }
        }
        await ResetAsync();
        stopping.Dispose();
        publishing.Dispose();
    }
}

/// <summary>同時發布到多個去處。</summary>
public sealed class CompositeEventSink(IReadOnlyList<IEventSink> sinks) : IEventSink
{
    public IReadOnlyList<IEventSink> Sinks => sinks;

    public void Publish(EapEvent value)
    {
        foreach (var sink in sinks)
            sink.Publish(value);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sink in sinks)
            await sink.DisposeAsync();
    }
}
