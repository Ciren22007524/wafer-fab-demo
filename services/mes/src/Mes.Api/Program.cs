using FabBus;
using System.Text.Json;
using Mes.Api;

// MES：批次、過站、hold／release。MES_SERVICE_TOKEN 供 HTTP API 使用。
string database = "mes.db", url = "http://127.0.0.1:8086";
// --r2r 啟用 track-in 時的配方建議；--signal-sources 可設定批次訊號的來源對應表。
string? amqp = null;
var qTimeSeconds = 0;
if (args.LastOrDefault() == "--q-time-seconds")
{
    Console.Error.WriteLine("--q-time-seconds requires a non-negative integer.");
    return 2;
}
var signalSources = Path.Combine(AppContext.BaseDirectory, LotSignalSources.DefaultFile);
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--db": database = args[i + 1]; break;
        case "--url": url = args[i + 1]; break;
        case "--amqp": amqp = args[i + 1]; break;
        case "--q-time-seconds":
            if (!int.TryParse(args[i + 1], out qTimeSeconds) || qTimeSeconds < 0)
            {
                Console.Error.WriteLine("--q-time-seconds must be a non-negative integer.");
                return 2;
            }
            break;
        case "--signal-sources": signalSources = args[i + 1]; break;
    }
}

var token = Environment.GetEnvironmentVariable("MES_SERVICE_TOKEN") ?? "";
if (token.Length < 32 || amqp is null)
{
    Console.Error.WriteLine("Set MES_SERVICE_TOKEN (at least 32 characters) and pass --amqp.");
    return 2;
}

var output = Console.Out;
var writeLock = new Lock();
void Log(string name, Dictionary<string, object?> fields)
{
    var entry = new Dictionary<string, object?> { ["ts"] = DateTimeOffset.UtcNow, ["side"] = "mes", ["event"] = name };
    foreach (var (key, value) in fields)
        entry[key] = value;
    lock (writeLock)
        output.WriteLine(JsonSerializer.Serialize(entry));
}

LotSignalSources sources;
try
{
    sources = LotSignalSources.Load(signalSources);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException)
{
    Console.Error.WriteLine($"cannot read lot signal sources {signalSources}: {error.Message}");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

var lots = new LotService(database, dualTools: args.Contains("--dual-tools"), qTimeSeconds: qTimeSeconds);
var rpcUri = new Uri(amqp);
var rpcClient = new RpcClient(rpcUri);
var eap = new EapRpcCommands(rpcClient);
var dispatcher = new OutboxDispatcher(lots, eap, Log);
var signals = new LotSignalIntake(lots, sources, Log);
var applier = new EventIntake(lots, Log);
var consumers = new[]
{
    new AmqpConsumer(rpcUri, AmqpConsumer.EapEventsQueue, AmqpConsumer.ForEapEvents(applier, Log), Log),
    new AmqpConsumer(rpcUri, AmqpConsumer.LotSignalsQueue, AmqpConsumer.ForLotSignals(signals), Log),
};
var r2rEnabled = args.Contains("--r2r");
var trackIn = new TrackInService(lots, eap, r2rEnabled ? new R2rRpcAdvisor(rpcClient) : null, Log);
var handler = new MesRpc(lots, trackIn);
var rpcServer = new RpcServer(rpcUri, "mes.rpc", new HashSet<string> { "dispatch" }, handler.HandleAsync,
    message => Log("mes.rpc", new() { ["detail"] = message }));

var api = MesApi.Create(lots, trackIn, url, token,
    () => new
    {
        service = "mes", amqp = consumers.All(c => c.Connected), amqpApplied = consumers.Sum(c => c.Applied),
        rpc = rpcServer.Connected, pendingOutbox = lots.Outbox(OutboxStatus.Pending).Count, r2r = r2rEnabled,
    });
await api.StartAsync(cancellation.Token);
Log("mes.start", new() { ["url"] = url, ["db"] = Path.GetFullPath(database), ["r2r"] = r2rEnabled,
    ["signalSources"] = string.Join(",", sources.Senders) });

var tasks = new List<Task> { dispatcher.RunAsync(cancellation.Token), rpcServer.RunAsync(cancellation.Token),
    lots.WatchQTimeAsync(cancellation.Token) };
tasks.AddRange(consumers.Select(c => c.RunAsync(cancellation.Token)));
await Task.WhenAll(tasks);
await api.StopAsync(CancellationToken.None);
await api.DisposeAsync();
return 0;
