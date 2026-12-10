using System.Text.Json;
using Mes.Api;

namespace Mes.Tests;

/// <summary>批次訊號的通用格式與來源對應表（contracts/lot-signals.md）。</summary>
public sealed class LotSignalTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly LotService lots;
    private readonly List<(string Name, Dictionary<string, object?> Fields)> logged = [];
    private readonly LotSignalIntake intake;

    public LotSignalTests()
    {
        lots = database.Open();
        lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
        intake = new LotSignalIntake(lots, Signals.Sources, (name, fields) => { lock (logged) logged.Add((name, fields)); });
    }

    public void Dispose() => database.Dispose();

    private string? Rejected() => logged.LastOrDefault(l => l.Name == "mes.signal_rejected").Fields?["reason"] as string;

    [Fact]
    public void Hold_signal_places_a_hold_with_the_senders_summary()
    {
        Assert.True(intake.Apply("fdc", Signals.Json("f1", "FDC", "FDC_OOC", summary: "PM1 chamberPressure 45 mTorr")));
        var hold = Assert.Single(lots.Holds("LOT-0001"));
        Assert.Equal(("FDC_OOC", "FDC", "LOT-0001-02", "f1", "PM1 chamberPressure 45 mTorr"),
            (hold.ReasonCode, hold.Source, hold.WaferId, hold.RefId, hold.Comment));
        Assert.Contains(logged, l => l.Name == "mes.signal");
    }

    [Fact]
    public void Record_only_goes_to_history_and_a_second_hold_with_the_same_reason_is_not_created()
    {
        Assert.True(intake.Apply("fdc", Signals.Json("w1", "FDC", "FDC_OOC", action: "RECORD", kind: "FDC_WARNING")));
        Assert.Empty(lots.Holds("LOT-0001"));
        Assert.Contains(lots.History("LOT-0001"), h => h.Action == "FDC_WARNING" && h.Source == "FDC");
        Assert.True(intake.Apply("fdc", Signals.Json("a1", "FDC", "FDC_OOC")));
        Assert.True(intake.Apply("fdc", Signals.Json("a2", "FDC", "FDC_OOC")));
        Assert.Single(lots.Holds("LOT-0001"));
        Assert.False(intake.Apply("fdc", Signals.Json("a2", "FDC", "FDC_OOC"))); // 重送
    }

    [Theory]
    [InlineData(null, "FDC", "FDC_OOC", "unverified_sender")]
    [InlineData("yield", "FDC", "FDC_OOC", "source_mismatch")]          // 冒充別的來源
    [InlineData("fdc", "FDC", "YIELD_PATTERN", "reason_not_allowed")]   // 用別人的原因碼
    [InlineData("mcp", "MCP", "FDC_OOC", "reason_not_allowed")]         // 不在對應表
    public void Rejects_senders_and_reasons_outside_the_map(string? sender, string source, string reason, string expected)
    {
        Assert.False(intake.Apply(sender, Signals.Json("s1", source, reason)));
        Assert.Equal(expected, Rejected());
        Assert.Empty(lots.Holds("LOT-0001"));
    }

    [Theory]
    [InlineData("""{"signalId":"s1","source":"FDC","kind":"K","action":"PAUSE","reasonCode":"FDC_OOC","lotId":"LOT-0001"}""", "action")]
    [InlineData("""{"signalId":"s1","source":"FDC","kind":"K","action":"HOLD_LOT","reasonCode":"fdc","lotId":"LOT-0001"}""", "reasonCode")]
    [InlineData("""{"signalId":"s1","source":"FDC","kind":"K","action":"HOLD_LOT","reasonCode":"FDC_OOC"}""", "missing_field")]
    [InlineData("""{"source":"FDC","kind":"K","action":"HOLD_LOT","reasonCode":"FDC_OOC","lotId":"LOT-0001"}""", "signalId")]
    [InlineData("[1]", "not_an_object")]
    public void Rejects_bad_format(string payload, string expected)
    {
        Assert.False(intake.Apply("fdc", payload));
        Assert.Equal(expected, Rejected());
    }

    [Fact]
    public void Bad_json_and_unknown_lots_are_skipped()
    {
        Assert.False(intake.Apply("fdc", "{oops"));
        Assert.Contains(logged, l => l.Name == "mes.bad_message");
        Assert.False(intake.Apply("fdc", Signals.Json("s1", "FDC", "FDC_OOC", lotId: "LOT-9999")));
        Assert.False(intake.Apply("fdc", Signals.Json("s2", "FDC", "FDC_OOC", summary: new string('x', LotSignal.MaxSummary + 1))));
        Assert.Equal("summary", Rejected());
    }

    [Fact]
    public void Sender_comes_from_the_transitional_mqtt_topic()
    {
        Assert.Equal("fdc", LotSignalIntake.SenderFromTopic("fab/mes/fdc/lot-signal"));
        Assert.Null(LotSignalIntake.SenderFromTopic("fab/mes//lot-signal"));
        Assert.Null(LotSignalIntake.SenderFromTopic("fab/etch/ETCH-DEMO-01/fdc"));
        Assert.Null(LotSignalIntake.SenderFromTopic("fab/mes/fdc/lot-signal/x"));
    }

    [Fact]
    public void Sources_file_parses_and_rejects_bad_codes()
    {
        var sources = LotSignalSources.Parse("""{"fdc": ["FDC_OOC"], "Yield": ["YIELD_PATTERN", "YIELD_OTHER"]}""");
        Assert.True(sources.Allows("FDC", "FDC_OOC"));
        Assert.True(sources.Allows("yield", "YIELD_OTHER"));
        Assert.False(sources.Allows("fdc", "YIELD_PATTERN"));
        Assert.Throws<ArgumentException>(() => LotSignalSources.Parse("""{"fdc": ["bad"]}"""));
        Assert.Throws<FormatException>(() => LotSignalSources.Parse("""{"fdc": "FDC_OOC"}"""));
        Assert.Throws<FormatException>(() => LotSignalSources.Parse("[]"));
    }

    [Fact]
    public void Shipped_sources_file_matches_the_test_map()
    {
        // lot-signal-sources.json 隨 Mes.Api 複製到輸出目錄
        var shipped = LotSignalSources.Load(Path.Combine(AppContext.BaseDirectory, LotSignalSources.DefaultFile));
        Assert.Equal(Signals.Sources.Senders.Order(), shipped.Senders.Order());
        foreach (var (sender, reason) in new[] { ("fdc", "FDC_OOC"), ("yield", "YIELD_PATTERN"), ("r2r", "R2R_OOS") })
            Assert.True(shipped.Allows(sender, reason));
    }

    [Fact]
    public void Parse_keeps_optional_fields()
    {
        var (signal, error) = LotSignal.Parse(Signals.Json("f1", "FDC", "FDC_OOC"));
        Assert.Null(error);
        Assert.Equal(("f1", "PM1", "ETCH-DEMO-01", "f1"), (signal!.SignalId, signal.Chamber, signal.EquipmentId, signal.SourceEventId));
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(Signals.Json("x", "FDC", "FDC_OOC")).RootElement.ValueKind);
    }
}
