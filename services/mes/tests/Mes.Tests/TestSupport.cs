using System.Net;
using System.Net.Sockets;
using System.Text;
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

    public LotService Open(TimeProvider? clock = null) => new(Path, clock);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(Path + suffix); } catch (IOException) { }
    }
}

/// <summary>假的 EAP：記下收到的請求，依路徑回覆設定好的結果。</summary>
public sealed class FakeEap : HttpMessageHandler
{
    public List<(string Path, string Body)> Requests { get; } = [];
    /// <summary>依路徑（例如 "commands/pause"）排好的回覆；沒排的回 200。</summary>
    public Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> Replies { get; } = [];
    public bool Unreachable { get; set; }

    public void Reply(string path, HttpStatusCode status, string body)
    {
        if (!Replies.TryGetValue(path, out var queue))
            Replies[path] = queue = new();
        queue.Enqueue((status, body));
    }

    public IEnumerable<string> Paths => Requests.Select(r => r.Path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
            throw new HttpRequestException("connection refused");
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
            Requests.Add((path, body));
        var (status, reply) = Replies.TryGetValue(path, out var queue) && queue.Count > 0
            ? queue.Dequeue()
            : (HttpStatusCode.OK, """{"ok":true,"reason":"ok"}""");
        return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
    }

    public EapClient Client()
    {
        var http = new HttpClient(this) { BaseAddress = new Uri("http://eap.test/") };
        return new EapClient(http);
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
