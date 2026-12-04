using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using CanToolBox.Adapters.GsUsb;
using CanToolBox.Adapters.Kvaser;
using CanToolBox.Adapters.Pcan;
using CanToolBox.Adapters.Plin;
using CanToolBox.Adapters.Vector;
using CanToolBox.Core;

namespace CanToolBox.Tests;

/// <summary>Without the vendor driver the adapter must hide itself quietly, never crash.</summary>
public class AdapterAvailabilityTests
{
    public static TheoryData<IBusAdapter> VendorAdapters => [new PcanAdapter(), new KvaserAdapter(), new VectorAdapter(), new GsUsbAdapter(), new PlinAdapter()];

    [Theory]
    [MemberData(nameof(VendorAdapters))]
    public async Task MissingDriverMeansUnavailableWithAReason(IBusAdapter adapter)
    {
        if (adapter.IsAvailable)
        {
            await adapter.EnumerateAsync(); // installed here: listing must still work
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(adapter.UnavailableReason));
        Assert.Empty(await adapter.EnumerateAsync());
    }
}

public class PcanTests
{
    private static BusConfig Config(int nominal, bool fd = false, int data = 2_000_000) =>
        new() { NominalBitrate = nominal, FdEnabled = fd, DataBitrate = data };

    [Fact]
    public unsafe void StructuresHaveTheHeaderSizes()
    {
        Assert.Equal(16, sizeof(PcanNative.Msg));
        Assert.Equal(72, sizeof(PcanNative.MsgFd));
        Assert.Equal(8, sizeof(PcanNative.Timestamp));
        Assert.Equal(52, sizeof(PcanNative.ChannelInformation));
        Assert.Equal(44, (int)Marshal.OffsetOf<PcanNative.ChannelInformation>(nameof(PcanNative.ChannelInformation.DeviceId)));
    }

    [Fact]
    public void TimestampAddsUpAllThreeParts()
    {
        var ts = new PcanNative.Timestamp { Millis = 1500, MillisOverflow = 1, Micros = 250 };
        Assert.Equal(250UL + 1_500_000UL + (1000UL << 32), ts.TotalMicroseconds);
    }

    [Theory]
    [InlineData(500_000, 0x001C)]
    [InlineData(125_000, 0x031C)]
    [InlineData(83_333, 0x852B)]
    public void PredefinedClassicTimings(int bitrate, int btr) => Assert.Equal(btr, PcanTiming.Btr0Btr1(Config(bitrate)));

    [Fact]
    public void OtherClassicBitratesAreComputedForTheSja1000()
    {
        ushort btr = PcanTiming.Btr0Btr1(Config(200_000));
        int brp = ((btr >> 8) & 0x3F) + 1;
        int tseg1 = (btr & 0x0F) + 1;
        int tseg2 = ((btr >> 4) & 0x07) + 1;
        Assert.Equal(200_000, 8_000_000 / (brp * (1 + tseg1 + tseg2)));
    }

    [Fact]
    public void FdBitrateStringHitsBothRates()
    {
        string text = PcanTiming.FdBitrate(Config(500_000, fd: true, data: 2_000_000));
        Dictionary<string, int> v = text.Split(',').Select(p => p.Trim().Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1]));
        Assert.Equal(80, v["f_clock_mhz"]);
        Assert.Equal(500_000, 80_000_000 / (v["nom_brp"] * (1 + v["nom_tseg1"] + v["nom_tseg2"])));
        Assert.Equal(2_000_000, 80_000_000 / (v["data_brp"] * (1 + v["data_tseg1"] + v["data_tseg2"])));
        Assert.InRange(v["data_tseg1"], 1, 32);
    }

    [Fact]
    public void MessagesMapBothWays()
    {
        CanFrame fd = CanFrame.Fd(0x1ABCDEF, Enumerable.Range(0, 12).Select(i => (byte)i).ToArray(), extended: true);
        PcanNative.MsgFd native = PcanChannel.ToNativeFd(fd);
        Assert.Equal(PcanNative.MsgExtended | PcanNative.MsgFdFlag | PcanNative.MsgBrs, native.MsgType);
        Assert.Equal(9, native.Dlc);
        Assert.True(PcanChannel.MapMessage(native.Id, native.MsgType, native.Dlc, native.Data, true).ContentEquals(fd));

        CanFrame echo = PcanChannel.MapMessage(0x123, PcanNative.MsgEcho, 2, new byte[] { 1, 2, 0, 0, 0, 0, 0, 0 }, false);
        Assert.Equal(FrameDirection.TxEcho, echo.Direction);
        Assert.True(PcanChannel.MapMessage(0, PcanNative.MsgErrFrame, 4, new byte[8], false).IsError);

        CanFrame rtr = CanFrame.Remote(0x7FF, 3);
        PcanNative.Msg classic = PcanChannel.ToNative(rtr);
        Assert.Equal(PcanNative.MsgRtr, classic.MsgType);
        Assert.Equal(3, classic.Len);
    }

    [Fact]
    public void StatusBitsBecomeBusStates()
    {
        Assert.Equal(BusState.ErrorActive, PcanChannel.StateOf(PcanNative.Ok));
        Assert.Equal(BusState.ErrorWarning, PcanChannel.StateOf(PcanNative.BusHeavy));
        Assert.Equal(BusState.ErrorPassive, PcanChannel.StateOf(PcanNative.BusPassive));
        Assert.Equal(BusState.BusOff, PcanChannel.StateOf(PcanNative.BusOff | PcanNative.BusPassive));
    }

    [Fact]
    public void ChannelInformationDescribesTheDevice()
    {
        var info = new PcanNative.ChannelInformation { ChannelHandle = 0x51, ControllerNumber = 1, DeviceFeatures = PcanNative.FeatureFdCapable, DeviceId = 7, ChannelCondition = PcanNative.ConditionAvailable };
        Encoding.ASCII.GetBytes("PCAN-USB FD").CopyTo(info.DeviceName);
        DeviceInfo d = PcanAdapter.Describe(info);
        Assert.Equal("51", d.DeviceId);
        Assert.Equal("PCAN-USB FD CAN2 (device 7)", d.DisplayName);
        Assert.True(d.Capabilities.SupportsFd);
    }
}

public class KvaserTests
{
    [Fact]
    public void FdLengthsAreBytesAndTxAckIsAnEcho()
    {
        byte[] data = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        CanFrame? f = KvaserChannel.FromNative(0x100, 12, KvaserNative.MsgStd | KvaserNative.FdMsgFdf | KvaserNative.FdMsgBrs | KvaserNative.MsgTxAck, data);
        Assert.NotNull(f);
        Assert.Equal(FrameFormat.Fd, f.Format);
        Assert.Equal(12, f.Length);
        Assert.True(f.BitRateSwitch);
        Assert.Equal(FrameDirection.TxEcho, f.Direction);

        Assert.True(KvaserChannel.FromNative(0, 0, KvaserNative.MsgErrorFrame, data)!.IsError);
        Assert.Null(KvaserChannel.FromNative(0x100, 1, KvaserNative.MsgStd | KvaserNative.MsgTxRq, data));
        Assert.True(KvaserChannel.FromNative(0x1FFFFFFF, 2, KvaserNative.MsgExt | KvaserNative.MsgRtr, data)!.IsRemote);
    }

    [Fact]
    public void FramesBecomeCanlibArguments()
    {
        (int id, uint dlc, uint flags) = KvaserChannel.ToNative(CanFrame.Fd(0x12345, new byte[20], extended: true));
        Assert.Equal(0x12345, id);
        Assert.Equal(20u, dlc);
        Assert.Equal(KvaserNative.MsgExt | KvaserNative.FdMsgFdf | KvaserNative.FdMsgBrs, flags);
    }

    [Fact]
    public void ClassicUsesPredefinedRatesAndFdComputesSegments()
    {
        Assert.Equal(KvaserNative.Bitrate500K, KvaserTiming.Nominal(new BusConfig { NominalBitrate = 500_000 }).Freq);

        var fd = new BusConfig { NominalBitrate = 500_000, FdEnabled = true, DataBitrate = 2_000_000 };
        (int freq, uint t1, uint t2, uint sjw) = KvaserTiming.Nominal(fd);
        Assert.Equal(500_000, freq);
        Assert.Equal(0u, 80_000_000 % (500_000 * (1 + t1 + t2)));
        Assert.InRange(sjw, 1u, t2);
        (int dFreq, uint d1, uint d2, _) = KvaserTiming.Data(fd);
        Assert.Equal(2_000_000, dFreq);
        Assert.Equal(0u, 80_000_000 % (2_000_000 * (1 + d1 + d2)));
    }

    [Fact]
    public void StatusFlagsBecomeBusStates()
    {
        Assert.Equal(BusState.BusOff, KvaserChannel.StateOf(KvaserNative.StatBusOff));
        Assert.Equal(BusState.ErrorPassive, KvaserChannel.StateOf(KvaserNative.StatErrorPassive));
        Assert.Equal(BusState.ErrorActive, KvaserChannel.StateOf(0x08));
    }
}

public class VectorTests
{
    [Fact]
    public unsafe void StructuresHaveTheHeaderSizes()
    {
        Assert.Equal(48, sizeof(VectorNative.Event));
        Assert.Equal(128, sizeof(VectorNative.CanRxEvent));
        Assert.Equal(88, sizeof(VectorNative.CanTxEvent));
        Assert.Equal(40, sizeof(VectorNative.CanFdConf));
    }

    [Fact]
    public void DriverConfigChannelsAreRead()
    {
        byte[] config = new byte[VectorNative.DriverConfigChannelsOffset + (2 * VectorNative.ChannelConfigSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(config.AsSpan(4), 2);
        void Channel(int i, string name, byte index, uint caps, uint bus, uint serial)
        {
            Span<byte> c = config.AsSpan(VectorNative.DriverConfigChannelsOffset + (i * VectorNative.ChannelConfigSize), VectorNative.ChannelConfigSize);
            Encoding.ASCII.GetBytes(name).CopyTo(c);
            c[32] = 57; // VN1630
            c[41] = index;
            BinaryPrimitives.WriteUInt64LittleEndian(c[42..], 1UL << index);
            BinaryPrimitives.WriteUInt32LittleEndian(c[50..], caps);
            BinaryPrimitives.WriteUInt32LittleEndian(c[54..], bus);
            BinaryPrimitives.WriteUInt32LittleEndian(c[147..], serial);
            Encoding.ASCII.GetBytes("On board CAN 1051cap").CopyTo(c[155..]);
        }

        Channel(0, "VN1630A Channel 1", 0, VectorNative.ChannelCanFdIsoSupport, VectorNative.BusActiveCapCan | 1, 12345);
        Channel(1, "VN1630A Channel 2", 1, 0, VectorNative.BusActiveCapCan, 12345);

        IReadOnlyList<VectorNative.ChannelConfig> channels = VectorNative.ParseDriverConfig(config);
        Assert.Equal(2, channels.Count);
        Assert.Equal("VN1630A Channel 2", channels[1].Name);
        Assert.Equal(2UL, channels[1].ChannelMask);
        Assert.Equal("On board CAN 1051cap", channels[0].TransceiverName);

        DeviceInfo d = VectorAdapter.Describe(channels[0]);
        Assert.Equal("VN1630A Channel 1, S/N 12345", d.DisplayName);
        Assert.True(d.Capabilities.SupportsFd);
        Assert.Equal("0x1", d.Properties["mask"]);
    }

    [Fact]
    public void FdEventsMapBothWays()
    {
        CanFrame fd = CanFrame.Fd(0x18DAF110, Enumerable.Range(0, 64).Select(i => (byte)i).ToArray(), extended: true);
        VectorNative.CanTxEvent tx = VectorChannel.ToTxEvent(fd);
        Assert.Equal(VectorNative.TagTxMsg, tx.Tag);
        Assert.Equal(0x18DAF110u | VectorNative.ExtMsgId, tx.CanId);
        Assert.Equal(15, tx.Dlc);

        var rx = new VectorNative.CanRxEvent { Tag = VectorNative.TagTxOk, CanId = tx.CanId, MsgFlags = VectorNative.RxFlagEdl | VectorNative.RxFlagBrs, Dlc = tx.Dlc };
        ((ReadOnlySpan<byte>)tx.Data).CopyTo(rx.Data);
        CanFrame? back = VectorChannel.FromRxEvent(rx);
        Assert.NotNull(back);
        Assert.True(back.ContentEquals(fd));
        Assert.Equal(FrameDirection.TxEcho, back.Direction);

        Assert.True(VectorChannel.FromRxEvent(new VectorNative.CanRxEvent { Tag = VectorNative.TagRxError, ErrorCode = 3 })!.IsError);
        Assert.Null(VectorChannel.FromRxEvent(new VectorNative.CanRxEvent { Tag = VectorNative.TagTxRequest }));
    }

    [Fact]
    public void ClassicEventsMapBothWays()
    {
        CanFrame frame = CanFrame.Classic(0x7DF, new byte[] { 2, 1, 0 });
        VectorNative.Event ev = VectorChannel.ToEvent(frame);
        ev.Tag = VectorNative.TagReceiveMsg;
        Assert.True(VectorChannel.FromEvent(ev)!.ContentEquals(frame));
        ev.MsgFlags = VectorNative.MsgFlagTxCompleted;
        Assert.Equal(FrameDirection.TxEcho, VectorChannel.FromEvent(ev)!.Direction);
        ev.MsgFlags = VectorNative.MsgFlagErrorFrame;
        Assert.True(VectorChannel.FromEvent(ev)!.IsError);
    }

    [Fact]
    public void FdConfigurationHitsTheBitrates()
    {
        VectorNative.CanFdConf c = VectorChannel.FdConfiguration(new BusConfig { NominalBitrate = 500_000, FdEnabled = true, DataBitrate = 2_000_000 });
        Assert.Equal(500_000u, c.ArbitrationBitRate);
        Assert.Equal(0u, 80_000_000 % (500_000 * (1 + c.Tseg1Abr + c.Tseg2Abr)));
        Assert.Equal(0u, 80_000_000 % (2_000_000 * (1 + c.Tseg1Dbr + c.Tseg2Dbr)));
        Assert.Equal(BusState.ErrorPassive, VectorChannel.StateOf(VectorNative.ChipStatErrorPassive));
    }
}

public class GsUsbTests
{
    [Fact]
    public void ClassicFramesRoundTripWithTimestamp()
    {
        CanFrame frame = CanFrame.Classic(0x1ABCDEF, new byte[] { 1, 2, 3 }, extended: true);
        byte[] wire = GsUsbProtocol.EncodeFrame(frame, 4, 0);
        Assert.Equal(GsUsbProtocol.ClassicFrameSize, wire.Length);
        Assert.Equal(0x81ABCDEFu, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(4)));

        byte[] echo = [.. wire, 0x40, 0x42, 0x0F, 0x00]; // device appends its timestamp: 1,000,000 µs
        GsUsbProtocol.Received r = GsUsbProtocol.DecodeFrame(echo, timestamps: true)!;
        Assert.Equal(4u, r.EchoId);
        Assert.Equal(1_000_000u, r.TimestampMicros);
        Assert.Equal(FrameDirection.TxEcho, r.Frame!.Direction);
        Assert.True(r.Frame.ContentEquals(frame));
    }

    [Fact]
    public void FdFramesCarryTheTimestampAfterSixtyFourBytes()
    {
        CanFrame frame = CanFrame.Fd(0x123, Enumerable.Range(0, 48).Select(i => (byte)i).ToArray(), errorStateIndicator: true);
        byte[] wire = GsUsbProtocol.EncodeFrame(frame, GsUsbProtocol.EchoIdRx, 1);
        Assert.Equal(GsUsbProtocol.FdFrameSize, wire.Length);
        Assert.Equal(GsUsbProtocol.FlagFd | GsUsbProtocol.FlagBrs | GsUsbProtocol.FlagEsi, wire[10]);

        byte[] rx = [.. wire, 0x10, 0x00, 0x00, 0x00];
        GsUsbProtocol.Received r = GsUsbProtocol.DecodeFrame(rx, timestamps: true)!;
        Assert.Null(r.EchoId);
        Assert.Equal(1, r.Channel);
        Assert.Equal(16u, r.TimestampMicros);
        Assert.True(r.Frame!.ContentEquals(frame));
        Assert.Equal(FrameDirection.Rx, r.Frame.Direction);
    }

    [Fact]
    public void ErrorFramesSetStateAndCounters()
    {
        byte[] data = [0, GsUsbProtocol.CrtlTxPassive, 0, 0, 0, 0, 130, 5];
        (CanFrame? frame, BusState? state, int? tec, int? rec) = GsUsbProtocol.DecodeError(GsUsbProtocol.ErrCrtl | GsUsbProtocol.ErrCnt, data);
        Assert.Null(frame); // a state change, not a bus error
        Assert.Equal(BusState.ErrorPassive, state);
        Assert.Equal(130, tec);
        Assert.Equal(5, rec);

        Assert.Equal(BusState.BusOff, GsUsbProtocol.DecodeError(GsUsbProtocol.ErrBusOff, new byte[8]).State);
        Assert.True(GsUsbProtocol.DecodeError(GsUsbProtocol.ErrProt | GsUsbProtocol.ErrBusError, new byte[8]).Frame!.IsError);
        Assert.Equal(BusState.ErrorActive, GsUsbProtocol.DecodeError(GsUsbProtocol.ErrRestarted, new byte[8]).State);
    }

    [Fact]
    public void BtConstAndBitTimingPayloads()
    {
        byte[] ext = new byte[72];
        uint[] values = [GsUsbProtocol.FeatureFd | GsUsbProtocol.FeatureHwTimestamp, 80_000_000, 2, 256, 2, 128, 128, 1, 32, 1, 1, 31, 1, 16, 16, 1, 32, 1];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(ext.AsSpan(i * 4), values[i]);
        GsUsbProtocol.BtConst bt = GsUsbProtocol.ParseBtConst(ext);
        Assert.Equal(80_000_000, bt.Nominal.ClockHz);
        Assert.Equal(256, bt.Nominal.Tseg1Max);
        Assert.NotNull(bt.Data);
        Assert.Equal(31, bt.Data.Tseg1Max);

        BitTimingSegments s = GsUsbProtocol.Segments(bt.Nominal, bt.NominalBrpInc, 500_000, 0.875, null, "nominal");
        byte[] payload = GsUsbProtocol.BitTiming(s);
        uint prop = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        uint phase1 = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4));
        Assert.Equal((uint)s.Tseg1, prop + phase1);
        Assert.Equal((uint)s.Brp, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16)));
    }

    [Fact]
    public void DeviceConfigAndPathsAreRead()
    {
        GsUsbProtocol.DeviceConfig dc = GsUsbProtocol.ParseDeviceConfig([0, 0, 0, 1, 2, 0, 0, 0, 1, 0, 0, 0]);
        Assert.Equal(2, dc.ChannelCount);
        Assert.Equal(2u, dc.SoftwareVersion);

        Assert.Equal(((ushort)0x1D50, (ushort)0x606F), CanToolBox.Adapters.GsUsb.WinUsbNative.UsbIds(@"\\?\usb#vid_1d50&pid_606f#000C8005574D430120333234#{c15b4308-04d3-11e6-b3ea-6057189e6443}"));
        Assert.Equal("candleLight", GsUsbProtocol.ProductName(0x1209, 0x2323));
    }
}
