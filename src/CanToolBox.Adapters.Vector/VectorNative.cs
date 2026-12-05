using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CanToolBox.Adapters.Vector;

/// <summary>
/// Vector XL Driver Library (vxlapi64.dll, installed with the Vector driver setup). Values and layouts
/// follow Vector's vxlapi.h: XLstatus is a short, XLaccess a 64-bit channel mask, XLportHandle a 32-bit long.
/// </summary>
internal static unsafe partial class VectorNative
{
    public const string Library = "vxlapi64.dll";

    public const short Success = 0;
    public const short ErrQueueIsEmpty = 10;
    public const short ErrQueueIsFull = 11;

    public const uint BusTypeCan = 1;
    public const uint InterfaceVersionV3 = 3;
    public const uint InterfaceVersionV4 = 4;
    public const uint ActivateResetClock = 8;

    public const int OutputModeSilent = 0;
    public const int OutputModeNormal = 1;

    public const uint ExtMsgId = 0x8000_0000;

    // XLevent tags and CAN message flags (interface version 3).
    public const byte TagReceiveMsg = 1;
    public const byte TagChipState = 4;
    public const byte TagTransmitMsg = 10;
    public const ushort MsgFlagErrorFrame = 0x01;
    public const ushort MsgFlagOverrun = 0x02;
    public const ushort MsgFlagRemoteFrame = 0x10;
    public const ushort MsgFlagTxCompleted = 0x40;
    public const ushort MsgFlagTxRequest = 0x80;

    // XLcanRxEvent / XLcanTxEvent tags and flags (interface version 4).
    public const ushort TagRxOk = 0x0400;
    public const ushort TagRxError = 0x0401;
    public const ushort TagTxError = 0x0402;
    public const ushort TagTxRequest = 0x0403;
    public const ushort TagTxOk = 0x0404;
    public const ushort TagCanChipState = 0x0409;
    public const ushort TagTxMsg = 0x0440;
    public const uint RxFlagEdl = 0x0001;
    public const uint RxFlagBrs = 0x0002;
    public const uint RxFlagEsi = 0x0004;
    public const uint RxFlagRtr = 0x0010;
    public const uint RxFlagEf = 0x0200;
    public const uint TxFlagEdl = 0x0001;
    public const uint TxFlagBrs = 0x0002;
    public const uint TxFlagRtr = 0x0010;

    public const byte ChipStatBusOff = 0x01;
    public const byte ChipStatErrorPassive = 0x02;
    public const byte ChipStatErrorWarning = 0x04;

    public const uint ChannelCanFdIsoSupport = 0x8000_0000;
    public const uint BusActiveCapCan = 0x0001_0000;
    public const byte HwTypeVirtual = 1;

    /// <summary>XLcanRxEvent.flagsChip: the receive queue overflowed and events were lost (XL_CAN_QUEUE_OVERFLOW in vxlapi.h).</summary>
    public const ushort CanQueueOverflow = 0x0100;

    // XLbusParams.data.can(FD).canOpMode (XL_BUS_PARAMS_CANOPMODE_* in vxlapi.h).
    public const byte CanOpModeCan20 = 0x01;
    public const byte CanOpModeCanFd = 0x02;
    public const byte CanOpModeCanFdNoIso = 0x08;

    // Offsets inside the byte-packed XLchannelConfig (vxlapi.h): busParams starts at 63 with busType, then the
    // union. For CAN and CAN FD the union starts with the (arbitration) bitrate; the FD variant has dataBitRate
    // after eight single-byte timing fields; both variants keep canOpMode at union offset 16.
    private const int BusParamsTypeOffset = 63;
    private const int BusParamsBitrateOffset = 67;
    private const int BusParamsDataBitrateOffset = 79;
    private const int BusParamsCanOpModeOffset = 83;

    /// <summary>sizeof(XLchannelConfig): the structure is byte-packed.</summary>
    public const int ChannelConfigSize = 227;

    /// <summary>Offset of the channel array in XLdriverConfig (dllVersion, channelCount, reserved[10]).</summary>
    public const int DriverConfigChannelsOffset = 48;

    public const int MaxChannels = 64;

    /// <summary>Room for XLdriverConfig with margin, in case a driver's structure is larger than documented.</summary>
    public const int DriverConfigBufferSize = 64 * 1024;

    [LibraryImport(Library, EntryPoint = "xlOpenDriver")]
    public static partial short OpenDriver();

    [LibraryImport(Library, EntryPoint = "xlCloseDriver")]
    public static partial short CloseDriver();

    [LibraryImport(Library, EntryPoint = "xlGetDriverConfig")]
    public static partial short GetDriverConfig(void* config);

    [LibraryImport(Library, EntryPoint = "xlOpenPort", StringMarshalling = StringMarshalling.Utf8)]
    public static partial short OpenPort(out int portHandle, string userName, ulong accessMask, ref ulong permissionMask, uint rxQueueSize, uint interfaceVersion, uint busType);

    [LibraryImport(Library, EntryPoint = "xlClosePort")]
    public static partial short ClosePort(int portHandle);

    [LibraryImport(Library, EntryPoint = "xlCanSetChannelBitrate")]
    public static partial short CanSetChannelBitrate(int portHandle, ulong accessMask, uint bitrate);

    [LibraryImport(Library, EntryPoint = "xlCanFdSetConfiguration")]
    public static partial short CanFdSetConfiguration(int portHandle, ulong accessMask, in CanFdConf conf);

    [LibraryImport(Library, EntryPoint = "xlCanSetChannelOutput")]
    public static partial short CanSetChannelOutput(int portHandle, ulong accessMask, int mode);

    [LibraryImport(Library, EntryPoint = "xlCanSetChannelMode")]
    public static partial short CanSetChannelMode(int portHandle, ulong accessMask, int tx, int txrq);

    [LibraryImport(Library, EntryPoint = "xlActivateChannel")]
    public static partial short ActivateChannel(int portHandle, ulong accessMask, uint busType, uint flags);

    [LibraryImport(Library, EntryPoint = "xlDeactivateChannel")]
    public static partial short DeactivateChannel(int portHandle, ulong accessMask);

    [LibraryImport(Library, EntryPoint = "xlSetNotification")]
    public static partial short SetNotification(int portHandle, out nint handle, int queueLevel);

    [LibraryImport(Library, EntryPoint = "xlReceive")]
    public static partial short Receive(int portHandle, ref uint eventCount, out Event ev);

    [LibraryImport(Library, EntryPoint = "xlCanReceive")]
    public static partial short CanReceive(int portHandle, out CanRxEvent ev);

    [LibraryImport(Library, EntryPoint = "xlCanTransmit")]
    public static partial short CanTransmit(int portHandle, ulong accessMask, ref uint messageCount, ref Event ev);

    [LibraryImport(Library, EntryPoint = "xlCanTransmitEx")]
    public static partial short CanTransmitEx(int portHandle, ulong accessMask, uint messageCount, out uint messagesSent, ref CanTxEvent ev);

    [LibraryImport(Library, EntryPoint = "xlCanRequestChipState")]
    public static partial short CanRequestChipState(int portHandle, ulong accessMask);

    [LibraryImport(Library, EntryPoint = "xlGetErrorString")]
    public static partial nint GetErrorString(short status);

    public static string ErrorText(short status) =>
        Marshal.PtrToStringAnsi(GetErrorString(status)) is { Length: > 0 } text ? text : $"XL error {status}";

    /// <summary>One CAN-capable entry of XLdriverConfig.</summary>
    public sealed record ChannelConfig(string Name, byte HwType, byte HwIndex, byte HwChannel, byte ChannelIndex,
        ulong ChannelMask, uint ChannelCapabilities, uint BusCapabilities, uint SerialNumber, string TransceiverName)
    {
        /// <summary>busParams.busType: what the channel is currently set up for (<see cref="BusTypeCan"/>), 0 when not set up.</summary>
        public uint BusParamsType { get; init; }

        /// <summary>The (arbitration) bitrate the channel currently runs at, as its owner set it; 0 when unknown.</summary>
        public uint Bitrate { get; init; }

        /// <summary>The CAN FD data bitrate the channel currently runs at; only meaningful when <see cref="IsFd"/>.</summary>
        public uint DataBitrate { get; init; }

        /// <summary>busParams canOpMode (<see cref="CanOpModeCan20"/>, <see cref="CanOpModeCanFd"/>, …).</summary>
        public byte CanOpMode { get; init; }

        /// <summary>The channel is set up for CAN FD (ISO or not).</summary>
        public bool IsFd => BusParamsType == BusTypeCan && (CanOpMode & (CanOpModeCanFd | CanOpModeCanFdNoIso)) != 0;
    }

    /// <summary>Reads the channel list out of a raw XLdriverConfig.</summary>
    public static IReadOnlyList<ChannelConfig> ParseDriverConfig(ReadOnlySpan<byte> config)
    {
        uint count = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(config[4..]), MaxChannels);
        var channels = new List<ChannelConfig>((int)count);
        for (int i = 0; i < count; i++)
        {
            int start = DriverConfigChannelsOffset + i * ChannelConfigSize;
            if (start + ChannelConfigSize > config.Length) break;
            ReadOnlySpan<byte> c = config.Slice(start, ChannelConfigSize);
            channels.Add(new ChannelConfig(
                Name: CString(c[..32]),
                HwType: c[32],
                HwIndex: c[33],
                HwChannel: c[34],
                ChannelIndex: c[41],
                ChannelMask: BinaryPrimitives.ReadUInt64LittleEndian(c[42..]),
                ChannelCapabilities: BinaryPrimitives.ReadUInt32LittleEndian(c[50..]),
                BusCapabilities: BinaryPrimitives.ReadUInt32LittleEndian(c[54..]),
                SerialNumber: BinaryPrimitives.ReadUInt32LittleEndian(c[147..]),
                TransceiverName: CString(c.Slice(155, 32)))
            {
                BusParamsType = BinaryPrimitives.ReadUInt32LittleEndian(c[BusParamsTypeOffset..]),
                Bitrate = BinaryPrimitives.ReadUInt32LittleEndian(c[BusParamsBitrateOffset..]),
                DataBitrate = BinaryPrimitives.ReadUInt32LittleEndian(c[BusParamsDataBitrateOffset..]),
                CanOpMode = c[BusParamsCanOpModeOffset],
            });
        }

        return channels;
    }

    private static string CString(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]).Trim();
    }

    /// <summary>XLcanFdConf.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    public struct CanFdConf
    {
        public uint ArbitrationBitRate;
        public uint SjwAbr;
        public uint Tseg1Abr;
        public uint Tseg2Abr;
        public uint DataBitRate;
        public uint SjwDbr;
        public uint Tseg1Dbr;
        public uint Tseg2Dbr;
    }

    /// <summary>XLevent (interface version 3), 48 bytes, holding s_xl_can_msg or s_xl_chip_state.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    public struct Event
    {
        [FieldOffset(0)] public byte Tag;
        [FieldOffset(1)] public byte ChanIndex;
        [FieldOffset(2)] public ushort TransId;
        [FieldOffset(4)] public ushort PortHandle;
        [FieldOffset(6)] public byte Flags;
        [FieldOffset(8)] public ulong TimeStamp;
        [FieldOffset(16)] public uint MsgId;
        [FieldOffset(20)] public ushort MsgFlags;
        [FieldOffset(22)] public ushort MsgDlc;
        [FieldOffset(32)] public Bytes8 MsgData;
        [FieldOffset(16)] public byte ChipBusStatus;
        [FieldOffset(17)] public byte ChipTxErrorCounter;
        [FieldOffset(18)] public byte ChipRxErrorCounter;
    }

    /// <summary>XLcanRxEvent (interface version 4), 128 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct CanRxEvent
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(4)] public ushort Tag;
        [FieldOffset(6)] public byte ChanIndex;
        [FieldOffset(12)] public ushort FlagsChip;
        [FieldOffset(24)] public ulong TimeStamp;
        [FieldOffset(32)] public uint CanId;
        [FieldOffset(36)] public uint MsgFlags;
        [FieldOffset(58)] public byte Dlc;
        [FieldOffset(64)] public Bytes64 Data;
        [FieldOffset(32)] public byte ErrorCode;
        [FieldOffset(32)] public byte ChipBusStatus;
        [FieldOffset(33)] public byte ChipTxErrorCounter;
        [FieldOffset(34)] public byte ChipRxErrorCounter;
    }

    /// <summary>XLcanTxEvent (interface version 4), 88 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    public struct CanTxEvent
    {
        [FieldOffset(0)] public ushort Tag;
        [FieldOffset(2)] public ushort TransId;
        [FieldOffset(4)] public byte ChanIndex;
        [FieldOffset(8)] public uint CanId;
        [FieldOffset(12)] public uint MsgFlags;
        [FieldOffset(16)] public byte Dlc;
        [FieldOffset(24)] public Bytes64 Data;
    }

    [InlineArray(8)]
    public struct Bytes8
    {
        private byte _element;
    }

    [InlineArray(64)]
    public struct Bytes64
    {
        private byte _element;
    }
}
