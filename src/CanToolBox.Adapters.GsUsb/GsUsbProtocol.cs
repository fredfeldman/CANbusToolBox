using System.Buffers.Binary;
using CanToolBox.Core;

namespace CanToolBox.Adapters.GsUsb;

/// <summary>
/// The gs_usb protocol spoken by candleLight firmware and compatible adapters, as defined by the Linux
/// gs_usb driver and candleLight's gs_usb.h. Everything on the wire is little-endian.
/// </summary>
internal static class GsUsbProtocol
{
    // Control requests (bRequest).
    public const byte ReqHostFormat = 0;
    public const byte ReqBitTiming = 1;
    public const byte ReqMode = 2;
    public const byte ReqBtConst = 4;
    public const byte ReqDeviceConfig = 5;
    public const byte ReqIdentify = 7;
    public const byte ReqDataBitTiming = 10;
    public const byte ReqBtConstExt = 11;
    public const byte ReqSetTermination = 12;

    /// <summary>bmRequestType: vendor request to the interface, host to device.</summary>
    public const byte RequestTypeOut = 0x41;

    /// <summary>bmRequestType: vendor request to the interface, device to host.</summary>
    public const byte RequestTypeIn = 0xC1;

    public const uint ModeReset = 0;
    public const uint ModeStart = 1;

    // Feature bits (bt_const.feature) and the matching mode flags.
    public const uint FeatureListenOnly = 1u << 0;
    public const uint FeatureLoopBack = 1u << 1;
    public const uint FeatureHwTimestamp = 1u << 4;
    public const uint FeatureIdentify = 1u << 5;
    public const uint FeatureFd = 1u << 8;
    public const uint FeatureBtConstExt = 1u << 10;
    public const uint FeatureTermination = 1u << 11;
    public const uint FeatureBerrReporting = 1u << 12;

    // Host frame flags.
    public const byte FlagOverflow = 1 << 0;
    public const byte FlagFd = 1 << 1;
    public const byte FlagBrs = 1 << 2;
    public const byte FlagEsi = 1 << 3;

    // can_id flags (Linux SocketCAN).
    public const uint CanEffFlag = 0x8000_0000;
    public const uint CanRtrFlag = 0x4000_0000;
    public const uint CanErrFlag = 0x2000_0000;

    // Error frame classes in can_id, and controller states in data[1].
    public const uint ErrLostArb = 0x002;
    public const uint ErrCrtl = 0x004;
    public const uint ErrProt = 0x008;
    public const uint ErrAck = 0x020;
    public const uint ErrBusOff = 0x040;
    public const uint ErrBusError = 0x080;
    public const uint ErrRestarted = 0x100;
    public const uint ErrCnt = 0x200;
    public const byte CrtlRxOverflow = 0x01;
    public const byte CrtlTxOverflow = 0x02;
    public const byte CrtlRxWarning = 0x04;
    public const byte CrtlTxWarning = 0x08;
    public const byte CrtlRxPassive = 0x10;
    public const byte CrtlTxPassive = 0x20;
    public const byte CrtlActive = 0x40;

    /// <summary>echo_id of frames the device received from the bus.</summary>
    public const uint EchoIdRx = 0xFFFF_FFFF;

    public const int HeaderSize = 12;
    public const int ClassicFrameSize = HeaderSize + 8;
    public const int FdFrameSize = HeaderSize + 64;

    /// <summary>The magic the host sends first, so the device knows the byte order (always little-endian in practice).</summary>
    public const uint HostFormatMagic = 0x0000_BEEF;

    /// <summary>gs_device_config: the number of channels and versions.</summary>
    public sealed record DeviceConfig(int ChannelCount, uint SoftwareVersion, uint HardwareVersion);

    public const int DeviceConfigSize = 12;
    public const int BtConstSize = 40;
    public const int BtConstExtSize = 72;

    /// <exception cref="IOException">The reply is shorter than gs_device_config.</exception>
    public static DeviceConfig ParseDeviceConfig(ReadOnlySpan<byte> b)
    {
        if (b.Length < DeviceConfigSize)
        {
            throw new IOException($"The adapter's device configuration is {b.Length} bytes; gs_usb needs {DeviceConfigSize}.");
        }

        return new(b[3] + 1, BinaryPrimitives.ReadUInt32LittleEndian(b[4..]), BinaryPrimitives.ReadUInt32LittleEndian(b[8..]));
    }

    /// <summary>gs_device_bt_const(_extended): features, clock and timing limits of one channel.</summary>
    public sealed record BtConst(uint Features, BitTimingConstraints Nominal, int NominalBrpInc, BitTimingConstraints? Data, int DataBrpInc);

    /// <summary>Parses gs_device_bt_const (40 bytes) or gs_device_bt_const_extended (72 bytes).</summary>
    /// <exception cref="IOException">The reply is shorter than gs_device_bt_const.</exception>
    public static BtConst ParseBtConst(ReadOnlySpan<byte> b)
    {
        if (b.Length < BtConstSize)
        {
            throw new IOException($"The adapter's bit-timing limits are {b.Length} bytes; gs_usb needs at least {BtConstSize}.");
        }

        uint[] u = new uint[b.Length / 4];
        for (int i = 0; i < u.Length; i++) u[i] = BinaryPrimitives.ReadUInt32LittleEndian(b[(i * 4)..]);
        uint U(int index) => u[index];
        uint features = U(0);
        long clock = U(1);
        var nominal = new BitTimingConstraints(clock, (int)U(7), (int)U(8), (int)U(2), (int)U(3), (int)U(4), (int)U(5), (int)U(6));
        BitTimingConstraints? data = null;
        int dataInc = 1;
        if (b.Length >= BtConstExtSize)
        {
            data = new BitTimingConstraints(clock, (int)U(15), (int)U(16), (int)U(10), (int)U(11), (int)U(12), (int)U(13), (int)U(14));
            dataInc = Math.Max(1, (int)U(17));
        }

        return new BtConst(features, nominal, Math.Max(1, (int)U(9)), data, dataInc);
    }

    /// <summary>gs_device_bittiming: TSEG1 is split into a propagation segment and phase segment 1.</summary>
    public static byte[] BitTiming(BitTimingSegments s)
    {
        int prop = s.Tseg1 / 2;
        byte[] b = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)prop);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)(s.Tseg1 - prop));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), (uint)s.Tseg2);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)s.Sjw);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), (uint)s.Brp);
        return b;
    }

    public static byte[] Mode(uint mode, uint flags)
    {
        byte[] b = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, mode);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), flags);
        return b;
    }

    public static byte[] UInt32(uint value)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }

    /// <summary>Segments for a bitrate within a channel's limits, honouring the prescaler step.</summary>
    public static BitTimingSegments Segments(BitTimingConstraints limits, int brpInc, int bitrate, double samplePoint, BitTimingSegments? given, string phase)
    {
        BitTimingSegments s = given
            ?? BitTimingCalculator.Calculate(limits, bitrate, samplePoint, 0.005, brpInc)
            ?? throw new NotSupportedException($"The adapter cannot run the {phase} phase at {bitrate} bit/s (clock {limits.ClockHz / 1e6:0.###} MHz).");
        if (s.Brp % brpInc != 0)
        {
            throw new NotSupportedException($"The adapter needs a prescaler in steps of {brpInc}; {s} does not fit.");
        }

        return s;
    }

    /// <summary>Builds the bulk OUT transfer for a frame.</summary>
    public static byte[] EncodeFrame(CanFrame frame, uint echoId, byte channel)
    {
        bool fd = frame.Format == FrameFormat.Fd;
        byte[] b = new byte[fd ? FdFrameSize : ClassicFrameSize];
        uint id = frame.Id;
        if (frame.IsExtended) id |= CanEffFlag;
        if (frame.IsRemote) id |= CanRtrFlag;
        BinaryPrimitives.WriteUInt32LittleEndian(b, echoId);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), id);
        b[8] = (byte)frame.Dlc;
        b[9] = channel;
        byte flags = 0;
        if (fd)
        {
            flags |= FlagFd;
            if (frame.BitRateSwitch) flags |= FlagBrs;
            if (frame.ErrorStateIndicator) flags |= FlagEsi;
        }

        b[10] = flags;
        frame.Data.Span.CopyTo(b.AsSpan(HeaderSize));
        return b;
    }

    /// <summary>What one bulk IN transfer holds.</summary>
    /// <param name="Frame">The frame, or an error frame; null when the transfer only reports a state change.</param>
    /// <param name="EchoId">The echo ID for a transmitted frame coming back, or null for a received one.</param>
    /// <param name="TimestampMicros">The device's 32-bit microsecond timestamp, when hardware timestamps are on.</param>
    public sealed record Received(
        CanFrame? Frame,
        uint? EchoId,
        byte Channel,
        uint? TimestampMicros,
        bool Overflow,
        BusState? State,
        int? Tec,
        int? Rec);

    /// <summary>Parses one host frame. The timestamp follows the data, so it sits after 8 bytes for Classic and 64 for FD.</summary>
    public static Received? DecodeFrame(ReadOnlySpan<byte> b, bool timestamps)
    {
        if (b.Length < ClassicFrameSize) return null;
        uint echoId = BinaryPrimitives.ReadUInt32LittleEndian(b);
        uint canId = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        int dlc = b[8] & 0x0F;
        byte channel = b[9];
        byte flags = b[10];
        bool fd = (flags & FlagFd) != 0;
        int dataSize = fd ? 64 : 8;
        if (b.Length < HeaderSize + dataSize) return null;
        ReadOnlySpan<byte> data = b.Slice(HeaderSize, dataSize);
        uint? ts = timestamps && b.Length >= HeaderSize + dataSize + 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(b[(HeaderSize + dataSize)..])
            : null;
        bool overflow = (flags & FlagOverflow) != 0;
        uint? echo = echoId == EchoIdRx ? null : echoId;

        if ((canId & CanErrFlag) != 0)
        {
            (CanFrame? errorFrame, BusState? state, int? tec, int? rec) = DecodeError(canId, data[..8]);
            return new Received(errorFrame, echo, channel, ts, overflow, state, tec, rec);
        }

        bool extended = (canId & CanEffFlag) != 0;
        CanFrame frame = WireFrame.FromFields(canId & (extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId), extended,
            (canId & CanRtrFlag) != 0, fd, (flags & FlagBrs) != 0, (flags & FlagEsi) != 0, dlc, data);
        if (echo is not null) frame = frame with { Direction = FrameDirection.TxEcho };
        return new Received(frame, echo, channel, ts, overflow, null, null, null);
    }

    /// <summary>
    /// Reads a SocketCAN-style error frame: bus errors become error frames, state changes and error
    /// counters update the channel status.
    /// </summary>
    public static (CanFrame? Frame, BusState? State, int? Tec, int? Rec) DecodeError(uint canId, ReadOnlySpan<byte> data)
    {
        BusState? state = null;
        if ((canId & ErrBusOff) != 0)
        {
            state = BusState.BusOff;
        }
        else if ((canId & ErrCrtl) != 0)
        {
            byte crtl = data[1];
            if ((crtl & (CrtlRxPassive | CrtlTxPassive)) != 0) state = BusState.ErrorPassive;
            else if ((crtl & (CrtlRxWarning | CrtlTxWarning)) != 0) state = BusState.ErrorWarning;
            else if ((crtl & CrtlActive) != 0) state = BusState.ErrorActive;
        }

        if ((canId & ErrRestarted) != 0) state = BusState.ErrorActive;

        int? tec = (canId & ErrCnt) != 0 ? data[6] : null;
        int? rec = (canId & ErrCnt) != 0 ? data[7] : null;
        CanFrame? frame = (canId & (ErrProt | ErrAck | ErrBusError)) != 0 ? CanErrorInfo.FromSocketCan(canId, data).ToFrame() : null;
        return (frame, state, tec, rec);
    }

    /// <summary>Product names for the USB IDs the Linux gs_usb driver knows.</summary>
    public static string ProductName(ushort vid, ushort pid) => (vid, pid) switch
    {
        (0x1D50, 0x606F) => "candleLight / CANable (gs_usb)",
        (0x1209, 0x2323) => "candleLight",
        (0x1CD2, 0x606F) => "CES CANext FD",
        (0x16D0, 0x10B8) => "ABE CANdebugger FD",
        (0x16D0, 0x0F30) => "Xylanta SAINT3",
        (0x1209, 0xCA01) => "CANnectivity",
        _ => "gs_usb adapter",
    };
}
