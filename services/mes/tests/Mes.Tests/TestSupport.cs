using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mes.Api;

namespace Mes.Tests;

/// <summary>手動前進的時鐘，測試 outbox 退避用。</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>每個測試一個暫存的 SQLite 檔。</summary>
public sealed class TempDatabase : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mes-test-{Guid.NewGuid():N}.db");

    public LotService Open(TimeProvider? clock = null, bool dualTools = false) => new(Path, clock, dualTools);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(Path + suffix); } catch (IOException) { }
    }
}

/// <summary>假的 EAP：記下收到的請求，依路徑回覆設定好的結果。</summary>
public sealed class FakeEap : IEapCommands
{
    public List<(string Path, string Body)> Requests { get; } = [];
    private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> replies = [];
    public bool Unreachable { get; set; }

    public void Reply(string path, HttpStatusCode status, string body)
    {
        if (!replies.TryGetValue(path, out var queue))
            replies[path] = queue = new();
        queue.Enqueue((status, body));
    }

    public IEnumerable<string> Paths => Requests.Select(r => r.Path);

    public Task<EapReply> RegisterAsync(string payload, CancellationToken cancellation,
        string? commandId = null, string? equipmentId = null) => Respond("lots", payload);

    public Task<EapReply> CommandAsync(string command, string lotId, CancellationToken cancellation,
        string? commandId = null, string? equipmentId = null) =>
        Respond($"commands/{command.ToLowerInvariant()}", JsonSerializer.Serialize(new { lotId }));

    private Task<EapReply> Respond(string path, string body)
    {
        if (Unreachable)
            return Task.FromResult(new EapReply(0, "eap_unreachable", null, "connection refused"));
        lock (Requests)
            Requests.Add((path, body));
        if (!replies.TryGetValue(path, out var queue) || !queue.TryDequeue(out var reply))
            return Task.FromResult(new EapReply(200, null, null, "ok"));
        using var json = JsonDocument.Parse(reply.Body);
        var root = json.RootElement;
        var hcack = root.TryGetProperty("hcack", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : (int?)null;
        return Task.FromResult(new EapReply((int)reply.Status, EapRpcCommands.Text(root, "error"), hcack,
            EapRpcCommands.Text(root, "reason")));
    }
}

public static class Ports
{
    public static int Free()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>批次訊號：和 lot-signal-sources.json 相同的對應表，以及組訊息用的小工具。</summary>
public static class Signals
{
    public static readonly LotSignalSources Sources = new(new Dictionary<string, IReadOnlyCollection<string>>
    {
        ["fdc"] = ["FDC_OOC"], ["yield"] = ["YIELD_PATTERN"], ["r2r"] = ["R2R_OOS"],
    });

    public static string Json(string signalId, string source, string reasonCode, string action = "HOLD_LOT", string kind = "ALARM",
        string lotId = "LOT-0001", string? waferId = "LOT-0001-02", string summary = "PM1 summary") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            signalId, source, kind, action, reasonCode, lotId, waferId, equipmentId = "ETCH-DEMO-01", chamber = "PM1", summary,
            sourceEventId = signalId, at = "2026-12-10T00:00:00.000Z",
        });
}
