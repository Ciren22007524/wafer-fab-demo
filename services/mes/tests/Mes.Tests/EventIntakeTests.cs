using System.Text.Json;
using Mes.Api;

namespace Mes.Tests;

public sealed class EventIntakeTests : IDisposable
{
    private readonly TempDatabase database = new();
    private readonly LotService lots;
    private readonly List<string> logged = [];

    public EventIntakeTests()
    {
        lots = database.Open();
        lots.CreateLot(new CreateLotRequest("LOT-0001", "FOUP-0001", null, 3, null, null));
    }

    public void Dispose() => database.Dispose();

    private void Log(string name, Dictionary<string, object?> _)
    {
        lock (logged)
            logged.Add(name);
    }

    private EventIntake Intake() => new(lots, Log);

    private static string EapEvent(string id, string kind) =>
        JsonSerializer.Serialize(new { eventId = id, epoch = "e", seq = 1, equipmentId = "ETCH-DEMO-01", kind, lotId = "LOT-0001", ppid = "ET-DEMO-A" });

    [Fact]
    public void Applies_eap_events()
    {
        var apply = AmqpConsumer.ForEapEvents(Intake(), Log);
        var body = EapEvent("e1", "PROCESS_STARTED");
        Assert.False(apply(new AmqpMessage("fdc.etch.ETCH-DEMO-01", body, null, null)));
        Assert.True(apply(new AmqpMessage("eap.etch.ETCH-DEMO-01", body, null, null)));
        Assert.Equal(LotState.Running, lots.GetLot("LOT-0001")!.State);
        Assert.False(apply(new AmqpMessage("eap.etch.ETCH-DEMO-01", body, null, null)));
    }

    [Fact]
    public void Bad_messages_are_skipped()
    {
        var intake = Intake();
        Assert.False(intake.Apply("eap.etch.ETCH-DEMO-01", "{oops"));
        Assert.False(intake.Apply("eap.etch.ETCH-DEMO-01", "[1,2]"));
        Assert.False(intake.Apply("eap.etch.ETCH-DEMO-01", """{"kind":"PROCESS_STARTED"}"""));
        Assert.Contains("mes.bad_message", logged);
        Assert.Equal(LotState.Waiting, lots.GetLot("LOT-0001")!.State);
    }
}
