using FabBus;
using Eap.Contracts;
using Eap.Host;

// EAP：HSMS Active，連線到模擬機台（預設 127.0.0.1:5000）。
var options = new EapOptions();
for (var i = 0; i < args.Length - 1; i++)
{
    options = args[i] switch
    {
        "--equipment-id" => options with { EquipmentId = args[i + 1] },
        "--host" => options with { EquipmentHost = args[i + 1] },
        "--port" => options with { EquipmentPort = int.Parse(args[i + 1]) },
        "--heartbeat-seconds" => options with { HeartbeatInterval = TimeSpan.FromSeconds(double.Parse(args[i + 1])) },
        "--reconnect-max-seconds" => options with { ReconnectMax = TimeSpan.FromSeconds(double.Parse(args[i + 1])) },
        "--amqp" => options with { Amqp = args[i + 1] },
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
await using IEventSink sink = options.Amqp is { } amqp
    ? new AmqpEventSink(new Uri(amqp), options.EquipmentId, sequencer.Epoch, log)
    : new LogEventSink(log);
log.Event("eap.events", new() { ["epoch"] = sequencer.Epoch, ["amqp"] = options.Amqp is not null });
// --trace：收集感測訊號（S2F23／S6F1），送 fab.trace。
await using var traceSink = options.Amqp is { } traceUrl && args.Contains("--trace")
    ? new AmqpEventSink(new Uri(traceUrl), options.EquipmentId, sequencer.Epoch, log, exchange: AmqpEventSink.TraceExchange) : null;
var traces = traceSink is null ? null : new TraceCollector(options.EquipmentId, sequencer.Epoch, traceSink.Publish, log);
var link = new EquipmentLink(options, log, sink, sequencer, traces);
var substrates = new SubstrateTracker();
link.EventReceived += substrates.Observe;
var waferMaps = new WaferMapCollector(link, sink, sequencer, log, options.WaferMapDirectory, substrates);
log.Event("eap.wafer_maps", new() { ["directory"] = options.WaferMapDirectory });
var commands = new CommandService(link, sink, sequencer, log);
var tasks = new List<Task> { link.RunAsync(cancellation.Token) };
RpcServer? rpcServer = null;
if (options.Amqp is { } rpcUrl)
{
    var handler = new EapRpc(commands);
    rpcServer = new RpcServer(new Uri(rpcUrl), $"eap.{options.EquipmentId}.commands", new HashSet<string> { "mes", "r2r" },
        handler.HandleAsync, message => log.Event("eap.rpc", new() { ["detail"] = message }), EapRpc.Allowed);
    tasks.Add(rpcServer.RunAsync(cancellation.Token));
}
// 指令 HTTP：設定 EAP_SERVICE_TOKEN（至少 32 字元）才啟用；預設只綁 127.0.0.1:8085。
var token = Environment.GetEnvironmentVariable("EAP_SERVICE_TOKEN");
if (!string.IsNullOrEmpty(token))
{
    var api = CommandApi.Create(commands, link, options.CommandUrl, token, substrates, waferMaps, () => rpcServer?.Connected);
    await api.StartAsync(cancellation.Token);
    log.Event("eap.command_api", new() { ["url"] = options.CommandUrl });
    await Task.WhenAll(tasks);
    await api.StopAsync(CancellationToken.None);
    await api.DisposeAsync();
}
else
{
    log.Event("eap.command_api", new() { ["url"] = null, ["reason"] = "EAP_SERVICE_TOKEN not set" });
    await Task.WhenAll(tasks);
}
