using Eap.Contracts;
using Eap.Host;
using Equipment.Simulator;
using Secs4Net;
using static Secs4Net.Item;

namespace Eap.Tests;

/// <summary>機台端訊息處理（不經 socket）。</summary>
public class EquipmentHandlerTests
{
    private static EquipmentHandler Communicating() => new(new EquipmentState { Communicating = true });

    [Fact]
    public void Messages_before_S1F13_are_aborted_with_SxF0()
    {
        var handler = new EquipmentHandler(new EquipmentState());
        var result = handler.Handle(new SecsMessage(1, 3, true) { SecsItem = L() }, 7, 0);
        Assert.Equal((byte)1, result.Reply!.S);
        Assert.Equal((byte)0, result.Reply.F);
        Assert.Null(result.S9);

        var established = handler.Handle(new SecsMessage(1, 13, true) { SecsItem = L() }, 8, 0);
        Assert.Equal((byte)14, established.Reply!.F);
        Assert.Equal(CommAck.Accepted, established.Reply.SecsItem![0].FirstValue<byte>());
        Assert.Equal(EquipmentInfo.ModelName, established.Reply.SecsItem[1][0].GetString());
        Assert.True(handler.State.Communicating);
    }

    [Fact]
    public void S1F17_goes_online_and_reports_already_online_the_second_time()
    {
        var handler = Communicating();
        Assert.Equal(ControlState.EquipmentOffline, handler.State.ControlState);
        Assert.Equal(OnlineAck.Accepted, handler.Handle(new SecsMessage(1, 17, true), 1, 0).Reply!.SecsItem!.FirstValue<byte>());
        Assert.Equal(ControlState.OnlineRemote, handler.State.ControlState);
        Assert.Equal(OnlineAck.AlreadyOnline, handler.Handle(new SecsMessage(1, 17, true), 2, 0).Reply!.SecsItem!.FirstValue<byte>());
    }

    [Fact]
    public void S1F3_with_empty_list_returns_all_svids_that_the_host_can_parse()
    {
        var handler = Communicating();
        handler.State.ControlState = ControlState.OnlineRemote;
        handler.State.CurrentPpid = "ET-DEMO-A";
        handler.State.LotId = "SIM-LOT";
        var reply = handler.Handle(new SecsMessage(1, 3, true) { SecsItem = L() }, 3, 0).Reply!;
        Assert.Equal((byte)4, reply.F);
        var status = EquipmentLink.ParseStatus(reply);
        Assert.Equal(new EquipmentStatus(ControlState.OnlineRemote, ProcessState.Idle, "ET-DEMO-A", 60.0f, "SIM-LOT"), status);
    }

    [Fact]
    public void S1F3_returns_requested_svids_in_order_and_zero_length_for_unknown()
    {
        var reply = Communicating().Handle(new SecsMessage(1, 3, true) { SecsItem = L(U4(Svid.ChuckTemperature), U4(9999), U4(Svid.ControlState)) }, 4, 0).Reply!;
        var items = reply.SecsItem!.Items;
        Assert.Equal(3, items.Length);
        Assert.Equal(SecsFormat.F4, items[0].Format);
        Assert.Equal(SecsFormat.List, items[1].Format);
        Assert.Equal(0, items[1].Count);
        Assert.Equal((byte)ControlState.EquipmentOffline, items[2].FirstValue<byte>());
    }

    [Theory]
    [InlineData(1, 99, 5)]
    [InlineData(2, 99, 5)]
    [InlineData(64, 1, 3)]
    public void Unsupported_messages_send_S9_with_original_header(byte stream, byte function, byte expected)
    {
        var result = Communicating().Handle(new SecsMessage(stream, function, true), 0x01020304, 0x0007);
        Assert.Null(result.Reply);
        Assert.Equal((byte)9, result.S9!.S);
        Assert.Equal(expected, result.S9.F);
        Assert.False(result.S9.ReplyExpected);
        var header = result.S9.SecsItem!.GetMemory<byte>().ToArray();
        Assert.Equal(new byte[] { 0x00, 0x07, (byte)(stream | 0x80), function, 0, 0, 1, 2, 3, 4 }, header);
    }

    [Fact]
    public void ParseStatus_rejects_wrong_shape_or_format()
    {
        Assert.Throws<HandshakeException>(() => EquipmentLink.ParseStatus(new SecsMessage(1, 4, false) { SecsItem = L(U1(5)) }));
        Assert.Throws<HandshakeException>(() => EquipmentLink.ParseStatus(new SecsMessage(1, 4, false)
        {
            SecsItem = L(U4(5), U1(0), A(""), F4(1), A("")),
        }));
        Assert.Throws<HandshakeException>(() => EquipmentLink.ParseStatus(new SecsMessage(1, 4, false)
        {
            SecsItem = L(U1(9), U1(0), A(""), F4(1), A("")),
        }));
    }
}
