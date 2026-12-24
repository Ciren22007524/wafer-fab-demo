using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Secs4Net;
using Secs4Net.Sml;

namespace Eap.Contracts;

/// <summary>
/// 結構化 JSON 日誌（一行一筆）。每則 SECS 訊息記錄方向、SxFy、SystemBytes 與 SML；
/// 收到回覆時以相同 SystemBytes 對應送出時間，算出往返耗時。
/// </summary>
public sealed class SecsLog : ISecsGemLogger
{
    private readonly string side;
    private readonly TextWriter writer;
    private readonly ConcurrentDictionary<int, long> pending = new();
    private readonly Lock gate = new();
    private readonly List<JsonDocument>? captured;

    /// <param name="side">寫在每筆日誌的來源，例如 eap 或 equipment。</param>
    /// <param name="capture">測試用：同時把每筆日誌保留在記憶體。</param>
    public SecsLog(string side, TextWriter? writer = null, bool capture = false)
    {
        this.side = side;
        this.writer = writer ?? Console.Out;
        captured = capture ? [] : null;
    }

    public IReadOnlyList<JsonDocument> Captured
    {
        get { lock (gate) return captured is null ? [] : captured.ToArray(); }
    }

    public static string Name(SecsMessage message) => $"S{message.S}F{message.F}";

    public void MessageOut(SecsMessage msg, int id)
    {
        if (msg.ReplyExpected)
            pending[id] = Stopwatch.GetTimestamp();
        Message("out", msg, id, Elapsed(msg, id));
    }

    public void MessageIn(SecsMessage msg, int id) => Message("in", msg, id, Elapsed(msg, id));

    /// <summary>回覆（F 為偶數）與 S9／SxF0 拿相同 SystemBytes 找回送出時間。</summary>
    private double? Elapsed(SecsMessage msg, int id)
    {
        if (msg.ReplyExpected && msg.F % 2 == 1)
            return null;
        return pending.TryRemove(id, out var started) ? Stopwatch.GetElapsedTime(started).TotalMilliseconds : null;
    }

    private void Message(string direction, SecsMessage msg, int id, double? elapsed) => Write(new()
    {
        ["event"] = "secs.message", ["dir"] = direction, ["sxfy"] = Name(msg), ["name"] = msg.Name,
        ["systemBytes"] = id, ["replyExpected"] = msg.ReplyExpected,
        ["elapsedMs"] = elapsed is { } value ? Math.Round(value, 2) : null,
        // trace 一則近千個數值，只記點數，不然日誌一片就有好幾 MB。
        ["sml"] = msg is { S: 6, F: 1, SecsItem: { Count: 4 } trace } ? $"<L [4] ... {trace[3].Count} values>" : SmlWriter.ToSml(msg).TrimEnd(),
    });

    /// <summary>沒有等到回覆就結束的交易（T3 逾時、斷線）不再計時。</summary>
    public void Forget(int id) => pending.TryRemove(id, out _);

    public void Event(string name, Dictionary<string, object?>? fields = null)
    {
        var entry = new Dictionary<string, object?> { ["event"] = name };
        if (fields is not null)
            foreach (var (key, value) in fields)
                entry[key] = value;
        Write(entry);
    }

    public void Debug(string msg) => Event("hsms.debug", new() { ["message"] = msg });
    public void Info(string msg) => Event("hsms.info", new() { ["message"] = msg });
    public void Warning(string msg) => Event("hsms.warning", new() { ["message"] = msg });
    public void Error(string msg) => Event("hsms.error", new() { ["message"] = msg });
    public void Error(string msg, Exception ex) =>
        Event("hsms.error", new() { ["message"] = msg, ["error"] = ex.GetType().Name, ["detail"] = ex.Message });
    public void Error(string msg, SecsMessage? message, Exception? ex) =>
        Event("hsms.error", new() { ["message"] = msg, ["sxfy"] = message is null ? null : Name(message),
            ["error"] = ex?.GetType().Name, ["detail"] = ex?.Message });

    private void Write(Dictionary<string, object?> entry)
    {
        var line = new Dictionary<string, object?> { ["ts"] = DateTimeOffset.UtcNow.ToString("O"), ["side"] = side };
        foreach (var (key, value) in entry)
            line[key] = value;
        var json = JsonSerializer.Serialize(line);
        lock (gate)
        {
            writer.WriteLine(json);
            writer.Flush();
            captured?.Add(JsonDocument.Parse(json));
        }
    }
}
