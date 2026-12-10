using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Mes.Api;

/// <summary>EAP 指令 API 的回覆：HTTP 狀態、錯誤代碼、機台的 HCACK、說明。Status 0 表示連不上 EAP。</summary>
public sealed record EapReply(int Status, string? Error, int? Hcack, string? Reason)
{
    public bool Ok => Status == 200;

    /// <summary>暫時性錯誤（EAP 或機台沒連線、逾時）：outbox 稍後重送。</summary>
    public bool Transient => Status is 0 or 502 or 503 or 504;

    /// <summary>機台回 HCACK 5：已經是要求的狀態（例如已經 PAUSE 了），視同成功。</summary>
    public bool AlreadyDone => Status == 409 && Error == "equipment_rejected" && Hcack == 5;

    public override string ToString() => Ok ? Reason ?? "ok" : $"{Status} {Error}: {Reason}";
}

public interface IEapCommands
{
    Task<EapReply> RegisterAsync(string payload, CancellationToken cancellation, string? commandId = null, string? equipmentId = null);
    Task<EapReply> CommandAsync(string command, string lotId, CancellationToken cancellation, string? commandId = null, string? equipmentId = null);
}

/// <summary>呼叫 EAP 的 HTTP 指令 API（services/eap 的 CommandApi）。</summary>
public sealed class EapClient(HttpClient http) : IEapCommands
{
    public static HttpClient CreateHttp(string baseUrl, string token)
    {
        var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    public Task<EapReply> RegisterAsync(string payload, CancellationToken cancellation, string? commandId = null, string? equipmentId = null) =>
        PostAsync("lots", new StringContent(payload, Encoding.UTF8, "application/json"), cancellation);

    public Task<EapReply> CommandAsync(string command, string lotId, CancellationToken cancellation, string? commandId = null, string? equipmentId = null) =>
        PostAsync($"commands/{command.ToLowerInvariant()}", JsonContent.Create(new { lotId }), cancellation);

    private async Task<EapReply> PostAsync(string path, HttpContent content, CancellationToken cancellation)
    {
        try
        {
            using var response = await http.PostAsync(path, content, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            string? error = null, reason = null;
            int? hcack = null;
            try
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                hcack = root.TryGetProperty("hcack", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : null;
            }
            catch (JsonException)
            {
                reason = body.Length > 200 ? body[..200] : body;
            }
            return new((int)response.StatusCode, error, hcack, reason);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !cancellation.IsCancellationRequested)
        {
            return new(0, "eap_unreachable", null, failure.Message);
        }
    }
}
