using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;

namespace Mes.Api;

/// <summary>
/// 從 MQTT 收 EAP 事件（fab/+/+/events）交給 <see cref="LotService"/>；給了 <paramref name="signals"/> 時也收過渡用的批次訊號
/// （<see cref="LotSignalIntake.MqttTopic"/>）。只在沒有 RabbitMQ 時使用（一鍵啟動 --rabbitmq off）；
/// 有 RabbitMQ 時 EAP 事件與批次訊號都從 RabbitMQ 收（<see cref="AmqpConsumer"/>，ADR 0001 階段 2、3），階段 5 移除 MQTT。
/// 固定的 client id、clean session = false、QoS 1：MES 停機期間 broker 替它保留事件，重連後補收。
/// 處理成功才回 PUBACK；處理失敗（例如資料庫錯誤）不回，主動斷線，重連後 broker 會重送。
/// 重送不會重複套用：LotService 以 eventId／signalId 去重。
/// </summary>
public sealed class EventIntake(LotService lots, string host, int port, Action<string, Dictionary<string, object?>> log, string clientId = "mes",
    LotSignalIntake? signals = null)
{
    public const string EventsTopic = "fab/+/+/events";
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();

    public bool Connected => client.IsConnected;
    public long Applied { get; private set; }

    public async Task RunAsync(CancellationToken cancellation)
    {
        client.ApplicationMessageReceivedAsync += OnMessageAsync;
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (!client.IsConnected)
                {
                    var options = new MqttClientOptionsBuilder()
                        .WithTcpServer(host, port).WithClientId(clientId).WithCleanSession(false)
                        .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
                        .WithTimeout(TimeSpan.FromSeconds(10)).Build();
                    var result = await client.ConnectAsync(options, cancellation);
                    // 沿用 broker 上的 session 時訂閱還在；重新訂閱也無害。
                    var subscription = new MqttClientSubscribeOptionsBuilder()
                        .WithTopicFilter(EventsTopic, MqttQualityOfServiceLevel.AtLeastOnce);
                    if (signals is not null)
                        subscription = subscription.WithTopicFilter(LotSignalIntake.MqttTopic, MqttQualityOfServiceLevel.AtLeastOnce);
                    await client.SubscribeAsync(subscription.Build(), cancellation);
                    log("mes.mqtt_connected", new() { ["broker"] = $"{host}:{port}", ["sessionPresent"] = result.IsSessionPresent });
                    delay = TimeSpan.FromSeconds(1);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                log("mes.mqtt_retry", new() { ["error"] = error.GetType().Name, ["detail"] = error.Message, ["retryMs"] = (int)delay.TotalMilliseconds });
                try { await Task.Delay(delay, cancellation); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
            }
        }
        if (client.IsConnected)
            await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        e.AutoAcknowledge = false;
        try
        {
            if (Apply(e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString()))
                Applied++;
            await e.AcknowledgeAsync(CancellationToken.None);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            log("mes.intake_failed", new() { ["topic"] = e.ApplicationMessage.Topic, ["error"] = error.GetType().Name, ["detail"] = error.Message });
            // 不回 PUBACK；斷線讓 broker 在重連後重送。
            _ = client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
        }
    }

    /// <summary>解析一則訊息並套用；格式不對的訊息記錄後略過（重送也一樣是錯的）。</summary>
    public bool Apply(string topic, string payload)
    {
        if (signals is not null && LotSignalIntake.SenderFromTopic(topic) is { } sender)
            return signals.Apply(sender, payload);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            log("mes.bad_message", new() { ["topic"] = topic });
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (topic.EndsWith("/events", StringComparison.Ordinal) && Str(root, "eventId") is { } eventId && Str(root, "kind") is { } kind)
            return lots.ApplyEapEvent(eventId, kind, Str(root, "lotId"), Str(root, "equipmentId"), Str(root, "ppid"));
        return false;
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
