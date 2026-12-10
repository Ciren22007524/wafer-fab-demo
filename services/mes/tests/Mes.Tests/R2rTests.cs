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
    private readonly FakeAdvisor r2r = new();
    private readonly int port = Ports.Free();
    private LotService lots = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;

    public async Task InitializeAsync()
    {
        lots = database.Open();
        app = MesApi.Create(lots, eap, $"http://127.0.0.1:{port}", Token, r2r: r2r);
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
        r2r.Advice = new(true, new Dictionary<string, double> { ["PM2.EtchTimeS"] = 50.761, ["PM1.EtchTimeS"] = 51.2 }, "rec-1", "");
        Assert.Equal(HttpStatusCode.OK, await TrackIn());

        using var asked = JsonDocument.Parse(Assert.Single(r2r.Requests));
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
        r2r.Advice = R2rAdvice.Unavailable("connection refused");
        Assert.Equal(HttpStatusCode.OK, await TrackIn());
        Assert.False(JsonDocument.Parse(eap.Requests[0].Body).RootElement.TryGetProperty("recipeParameters", out _));
        Assert.Contains("recipe defaults used", Assert.Single(lots.History("LOT-0001"), h => h.Action == "R2R_UNAVAILABLE").Detail);
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
    }

    [Fact]
    public async Task Uncontrolled_step_adds_no_parameters()
    {
        Assert.Equal(HttpStatusCode.OK, await TrackIn());
        Assert.False(JsonDocument.Parse(eap.Requests[0].Body).RootElement.TryGetProperty("recipeParameters", out _));
        Assert.DoesNotContain(lots.History("LOT-0001"), h => h.Action.StartsWith("R2R", StringComparison.Ordinal));
    }

    [Fact]
    public void R2r_alarm_signal_places_an_out_of_spec_hold_and_warnings_only_go_to_history()
    {
        // 哪些 R2R 事件要通知 MES、摘要怎麼寫由 R2R 服務決定（services/r2r/r2r_service.py 的 lot_signal_for）
        var intake = new EventIntake(lots, (_, _) => { });
        intake.Apply("eap.etch.ETCH-DEMO-01",
            JsonSerializer.Serialize(new { eventId = "e1", kind = "PROCESS_STARTED", equipmentId = "ETCH-DEMO-01", lotId = "LOT-0001" }));
        var signals = new LotSignalIntake(lots, Signals.Sources, (_, _) => { });
        const string summary = "PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50";
        Assert.True(signals.Apply("r2r", Signals.Json("a1", "R2R", LotService.R2rHoldReason, kind: "R2R_ALARM", waferId: "LOT-0001-03", summary: summary)));
        Assert.False(signals.Apply("r2r", Signals.Json("a1", "R2R", LotService.R2rHoldReason, kind: "R2R_ALARM"))); // 重送
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal((LotService.R2rHoldReason, "R2R", summary), (hold.ReasonCode, hold.Source, hold.Comment));
        Assert.True(signals.Apply("r2r", Signals.Json("w1", "R2R", LotService.R2rHoldReason, action: "RECORD", kind: "R2R_WARNING")));
        Assert.Single(lots.Holds("LOT-0001"));
        Assert.Contains(lots.History("LOT-0001"), h => h.Action == "R2R_WARNING");
    }
    private sealed class FakeAdvisor : IR2rAdvisor
    {
        public List<string> Requests { get; } = [];
        public R2rAdvice Advice { get; set; } = new(true, new Dictionary<string, double>(), "rec-2", "");

        public Task<R2rAdvice> RecommendAsync(Lot lot, RouteStep step, CancellationToken cancellation)
        {
            Requests.Add(JsonSerializer.Serialize(R2rPayload.Request(lot, step)));
            return Task.FromResult(Advice);
        }
    }
}
