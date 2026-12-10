using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Mes.Api;

/// <summary>RabbitMQ 收到的一筆：<see cref="UserId"/> 是 broker 驗證過的寄件帳號（沒帶就是 null）。</summary>
public sealed record AmqpMessage(string RoutingKey, string Body, string? UserId, string? MessageId);

/// <summary>
/// 收 MES 在 RabbitMQ 上的一個 queue（docs/adr/0001-rabbitmq-message-bus.md）：<c>mes.eap-events</c>（EAP 事件，<see cref="ForEapEvents"/>）
/// 與 <c>mes.lot-signals</c>（批次訊號，<see cref="ForLotSignals"/>）。兩個都是 single active consumer 的 quorum queue，broker 替 MES 保留停機期間的訊息。
/// <paramref name="handle"/> 正常回傳（資料庫交易已提交或訊息被略過）就 ack；丟出例外時等一下再 nack 重送，第 <see cref="MaxAttempts"/> 次失敗不重送，
/// 由 queue 的 dead-letter 設定送進 <c>{queue}.dead</c>（RabbitMQ 4 的 nack 重送不算進 x-delivery-limit，所以自己數）。
/// <paramref name="handle"/> 回傳 true 表示真的套用了（計入 <see cref="Applied"/>）。
/// </summary>
public sealed class AmqpConsumer(Uri uri, string queue, Func<AmqpMessage, bool> handle, Action<string, Dictionary<string, object?>> log)
{
    public const int MaxAttempts = 5;
    public const string EapEventsQueue = "mes.eap-events";
    public const string LotSignalsQueue = "mes.lot-signals";
    private IChannel? channel;
    private long applied;

    public bool Connected => channel is { IsOpen: true };
    public long Applied => Interlocked.Read(ref applied);

    public async Task RunAsync(CancellationToken cancellation)
    {
        // 自己處理重連，不用 client 的自動復原：斷線後重新建立 channel 與 consumer
        var factory = new ConnectionFactory { Uri = uri, ClientProvidedName = $"mes-{queue}", AutomaticRecoveryEnabled = false };
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellation.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? current = null;
            try
            {
                connection = await factory.CreateConnectionAsync(cancellation);
                current = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, null, null), cancellation);
                await current.QueueDeclarePassiveAsync(queue, cancellation);
                await current.BasicQosAsync(0, 10, false, cancellation);
                var consumer = new AsyncEventingBasicConsumer(current);
                var owner = current;
                consumer.ReceivedAsync += (_, delivery) => OnMessageAsync(owner, delivery);
                await current.BasicConsumeAsync(queue, false, consumer, cancellation);
                channel = current;
                log("mes.amqp_connected", new() { ["broker"] = $"{factory.HostName}:{factory.Port}{factory.VirtualHost}", ["queue"] = queue });
                delay = TimeSpan.FromSeconds(1);
                while (!cancellation.IsCancellationRequested && current.IsOpen && connection.IsOpen)
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation);
                if (!cancellation.IsCancellationRequested)
                    log("mes.amqp_disconnected", new() { ["queue"] = queue });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                log("mes.amqp_retry", new() { ["queue"] = queue, ["error"] = error.GetType().Name, ["detail"] = error.Message, ["retryMs"] = (int)delay.TotalMilliseconds });
            }
            finally
            {
                channel = null;
                await CloseAsync(current, connection);
            }
            try { await Task.Delay(delay, cancellation); } catch (OperationCanceledException) { break; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
        }
    }

    private async Task OnMessageAsync(IChannel owner, BasicDeliverEventArgs delivery)
    {
        var message = new AmqpMessage(delivery.RoutingKey, Encoding.UTF8.GetString(delivery.Body.Span),
            delivery.BasicProperties.UserId, delivery.BasicProperties.MessageId);
        try
        {
            if (handle(message))
                Interlocked.Increment(ref applied);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var attempt = Attempts(delivery.BasicProperties.Headers) + 1;
            var requeue = attempt < MaxAttempts;
            log("mes.intake_failed", new()
            {
                ["queue"] = queue, ["routingKey"] = delivery.RoutingKey, ["error"] = error.GetType().Name, ["detail"] = error.Message,
                ["attempt"] = attempt, ["deadLetter"] = !requeue,
            });
            try
            {
                if (requeue)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(200 * Math.Pow(2, attempt - 1), 5000)));
                await owner.BasicNackAsync(delivery.DeliveryTag, false, requeue, CancellationToken.None);
            }
            catch (Exception nackError)
            {
                // channel 斷了：沒 ack 的訊息 broker 會重送
                log("mes.amqp_nack_failed", new() { ["error"] = nackError.GetType().Name });
            }
            return;
        }
        try
        {
            await owner.BasicAckAsync(delivery.DeliveryTag, false, CancellationToken.None);
        }
        catch (Exception ackError)
        {
            // 已經套用、ack 沒送到：broker 會重送，靠 eventId 去重
            log("mes.amqp_ack_failed", new() { ["error"] = ackError.GetType().Name });
        }
    }

    /// <summary>EAP 事件：routing key 換成 MQTT topic 後交給 <see cref="EventIntake.Apply"/>（套用邏輯、以 eventId 去重都和 MQTT 相同）。</summary>
    public static Func<AmqpMessage, bool> ForEapEvents(EventIntake intake, Action<string, Dictionary<string, object?>> log) => message =>
    {
        if (TopicFor(message.RoutingKey) is { } topic)
            return intake.Apply(topic, message.Body);
        log("mes.amqp_unexpected", new() { ["routingKey"] = message.RoutingKey });
        return false;
    };

    /// <summary>批次訊號：寄件者是 broker 驗證過的 user_id（RabbitMQ 的 topic 權限另外限制每個帳號只能用自己的 routing key）。</summary>
    public static Func<AmqpMessage, bool> ForLotSignals(LotSignalIntake signals) => message => signals.Apply(message.UserId, message.Body);

    /// <summary>routing key <c>eap.{area}.{equipmentId}</c> → 對應的 MQTT topic <c>fab/{area}/{equipmentId}/events</c>（沿用 EventIntake 的判斷）。</summary>
    internal static string? TopicFor(string routingKey)
    {
        var parts = routingKey.Split('.');
        return parts is ["eap", { Length: > 0 } area, { Length: > 0 } equipmentId] ? $"fab/{area}/{equipmentId}/events" : null;
    }

    /// <summary>之前已經被取走幾次：RabbitMQ 4 的 quorum queue 記在 x-acquired-count（nack 重送）與 x-delivery-count（消費者斷線）。</summary>
    internal static long Attempts(IDictionary<string, object?>? headers)
    {
        long Count(string name) => headers is not null && headers.TryGetValue(name, out var value) ? value switch
        {
            long number => number,
            int number => number,
            short number => number,
            byte number => number,
            ulong number => (long)number,
            uint number => number,
            _ => 0,
        } : 0;
        return Math.Max(Count("x-acquired-count"), Count("x-delivery-count"));
    }

    private static async Task CloseAsync(IChannel? current, IConnection? connection)
    {
        try
        {
            if (current is { IsOpen: true })
                await current.CloseAsync(CancellationToken.None);
        }
        catch (Exception) { /* 已經斷了 */ }
        try
        {
            if (connection is { IsOpen: true })
                await connection.CloseAsync(CancellationToken.None);
        }
        catch (Exception) { /* 已經斷了 */ }
        current?.Dispose();
        connection?.Dispose();
    }
}
