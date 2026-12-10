using System.Globalization;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;

namespace Mes.Api;

/// <summary>
/// 從 MQTT 收 EAP 事件（fab/+/+/events）、FDC 事件（fab/+/+/fdc）與良率監控事件（fab/+/+/yield）與 R2R 事件（fab/+/+/r2r），交給 <see cref="LotService"/>。
/// 固定的 client id、clean session = false、QoS 1：MES 停機期間 broker 替它保留事件，重連後補收。
/// 處理成功才回 PUBACK；處理失敗（例如資料庫錯誤）不回，主動斷線，重連後 broker 會重送。
/// 重送不會重複套用：LotService 以 eventId／fdcEventId／yieldEventId／r2rEventId 去重。
/// RabbitMQ 搬遷期間（ADR 0001 階段 2）EAP 事件改由 <see cref="AmqpEventIntake"/> 收時，<paramref name="subscribeEapEvents"/> 設 false，
/// MQTT 只收 FDC、良率、R2R 的事件。
/// </summary>
public sealed class EventIntake(LotService lots, string host, int port, Action<string, Dictionary<string, object?>> log, string clientId = "mes",
    bool subscribeEapEvents = true)
{
    public const string EventsTopic = "fab/+/+/events";
    public const string FdcTopic = "fab/+/+/fdc";
    public const string YieldTopic = "fab/+/+/yield";
    public const string R2rTopic = "fab/+/+/r2r";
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
                        .WithTopicFilter(FdcTopic, MqttQualityOfServiceLevel.AtLeastOnce)
                        .WithTopicFilter(YieldTopic, MqttQualityOfServiceLevel.AtLeastOnce)
                        .WithTopicFilter(R2rTopic, MqttQualityOfServiceLevel.AtLeastOnce);
                    if (subscribeEapEvents)
                        subscription = subscription.WithTopicFilter(EventsTopic, MqttQualityOfServiceLevel.AtLeastOnce);
                    else if (result.IsSessionPresent)
                        // 之前的 session（EAP 事件還走 MQTT 時）留著的訂閱要取消，不然兩邊都會收到
                        await client.UnsubscribeAsync(new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(EventsTopic).Build(), cancellation);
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
            return lots.ApplyEapEvent(eventId, kind, Str(root, "lotId"));
        if (topic.EndsWith("/fdc", StringComparison.Ordinal) && Str(root, "fdcEventId") is { } fdcId && Str(root, "kind") is { } fdcKind)
        {
            var applied = lots.ApplyHoldSignal(new HoldSignal("FDC", LotService.FdcHoldReason, fdcId, fdcKind, Str(root, "action"),
                Str(root, "lotId"), Str(root, "waferId"), Str(root, "equipmentId"), Str(root, "chamber"), Summarize(root)));
            if (applied)
                log("mes.fdc", new() { ["lotId"] = Str(root, "lotId"), ["kind"] = fdcKind, ["action"] = Str(root, "action"), ["waferId"] = Str(root, "waferId") });
            return applied;
        }
        if (topic.EndsWith("/yield", StringComparison.Ordinal) && Str(root, "yieldEventId") is { } yieldId && Str(root, "kind") is { } yieldKind)
        {
            var applied = lots.ApplyHoldSignal(new HoldSignal("YIELD", LotService.YieldHoldReason, yieldId, yieldKind, Str(root, "action"),
                Str(root, "lotId"), Str(root, "waferId"), Str(root, "equipmentId"), Str(root, "chamber"), SummarizeYield(root)));
            if (applied)
                log("mes.yield", new() { ["lotId"] = Str(root, "lotId"), ["kind"] = yieldKind, ["action"] = Str(root, "action"), ["waferId"] = Str(root, "waferId") });
            return applied;
        }
        // R2R：只有 R2R_ALARM（量測超出規格）帶 HOLD_LOT；R2R_UPDATE、R2R_RECOMMENDATION 是給畫面看的，不進 MES。
        if (topic.EndsWith("/r2r", StringComparison.Ordinal) && Str(root, "r2rEventId") is { } r2rId && Str(root, "kind") is { } r2rKind
            && r2rKind is "R2R_ALARM" or "R2R_WARNING")
        {
            var applied = lots.ApplyHoldSignal(new HoldSignal("R2R", LotService.R2rHoldReason, r2rId, r2rKind, Str(root, "action"),
                Str(root, "lotId"), Str(root, "waferId"), Str(root, "equipmentId"), Str(root, "chamber"), SummarizeR2r(root)));
            if (applied)
                log("mes.r2r", new() { ["lotId"] = Str(root, "lotId"), ["kind"] = r2rKind, ["action"] = Str(root, "action"), ["waferId"] = Str(root, "waferId") });
            return applied;
        }
        return false;
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>良率事件的一行摘要，例如「PM2 Edge-Ring 3/5 wafers (LOT-0001-02,LOT-0001-04,LOT-0001-06) confidence 0.91」。</summary>
    private static string SummarizeYield(JsonElement root)
    {
        var parts = new List<string>();
        foreach (var name in new[] { "chamber", "pattern" })
            if (Str(root, name) is { } text)
                parts.Add(text);
        if (root.TryGetProperty("window", out var window) && window.ValueKind == JsonValueKind.Object
            && window.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Number
            && window.TryGetProperty("seen", out var seen) && seen.ValueKind == JsonValueKind.Number)
        {
            parts.Add($"{hits.GetInt32()}/{seen.GetInt32()} wafers");
            if (window.TryGetProperty("wafers", out var wafers) && wafers.ValueKind == JsonValueKind.Array)
                parts.Add("(" + string.Join(",", wafers.EnumerateArray().Where(w => w.ValueKind == JsonValueKind.String).Select(w => w.GetString())) + ")");
        }
        if (root.TryGetProperty("confidence", out var confidence) && confidence.ValueKind == JsonValueKind.Number)
            parts.Add("confidence " + confidence.GetDouble().ToString("0.00", CultureInfo.InvariantCulture));
        return string.Join(" ", parts);
    }

    /// <summary>R2R 事件的一行摘要，例如「PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50」。</summary>
    private static string SummarizeR2r(JsonElement root)
    {
        static string Number(JsonElement value) => value.GetDouble().ToString("0.###", CultureInfo.InvariantCulture);
        var parts = new List<string>();
        foreach (var name in new[] { "chamber", "parameter" })
            if (Str(root, name) is { } text)
                parts.Add(text);
        if (root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Number)
            parts.Add(Number(value) + (Str(root, "unit") is { } unit ? " " + unit : ""));
        if (root.TryGetProperty("spec", out var spec) && spec.ValueKind == JsonValueKind.Object
            && spec.TryGetProperty("lsl", out var lsl) && spec.TryGetProperty("usl", out var usl))
            parts.Add($"spec {Number(lsl)}–{Number(usl)}");
        if (root.TryGetProperty("etchTimeS", out var etchTime) && etchTime.ValueKind == JsonValueKind.Number)
            parts.Add($"etchTimeS {Number(etchTime)}");
        if (Str(root, "reason") is { } reason)
            parts.Add(reason);
        return string.Join(" ", parts);
    }

    /// <summary>給 hold 註解與履歷看的一行摘要，例如「PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA（30.14–30.70）」。</summary>
    private static string Summarize(JsonElement root)
    {
        var parts = new List<string>();
        foreach (var name in new[] { "chamber", "parameter" })
            if (Str(root, name) is { } text)
                parts.Add(text);
        if (root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Number)
            parts.Add(value.GetDouble().ToString(CultureInfo.InvariantCulture) + (Str(root, "unit") is { } unit ? " " + unit : ""));
        if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
            parts.Add(string.Join(",", rules.EnumerateArray().Select(r => r.TryGetProperty("rule", out var n) ? n.GetString() : null).OfType<string>()));
        if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Object
            && limits.TryGetProperty("lcl", out var lcl) && limits.TryGetProperty("ucl", out var ucl))
            parts.Add($"({lcl.GetDouble().ToString(CultureInfo.InvariantCulture)}–{ucl.GetDouble().ToString(CultureInfo.InvariantCulture)})");
        return string.Join(" ", parts);
    }
}
