using System.Text;
using System.Threading.Channels;
using Eap.Contracts;
using MQTTnet;
using MQTTnet.Protocol;

namespace Eap.Host;

/// <summary>EAP 事件的去處。</summary>
public interface IEventSink : IAsyncDisposable
{
    void Publish(EapEvent value);
}

/// <summary>沒有設定 MQTT 時只寫進日誌。</summary>
public sealed class LogEventSink(SecsLog log) : IEventSink
{
    public void Publish(EapEvent value) => log.Event("eap.event", new() { ["payload"] = value.ToJson() });
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// 發布到 MQTT：事件 QoS 1 送到 fab/{area}/{equipmentId}/events；狀態 retained 送到 fab/{area}/{equipmentId}/status，
/// 並以 Last Will 在 EAP 異常斷線時由 broker 代發 OFFLINE。broker 斷線期間事件暫存在記憶體佇列，重連後依序補送。
/// </summary>
public sealed class MqttEventSink : IEventSink
{
    private readonly string host;
    private readonly int port;
    private readonly string equipmentId;
    private readonly string epoch;
    private readonly SecsLog log;
    private readonly Channel<EapEvent> queue = Channel.CreateBounded<EapEvent>(new BoundedChannelOptions(10_000)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true,
    });
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    private readonly CancellationTokenSource stopping = new();
    private readonly Task worker;
    private int disposed;

    public MqttEventSink(string host, int port, string equipmentId, string epoch, SecsLog log)
    {
        (this.host, this.port, this.equipmentId, this.epoch, this.log) = (host, port, equipmentId, epoch, log);
        worker = Task.Run(() => RunAsync(stopping.Token));
    }

    public string EventsTopic => Topics.Events(equipmentId);
    public string StatusTopic => Topics.Status(equipmentId);
    public bool Connected => client.IsConnected;

    private string Status(string state) =>
        $$"""{"state":"{{state}}","equipmentId":"{{equipmentId}}","epoch":"{{epoch}}"}""";

    public void Publish(EapEvent value)
    {
        if (!queue.Writer.TryWrite(value))
            log.Event("mqtt.queue_full", new() { ["seq"] = value.Seq });
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        EapEvent? pending = null;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (!client.IsConnected)
                {
                    var options = new MqttClientOptionsBuilder()
                        .WithTcpServer(host, port)
                        // MQTTnet 5 預設用 MQTT 5.0；契約只用到 3.1.1 的功能，明確指定才能連上只支援 3.1.1 的 broker
                        // （例如開發用的 amqtt），不然 CONNECT 沒有回應會卡住。
                        .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
                        .WithTimeout(TimeSpan.FromSeconds(10))
                        .WithClientId($"eap-{equipmentId}-{epoch}")
                        .WithCleanSession()
                        .WithWillTopic(StatusTopic).WithWillPayload(Status("OFFLINE")).WithWillRetain()
                        .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build();
                    await client.ConnectAsync(options, cancellation);
                    await PublishAsync(StatusTopic, Status("ONLINE"), retain: true, cancellation);
                    log.Event("mqtt.connected", new() { ["broker"] = $"{host}:{port}", ["status"] = StatusTopic });
                    delay = TimeSpan.FromSeconds(1);
                }
                pending ??= await queue.Reader.ReadAsync(cancellation);
                await PublishAsync(EventsTopic, pending.ToJson(), retain: false, cancellation);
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
                log.Event("mqtt.publish_failed", new() { ["error"] = error.GetType().Name, ["detail"] = error.Message, ["retryMs"] = (int)delay.TotalMilliseconds });
                try { await Task.Delay(delay, cancellation); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(10).Ticks));
            }
        }
    }

    private Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellation) =>
        client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(Encoding.UTF8.GetBytes(payload))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).Build(), cancellation);

    /// <summary>正常結束：送完佇列中的事件，發布 retained OFFLINE 後斷線。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;
        // 關閉佇列後讓背景工作送完手上與佇列中的事件自行結束；broker 無法連線時最多等 3 秒。
        queue.Writer.TryComplete();
        try
        {
            await worker.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            log.Event("mqtt.drain_timeout", new() { ["remaining"] = queue.Reader.Count });
        }
        await stopping.CancelAsync();
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (client.IsConnected)
        {
            try
            {
                await PublishAsync(StatusTopic, Status("OFFLINE"), retain: true, CancellationToken.None);
                await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
            }
            catch (Exception error)
            {
                log.Event("mqtt.disconnect_failed", new() { ["error"] = error.GetType().Name });
            }
        }
        client.Dispose();
        stopping.Dispose();
    }
}
