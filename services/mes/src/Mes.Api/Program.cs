using System.Text.Json;
using Mes.Api;

// MES：批次、過站、hold／release。設定 MES_SERVICE_TOKEN（API 用）與 EAP_SERVICE_TOKEN（呼叫 EAP 用），都至少 32 字元。
string database = "mes.db", url = "http://127.0.0.1:8086", eapUrl = "http://127.0.0.1:8085";
// 加 --r2r-url 時 track-in 前向 R2R 要配方參數，需要 R2R_SERVICE_TOKEN（至少 32 字元）。
// 加 --amqp 時 EAP 事件改從 RabbitMQ 的 mes.eap-events 收（ADR 0001 階段 2），FDC／良率／R2R 的事件仍走 MQTT。
string? mqtt = null, r2rUrl = null, amqp = null;
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--db": database = args[i + 1]; break;
        case "--url": url = args[i + 1]; break;
        case "--eap-url": eapUrl = args[i + 1]; break;
        case "--mqtt": mqtt = args[i + 1]; break;
        case "--r2r-url": r2rUrl = args[i + 1]; break;
        case "--amqp": amqp = args[i + 1]; break;
    }
}

var token = Environment.GetEnvironmentVariable("MES_SERVICE_TOKEN") ?? "";
var eapToken = Environment.GetEnvironmentVariable("EAP_SERVICE_TOKEN") ?? "";
var r2rToken = Environment.GetEnvironmentVariable("R2R_SERVICE_TOKEN") ?? "";
if (token.Length < 32 || eapToken.Length < 32)
{
    Console.Error.WriteLine("MES_SERVICE_TOKEN and EAP_SERVICE_TOKEN must both be set (at least 32 characters).");
    return 2;
}
if (r2rUrl is not null && r2rToken.Length < 32)
{
    Console.Error.WriteLine("--r2r-url needs R2R_SERVICE_TOKEN (at least 32 characters).");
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

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

var lots = new LotService(database);
using var http = EapClient.CreateHttp(eapUrl, eapToken);
var eap = new EapClient(http);
var dispatcher = new OutboxDispatcher(lots, eap, Log);
EventIntake? intake = null;
if (mqtt is not null)
{
    var parts = mqtt.Split(':');
    intake = new EventIntake(lots, parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 1883, Log, subscribeEapEvents: amqp is null);
}
// 沒有 MQTT 時 EventIntake 只用來套用事件（Apply），不連線
var amqpIntake = amqp is null ? null : new AmqpEventIntake(intake ?? new EventIntake(lots, "", 0, Log), new Uri(amqp), Log);

using var r2rHttp = r2rUrl is null ? null : R2rClient.CreateHttp(r2rUrl, r2rToken);
var r2r = r2rHttp is null ? null : new R2rClient(r2rHttp);

var api = MesApi.Create(lots, eap, url, token,
    () => new
    {
        service = "mes", mqtt = intake?.Connected, applied = intake?.Applied, amqp = amqpIntake?.Connected, amqpApplied = amqpIntake?.Applied,
        pendingOutbox = lots.Outbox(OutboxStatus.Pending).Count, r2r = r2rUrl,
    },
    Log, r2r);
await api.StartAsync(cancellation.Token);
Log("mes.start", new() { ["url"] = url, ["db"] = Path.GetFullPath(database), ["eap"] = eapUrl, ["mqtt"] = mqtt, ["r2r"] = r2rUrl, ["amqp"] = amqp is not null });

var tasks = new List<Task> { dispatcher.RunAsync(cancellation.Token) };
if (intake is not null)
    tasks.Add(intake.RunAsync(cancellation.Token));
if (amqpIntake is not null)
    tasks.Add(amqpIntake.RunAsync(cancellation.Token));
await Task.WhenAll(tasks);
await api.StopAsync(CancellationToken.None);
await api.DisposeAsync();
return 0;
