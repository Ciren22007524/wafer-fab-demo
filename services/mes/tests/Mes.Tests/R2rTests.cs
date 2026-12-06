using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Mes.Api;
using Microsoft.AspNetCore.Builder;

namespace Mes.Tests;

/// <summary>track-in 前向 R2R 要配方參數；R2R 的超規事件建立 R2R_OOS hold。R2R 與 EAP 都用假的。</summary>
public sealed class R2rTests : IAsyncLifetime
{
    private const string Token = "mes-test-token-at-least-32-characters";
    private readonly TempDatabase database = new();
    private readonly FakeEap eap = new();
    private readonly FakeEap r2r = new();
    private readonly int port = Ports.Free();
    private LotService lots = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;

    public async Task InitializeAsync()
    {
        lots = database.Open();
        var r2rClient = new R2rClient(new HttpClient(r2r) { BaseAddress = new Uri("http://r2r.test/") });
        app = MesApi.Create(lots, eap.Client(), $"http://127.0.0.1:{port}", Token, r2r: r2rClient);
        await app.StartAsync();
        http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
    }

    public async Task DisposeAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        database.Dispose();
    }

    private async Task<HttpStatusCode> TrackIn() => (await http.PostAsync("lots/LOT-0001/track-in", null)).StatusCode;

    [Fact]
    public async Task Track_in_sends_the_r2r_parameters_to_the_eap_and_records_them()
    {
        r2r.Reply("recommendations", HttpStatusCode.OK,
            """{"recommendationId":"rec-1","parameters":{"PM2.EtchTimeS":50.761,"PM1.EtchTimeS":51.2},"threads":[]}""");
        Assert.Equal(HttpStatusCode.OK, await TrackIn());

        using var asked = JsonDocument.Parse(Assert.Single(r2r.Requests).Body);
        Assert.Equal(("LOT-0001", "ETCH-DEMO-01", "ET-DEMO-A", "1100-MAIN-ETCH", 3),
            (asked.RootElement.GetProperty("lotId").GetString(), asked.RootElement.GetProperty("equipmentId").GetString(),
             asked.RootElement.GetProperty("ppid").GetString(), asked.RootElement.GetProperty("operation").GetString(),
             asked.RootElement.GetProperty("waferCount").GetInt32()));
        using var registered = JsonDocument.Parse(eap.Requests[0].Body);
        Assert.Equal(51.2, registered.RootElement.GetProperty("recipeParameters").GetProperty("PM1.EtchTimeS").GetDouble());

        var history = lots.History("LOT-0001");
        var settings = Assert.Single(history, h => h.Action == "R2R_SETTINGS");
        Assert.Equal(("PM1.EtchTimeS=51.2, PM2.EtchTimeS=50.761", "rec-1", "R2R"), (settings.Detail, settings.RefId, settings.Source));
        Assert.True(history.ToList().IndexOf(settings) < history.ToList().FindIndex(h => h.Action == "TRACK_IN"));
    }

    [Fact]
    public async Task Track_in_goes_ahead_with_recipe_defaults_when_r2r_is_down()
    {
        r2r.Unreachable = true;
        Assert.Equal(HttpStatusCode.OK, await TrackIn());
        Assert.False(JsonDocument.Parse(eap.Requests[0].Body).RootElement.TryGetProperty("recipeParameters", out _));
        Assert.Contains("recipe defaults used", Assert.Single(lots.History("LOT-0001"), h => h.Action == "R2R_UNAVAILABLE").Detail);
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
    }

    [Fact]
    public async Task Uncontrolled_step_adds_no_parameters()
    {
        r2r.Reply("recommendations", HttpStatusCode.OK, """{"recommendationId":"rec-2","parameters":{},"threads":[]}""");
        Assert.Equal(HttpStatusCode.OK, await TrackIn());
        Assert.False(JsonDocument.Parse(eap.Requests[0].Body).RootElement.TryGetProperty("recipeParameters", out _));
        Assert.DoesNotContain(lots.History("LOT-0001"), h => h.Action.StartsWith("R2R", StringComparison.Ordinal));
    }

    [Fact]
    public void R2r_alarm_places_an_out_of_spec_hold_and_warnings_only_go_to_history()
    {
        var intake = new EventIntake(lots, "127.0.0.1", 1883, (_, _) => { });
        intake.Apply("fab/etch/ETCH-DEMO-01/events",
            JsonSerializer.Serialize(new { eventId = "e1", kind = "PROCESS_STARTED", equipmentId = "ETCH-DEMO-01", lotId = "LOT-0001" }));
        string R2r(string id, string kind, string? action) => JsonSerializer.Serialize(new
        {
            r2rEventId = id, kind, equipmentId = "ETCH-DEMO-01", chamber = "PM1", ppid = "ET-DEMO-A", lotId = "LOT-0001",
            waferId = "LOT-0001-03", parameter = "etchDepth", value = 463.2, unit = "nm", etchTimeS = 50.0,
            spec = new { lsl = 480.0, target = 500.0, usl = 520.0 }, action,
        });
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/r2r", R2r("u1", "R2R_UPDATE", null)));
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/r2r", R2r("a1", "R2R_ALARM", "HOLD_LOT")));
        Assert.False(intake.Apply("fab/etch/ETCH-DEMO-01/r2r", R2r("a1", "R2R_ALARM", "HOLD_LOT"))); // 重送
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal((LotService.R2rHoldReason, "R2R", "PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50"), (hold.ReasonCode, hold.Source, hold.Comment));
        Assert.True(intake.Apply("fab/etch/ETCH-DEMO-01/r2r", R2r("w1", "R2R_WARNING", null)));
        Assert.Single(lots.Holds("LOT-0001"));
        Assert.Contains(lots.History("LOT-0001"), h => h.Action == "R2R_WARNING");
    }
}
