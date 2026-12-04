using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Microsoft.Extensions.Options;
using Secs4Net;

namespace Eap.Tests;

/// <summary>同一個 process 內起真實的 HSMS Passive（模擬機台）與 Active（EAP），透過 TCP 通訊。</summary>
public sealed class HsmsIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly int port = FreePort();
    private readonly SecsLog eapLog = new("eap", TextWriter.Null, capture: true);
    private readonly SecsLog equipmentLog = new("equipment", TextWriter.Null, capture: true);
    private readonly CancellationTokenSource stopping = new();
    private EquipmentServer? equipment;
    private EquipmentLink link = null!;
    private Task running = Task.CompletedTask;

    private EapOptions Options(TimeSpan? t3 = null) => new()
    {
        EquipmentHost = "127.0.0.1", EquipmentPort = port, HeartbeatInterval = TimeSpan.FromMilliseconds(200),
        ReconnectInitial = TimeSpan.FromMilliseconds(100), ReconnectMax = TimeSpan.FromMilliseconds(400),
        LinkTestInterval = TimeSpan.FromSeconds(1), T3 = t3 ?? TimeSpan.FromSeconds(2),
    };

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var value = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return value;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    private void StartEquipment(EquipmentState? state = null)
    {
        equipment = new EquipmentServer(port, equipmentLog, "127.0.0.1", state);
        equipment.Start();
    }

    private void StartEap(EapOptions? options = null)
    {
        link = new EquipmentLink(options ?? Options(), eapLog);
        running = Task.Run(() => link.RunAsync(stopping.Token));
    }

    private static IEnumerable<JsonElement> Events(SecsLog log, string name) =>
        log.Captured.Select(d => d.RootElement).Where(e => e.GetProperty("event").GetString() == name);

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what);
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Connects_and_runs_S1F13_S1F17_S1F3_then_heartbeats()
    {
        StartEquipment(new EquipmentState { CurrentPpid = "ET-DEMO-A" });
        StartEap();
        var status = await link.WaitOnlineAsync().WaitAsync(Wait);

        Assert.Equal(ControlState.OnlineRemote, status.ControlState);
        Assert.Equal(ProcessState.Idle, status.ProcessState);
        Assert.Equal("ET-DEMO-A", status.CurrentPpid);
        Assert.Equal(60.0f, status.ChuckTemperature);
        Assert.True(equipment!.State.Communicating);

        await Until(() => Events(eapLog, "secs.message").Count(m => m.GetProperty("sxfy").GetString() == "S1F2") >= 2, "two S1F1 heartbeats");
        var messages = Events(eapLog, "secs.message").ToArray();
        // 送出順序固定；回覆用 SystemBytes 對應（loopback 上回覆的日誌偶爾比送出的日誌早一行，不能只看日誌順序）。
        string Dir(JsonElement m) => m.GetProperty("dir").GetString()!;
        string Sxfy(JsonElement m) => m.GetProperty("sxfy").GetString()!;
        var sent = messages.Where(m => Dir(m) == "out").Take(3).ToArray();
        Assert.Equal(["S1F13", "S1F17", "S1F3"], sent.Select(Sxfy));
        foreach (var (outgoing, reply) in sent.Zip(["S1F14", "S1F18", "S1F4"]))
            Assert.Contains(messages, m => Dir(m) == "in" && Sxfy(m) == reply
                && m.GetProperty("systemBytes").GetInt32() == outgoing.GetProperty("systemBytes").GetInt32());
        foreach (var reply in messages.Where(m => m.GetProperty("dir").GetString() == "in"))
        {
            // loopback 上回覆偶爾比 Secs4Net 呼叫 MessageOut 還早到，這時沒有送出時間可算，elapsedMs 為 null。
            if (reply.GetProperty("elapsedMs").ValueKind == JsonValueKind.Number)
                Assert.True(reply.GetProperty("elapsedMs").GetDouble() >= 0);
            Assert.Contains(reply.GetProperty("sxfy").GetString()!, reply.GetProperty("sml").GetString());
        }
        Assert.Contains(messages, m => m.GetProperty("elapsedMs").ValueKind == JsonValueKind.Number);
        var request = messages.First(m => m.GetProperty("sxfy").GetString() == "S1F13");
        var response = messages.First(m => m.GetProperty("sxfy").GetString() == "S1F14");
        Assert.Equal(request.GetProperty("systemBytes").GetInt32(), response.GetProperty("systemBytes").GetInt32());
    }

    [Fact]
    public async Task Unrecognized_function_and_stream_are_answered_with_S9()
    {
        StartEquipment();
        StartEap();
        await link.WaitOnlineAsync().WaitAsync(Wait);

        var function = await Assert.ThrowsAsync<SecsException>(() => link.SendAsync(new SecsMessage(1, 99, true) { Name = "Unknown" }));
        Assert.Equal((byte)9, function.SecsMessage!.S);
        Assert.Equal((byte)5, function.SecsMessage.F);
        var stream = await Assert.ThrowsAsync<SecsException>(() => link.SendAsync(new SecsMessage(64, 1, true)));
        Assert.Equal((byte)3, stream.SecsMessage!.F);

        Assert.Contains(Events(equipmentLog, "equipment.handled"), e => e.GetProperty("outcome").GetString()!.StartsWith("S9F5"));
        Assert.Contains(Events(eapLog, "secs.transaction_failed"), e => e.GetProperty("reply").GetString() == "S9F5");
        // S9 之後連線仍維持 online，心跳繼續。
        Assert.True(link.IsOnline);
    }

    [Fact]
    public async Task Reconnects_and_redoes_handshake_after_equipment_restart()
    {
        StartEquipment();
        StartEap();
        await link.WaitOnlineAsync().WaitAsync(Wait);
        Assert.Equal(1, link.OnlineCount);

        await equipment!.DisposeAsync();
        await Until(() => !link.IsOnline, "EAP notices the equipment went away");
        await Until(() => Events(eapLog, "eap.reconnect_wait").Count() >= 2, "EAP retries while equipment is down");

        StartEquipment();
        await Until(() => link.OnlineCount == 2, "EAP online again");
        Assert.True(equipment.State.Communicating);
        Assert.Equal(ControlState.OnlineRemote, equipment.State.ControlState);
        // 重連後重新從 S1F13 開始完整交握。
        Assert.Equal(2, Events(eapLog, "secs.message").Count(m => m.GetProperty("sxfy").GetString() == "S1F13" && m.GetProperty("dir").GetString() == "out"));
    }

    [Fact]
    public async Task Connects_when_equipment_host_is_a_name()
    {
        // Docker Compose 傳的是服務名稱（equipment），不是 IP；secs4net 只吃 IP，要先解析。
        StartEquipment();
        StartEap(Options() with { EquipmentHost = "localhost" });
        await link.WaitOnlineAsync().WaitAsync(Wait);

        Assert.True(equipment!.State.Communicating);
    }

    [Fact]
    public async Task Unresolvable_host_retries_instead_of_crashing()
    {
        StartEap(Options() with { EquipmentHost = "no-such-equipment.invalid" });
        await Until(() => Events(eapLog, "eap.resolve_failed").Count() >= 2, "two failed lookups");

        Assert.NotEmpty(Events(eapLog, "eap.reconnect_wait"));
        Assert.False(running.IsCompleted);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("::1", "::1")]
    [InlineData("localhost", "127.0.0.1")]
    public async Task Resolve_returns_an_ip_address(string host, string expected)
    {
        Assert.Equal(expected, await EquipmentLink.ResolveAsync(host));
    }

    [Fact]
    public async Task Resolve_returns_null_for_unknown_host()
    {
        Assert.Null(await EquipmentLink.ResolveAsync("no-such-equipment.invalid"));
    }

    [Fact]
    public async Task Reconnect_wait_doubles_up_to_the_limit_without_equipment()
    {
        StartEap();
        await Until(() => Events(eapLog, "eap.reconnect_wait").Count() >= 5, "five reconnect attempts");
        var delays = Events(eapLog, "eap.reconnect_wait").Take(5).Select(e => e.GetProperty("delayMs").GetInt32());
        Assert.Equal([100, 200, 400, 400, 400], delays);
    }

    [Fact]
    public async Task T3_timeout_is_logged_and_triggers_reconnect()
    {
        // 只做 HSMS select、從不回覆 SECS 訊息的機台。
        var silentOptions = Microsoft.Extensions.Options.Options.Create(new SecsGemOptions { IsActive = false, IpAddress = "127.0.0.1", Port = port });
        var silentLog = new SecsLog("silent", TextWriter.Null);
        await using var silent = new HsmsConnection(silentOptions, silentLog);
        using var silentGem = new SecsGem(silentOptions, silent, silentLog);
        silent.Start(stopping.Token);

        StartEap(Options(t3: TimeSpan.FromMilliseconds(500)));
        await Until(() => Events(eapLog, "secs.t3_timeout").Any(), "T3 timeout");
        var timeout = Events(eapLog, "secs.t3_timeout").First();
        Assert.Equal("S1F13", timeout.GetProperty("sxfy").GetString());
        Assert.Equal(500, timeout.GetProperty("t3Ms").GetInt32());
        Assert.Equal(JsonValueKind.Null, timeout.GetProperty("reply").ValueKind);
        await Until(() => Events(eapLog, "eap.reconnect_wait").Any(), "reconnect after T3");
        Assert.Equal(0, link.OnlineCount);
    }

    public async Task DisposeAsync()
    {
        await stopping.CancelAsync();
        await running.WaitAsync(Wait);
        if (equipment is not null)
            await equipment.DisposeAsync();
        stopping.Dispose();
    }
}
