using Eap.Contracts;
using Eap.Host;

// EAP：HSMS Active，連線到模擬機台（預設 127.0.0.1:5000）。
var options = new EapOptions();
for (var i = 0; i < args.Length - 1; i++)
{
    options = args[i] switch
    {
        "--host" => options with { EquipmentHost = args[i + 1] },
        "--port" => options with { EquipmentPort = int.Parse(args[i + 1]) },
        "--heartbeat-seconds" => options with { HeartbeatInterval = TimeSpan.FromSeconds(double.Parse(args[i + 1])) },
        "--reconnect-max-seconds" => options with { ReconnectMax = TimeSpan.FromSeconds(double.Parse(args[i + 1])) },
        "--mqtt" => options with { Mqtt = args[i + 1] },
        "--command-url" => options with { CommandUrl = args[i + 1] },
        "--wafer-map-dir" => options with { WaferMapDirectory = args[i + 1] },
        _ => options,
    };
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => cancellation.Cancel();

var log = new SecsLog("eap");
log.Event("eap.start", new()
{
    ["equipment"] = $"{options.EquipmentHost}:{options.EquipmentPort}", ["heartbeatSeconds"] = options.HeartbeatInterval.TotalSeconds,
    ["reconnectInitialSeconds"] = options.ReconnectInitial.TotalSeconds, ["reconnectMaxSeconds"] = options.ReconnectMax.TotalSeconds,
});
var sequencer = new EventSequencer();
await using IEventSink sink = options.Mqtt is { } broker
    ? new MqttEventSink(broker.Split(':')[0], broker.Contains(':') ? int.Parse(broker.Split(':')[1]) : 1883,
        EquipmentInfo.EquipmentId, sequencer.Epoch, log)
    : new LogEventSink(log);
log.Event("eap.events", new() { ["epoch"] = sequencer.Epoch, ["mqtt"] = options.Mqtt });
var link = new EquipmentLink(options, log, sink, sequencer);
var substrates = new SubstrateTracker();
link.EventReceived += substrates.Observe;
var waferMaps = new WaferMapCollector(link, sink, sequencer, log, options.WaferMapDirectory, substrates);
log.Event("eap.wafer_maps", new() { ["directory"] = options.WaferMapDirectory });
var running = link.RunAsync(cancellation.Token);
// 指令 HTTP：設定 EAP_SERVICE_TOKEN（至少 32 字元）才啟用；預設只綁 127.0.0.1:8085。
var token = Environment.GetEnvironmentVariable("EAP_SERVICE_TOKEN");
if (!string.IsNullOrEmpty(token))
{
    var api = CommandApi.Create(new CommandService(link, sink, sequencer, log), link, options.CommandUrl, token, substrates, waferMaps);
    await api.StartAsync(cancellation.Token);
    log.Event("eap.command_api", new() { ["url"] = options.CommandUrl });
    await running;
    await api.StopAsync(CancellationToken.None);
    await api.DisposeAsync();
}
else
{
    log.Event("eap.command_api", new() { ["url"] = null, ["reason"] = "EAP_SERVICE_TOKEN not set" });
    await running;
}
