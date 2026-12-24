using Eap.Contracts;
using Equipment.Simulator;

// 模擬蝕刻機（1 個 load port、機械手臂、PM1／PM2 兩個 chamber）：HSMS Passive，預設 0.0.0.0:5000、DeviceId 0；展示用故障注入 HTTP 預設 127.0.0.1:8084。
// 所有資料皆為展示值。
var equipmentId = EquipmentInfo.EquipmentId;
var port = EquipmentInfo.HsmsPort;
var bind = "0.0.0.0";
var control = "http://127.0.0.1:8084";
var autoRun = args.Contains("--auto-run");
TimeSpan? tick = null;
string? replay = null;
var speed = 60.0;
var gap = TimeSpan.FromSeconds(1.5);
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--equipment-id") equipmentId = args[i + 1];
    if (args[i] == "--port") port = int.Parse(args[i + 1]);
    if (args[i] == "--bind") bind = args[i + 1];
    if (args[i] == "--control") control = args[i + 1];
    // 重播 BOSCH 資料：--replay data/bosch、--speed 60（倍率）、--wafer-gap-ms 1500（兩片之間的間隔）。
    if (args[i] == "--replay") replay = args[i + 1];
    if (args[i] == "--speed") speed = double.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
    if (args[i] == "--wafer-gap-ms") gap = TimeSpan.FromMilliseconds(int.Parse(args[i + 1]));
    // 展示用：加快機台動作（預設每 2 秒一個 tick）。
    if (args[i] == "--tick-ms") tick = TimeSpan.FromMilliseconds(int.Parse(args[i + 1]));
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => cancellation.Cancel();

var log = new SecsLog("equipment");
await using var server = new EquipmentServer(port, log, bind, tick: tick, autoRun: autoRun, equipmentId: equipmentId);
if (replay is not null)
{
    var data = BoschReplay.Load(replay);
    var period = tick ?? TimeSpan.FromSeconds(2);
    server.Process.UseReplay(data, speed, period, (int)Math.Ceiling(gap / period));
    log.Event("equipment.replay", new() { ["wafers"] = data.Keys.Count, ["sensors"] = data.Sensors.Count, ["speed"] = speed });
}
server.Start();
await using var api = ControlApi.Create(server, log, control);
await api.StartAsync(cancellation.Token);
log.Event("equipment.control", new() { ["url"] = control, ["notice"] = ControlApi.Notice });
try
{
    await Task.Delay(Timeout.Infinite, cancellation.Token);
}
catch (OperationCanceledException)
{
}
await api.StopAsync(CancellationToken.None);
