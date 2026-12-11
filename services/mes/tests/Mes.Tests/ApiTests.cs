using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mes.Api;
using Microsoft.AspNetCore.Builder;

namespace Mes.Tests;

/// <summary>真的起 Kestrel，用 HTTP 呼叫 MES API；EAP 用假的。</summary>
public sealed class ApiTests : IAsyncLifetime
{
    private const string Token = "mes-test-token-at-least-32-characters";
    private readonly TempDatabase database = new();
    private readonly FakeEap eap = new();
    private readonly int port = Ports.Free();
    private LotService lots = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;

    public async Task InitializeAsync()
    {
        lots = database.Open();
        app = MesApi.Create(lots, eap, $"http://127.0.0.1:{port}", Token);
        await app.StartAsync();
        http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    public async Task DisposeAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        database.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> CreateLot() =>
        Send(HttpMethod.Post, "lots", new { lotId = "LOT-0001", carrierId = "FOUP-0001", waferCount = 3 });

    [Fact]
    public async Task Requires_token_except_health()
    {
        using var anonymous = new HttpClient { BaseAddress = http.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("lots")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("health")).StatusCode);
    }

    [Fact]
    public async Task Create_then_get_lot()
    {
        var (status, body) = await CreateLot();
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(("LOT-0001", "WAITING", "1100-MAIN-ETCH", "ET-DEMO-A", false),
            (body.GetProperty("lotId").GetString(), body.GetProperty("state").GetString(), body.GetProperty("operation").GetString(),
             body.GetProperty("ppid").GetString(), body.GetProperty("onHold").GetBoolean()));
        Assert.Equal(HttpStatusCode.OK, (await CreateLot()).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "lots/LOT-0001")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "lots/NOPE")).Status);
        Assert.Equal(1, (await Send(HttpMethod.Get, "lots?state=WAITING")).Body.GetArrayLength());
        var (bad, error) = await Send(HttpMethod.Post, "lots", new { lotId = "", carrierId = "FOUP-0002" });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_lot"), (bad, error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Track_in_registers_and_starts_on_eap()
    {
        await CreateLot();
        var (status, body) = await Send(HttpMethod.Post, "lots/LOT-0001/track-in");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("RUNNING", body.GetProperty("state").GetString());
        Assert.Equal(["lots", "commands/start"], eap.Paths);
        Assert.Equal("""{"lotId":"LOT-0001"}""", eap.Requests[1].Body);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "lots/LOT-0001/track-in")).Status);
    }

    [Fact]
    public async Task Track_in_rejected_by_eap_leaves_lot_waiting()
    {
        await CreateLot();
        eap.Reply("commands/start", HttpStatusCode.Conflict, """{"ok":false,"error":"carrier_not_docked","reason":"carrier FOUP-0001 is not on the load port"}""");
        var (status, body) = await Send(HttpMethod.Post, "lots/LOT-0001/track-in");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("carrier_not_docked", body.GetProperty("eap").GetProperty("error").GetString());
        Assert.Equal(LotState.Waiting, lots.GetLot("LOT-0001")!.State);

        eap.Unreachable = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await Send(HttpMethod.Post, "lots/LOT-0001/track-in")).Status);
    }

    [Fact]
    public async Task Hold_and_release_through_the_api()
    {
        await CreateLot();
        var (status, hold) = await Send(HttpMethod.Post, "lots/LOT-0001/holds", new { reasonCode = "ENGINEER_HOLD", comment = "check PM1" });
        Assert.Equal(HttpStatusCode.Created, status);
        var holdId = hold.GetProperty("holdId").GetInt64();
        var (blocked, error) = await Send(HttpMethod.Post, "lots/LOT-0001/track-in");
        Assert.Equal((HttpStatusCode.Conflict, "lot_on_hold"), (blocked, error.GetProperty("error").GetString()));
        Assert.True((await Send(HttpMethod.Get, "lots/LOT-0001")).Body.GetProperty("onHold").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"lots/LOT-0001/holds/{holdId}/release", new { })).Status);
        var (released, body) = await Send(HttpMethod.Post, $"lots/LOT-0001/holds/{holdId}/release", new { releasedBy = "alice", comment = "ok" });
        Assert.Equal(HttpStatusCode.OK, released);
        Assert.Equal("alice", body.GetProperty("releasedBy").GetString());
        var history = (await Send(HttpMethod.Get, "lots/LOT-0001/history")).Body.EnumerateArray().Select(h => h.GetProperty("action").GetString());
        Assert.Equal(["CREATE", "HOLD", "RELEASE"], history);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "lots/LOT-0001/track-in")).Status);
    }

    [Fact]
    public async Task Retain_hold_records_one_review_on_retry_and_keeps_the_lot_blocked()
    {
        await CreateLot();
        const string lotPath = "lots/LOT-0001";
        var hold = lots.PlaceHold("LOT-0001", "ENGINEER_HOLD", "API").Hold;
        var path = $"{lotPath}/holds/{hold.HoldId}";
        var review = new { reviewedBy = "alice", comment = "check chamber trace", requestId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, path + "/retain", review with { comment = " " })).Status);
        var replies = await Task.WhenAll(Send(HttpMethod.Post, path + "/retain", review), Send(HttpMethod.Post, path + "/retain", review));
        Assert.All(replies, reply => Assert.Equal(HttpStatusCode.NoContent, reply.Status));
        var entry = Assert.Single(database.Open().History("LOT-0001"), item => item.Action == "HOLD_RETAINED");
        Assert.Equal(($"#{hold.HoldId} by alice: check chamber trace", review.requestId.ToString(), hold.Operation),
            (entry.Detail, entry.RefId, entry.Operation));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, lotPath + "/track-in")).Status);
        var (conflict, body) = await Send(HttpMethod.Post, path + "/retain", review with { reviewedBy = "bob" });
        Assert.Equal((HttpStatusCode.Conflict, "hold_review_conflict"), (conflict, body.GetProperty("error").GetString()));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, path + "/release", new { releasedBy = "alice", comment = "checked" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, path + "/retain", review)).Status);
        var (stale, error) = await Send(HttpMethod.Post, path + "/retain", review with { requestId = Guid.NewGuid() });
        Assert.Equal((HttpStatusCode.Conflict, "hold_released"), (stale, error.GetProperty("error").GetString()));
        Assert.Single(lots.History("LOT-0001"), item => item.Action == "HOLD_RETAINED");
    }

    [Fact]
    public async Task Maintenance_is_deduplicated_per_equipment_and_queryable_after_reopening()
    {
        var log = new List<string>();
        var intake = new EventIntake(lots, (name, _) => log.Add(name));
        bool Publish(string equipment, string chamber, string completedAt, string result = "verified", string sender = "eap",
            string? routeEquipment = null) => intake.Apply($"eap.etch.{routeEquipment ?? equipment}", JsonSerializer.Serialize(new
        {
            kind = "MAINTENANCE_RECORDED", equipmentId = equipment, eventId = Guid.NewGuid(),
            maintenance = new { recordId = $"M-{chamber}", workOrderId = $"{equipment}-{chamber}", chamber,
                startedAt = "2026-12-05T21:00:00Z", completedAt, action = "replace ring", result },
        }), sender);

        Assert.False(Publish("ETCH-DEMO-01", "PM2", "2026-12-05T23:59:59Z", sender: "fdc"));
        Assert.False(Publish("ETCH-DEMO-01", "PM2", "2026-12-05T23:59:59Z", routeEquipment: "ETCH-DEMO-02"));
        Assert.False(Publish("ETCH-DEMO-01", "PM2", "2026-12-05T20:00:00Z"));
        Assert.True(Publish("ETCH-DEMO-01", "PM2", "2026-12-05T23:59:59Z"));
        Assert.False(Publish("ETCH-DEMO-01", "PM2", "2026-12-06T07:59:59+08:00"));
        Assert.False(Publish("ETCH-DEMO-01", "PM2", "2026-12-05T23:59:59Z", "changed"));
        Assert.True(Publish("ETCH-DEMO-01", "PM1", "2026-12-06T00:00:00Z"));
        Assert.True(Publish("ETCH-DEMO-02", "PM2", "2026-12-05T22:00:00Z"));
        Assert.Equal(4, log.Count);
        Assert.Equal(3, database.Open().MaintenanceHistory(null, null, null, null, null, 50, 0).Count);

        var (status, rows) = await Send(HttpMethod.Get, "maintenance/records?equipmentId=ETCH-DEMO-01&chamber=PM2&from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.OK, status);
        var report = Assert.Single(rows.EnumerateArray()).GetProperty("report");
        Assert.Equal("verified", report.GetProperty("result").GetString());
        Assert.Equal("2026-12-05T23:59:59.0000000Z", report.GetProperty("completedAt").GetString());
        Assert.Empty((await Send(HttpMethod.Get, "maintenance/records?before=2026-12-05T21:59:59Z")).Body.EnumerateArray());
        Assert.Equal("ETCH-DEMO-01", Assert.Single((await Send(HttpMethod.Get, "maintenance/records?offset=1&limit=1"))
            .Body.EnumerateArray()).GetProperty("equipmentId").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "maintenance/records?from=2026-12-06&to=2026-12-05")).Status);
    }

    [Fact]
    public async Task Priority_and_due_date_through_the_api()
    {
        var (_, created) = await Send(HttpMethod.Post, "lots",
            new { lotId = "LOT-0001", carrierId = "FOUP-0001", waferCount = 3, dueAt = "2026-12-06T00:00:00Z" });
        Assert.Equal((3, "2026-12-06T00:00:00.000Z"), (created.GetProperty("priority").GetInt32(), created.GetProperty("dueAt").GetString()));
        Assert.False(string.IsNullOrEmpty(created.GetProperty("waitingSince").GetString()));
        var (status, raised) = await Send(HttpMethod.Post, "lots/LOT-0001/priority", new { priority = 1, changedBy = "planner.a" });
        Assert.Equal((HttpStatusCode.OK, 1), (status, raised.GetProperty("priority").GetInt32()));
        var (bad, error) = await Send(HttpMethod.Post, "lots/LOT-0001/priority", new { priority = 9 });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_priority"), (bad, error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Invalid_json_is_a_bad_request()
    {
        using var content = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("lots", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Outbox_is_visible()
    {
        await CreateLot();
        var (_, body) = await Send(HttpMethod.Get, "outbox?status=PENDING");
        Assert.Equal("REGISTER", body[0].GetProperty("command").GetString());
    }
}
