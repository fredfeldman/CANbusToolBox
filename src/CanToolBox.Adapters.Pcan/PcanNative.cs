using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CanToolBox.Adapters.Pcan;

/// <summary>
/// PEAK PCAN-Basic (PCANBasic.dll, installed with PEAK's device driver). Values follow PEAK's PCANBasic.h.
/// </summary>
internal static unsafe partial class PcanNative
{
    public const string Library = "PCANBasic.dll";

    // Channel handles (TPCANHandle).
    public const ushort NoneBus = 0x00;

    // Status codes (TPCANStatus).
    public const uint Ok = 0x00000;
    public const uint XmtFull = 0x00001;
    public const uint Overrun = 0x00002;
    public const uint BusLight = 0x00004;
    public const uint BusHeavy = 0x00008;
    public const uint BusOff = 0x00010;
    public const uint QRcvEmpty = 0x00020;
    public const uint QOverrun = 0x00040;
    public const uint QXmtFull = 0x00080;
    public const uint BusPassive = 0x40000;

    // Message types (TPCANMessageType).
    public const byte MsgStandard = 0x00;
    public const byte MsgRtr = 0x01;
    public const byte MsgExtended = 0x02;
    public const byte MsgFdFlag = 0x04;
    public const byte MsgBrs = 0x08;
    public const byte MsgEsi = 0x10;
    public const byte MsgEcho = 0x20;
    public const byte MsgErrFrame = 0x40;
    public const byte MsgStatus = 0x80;

    // Parameters (TPCANParameter).
    public const byte ParamReceiveEvent = 0x03;
    public const byte ParamApiVersion = 0x05;
    public const byte ParamChannelVersion = 0x06;
    public const byte ParamListenOnly = 0x08;
    public const byte ParamChannelCondition = 0x0D;
    public const byte ParamHardwareName = 0x0E;
    public const byte ParamChannelFeatures = 0x16;
    public const byte ParamAllowErrorFrames = 0x20;
    public const byte ParamFirmwareVersion = 0x29;
    public const byte ParamAttachedChannelsCount = 0x2A;
    public const byte ParamAttachedChannels = 0x2B;
    public const byte ParamAllowEchoFrames = 0x2C;

    public const uint ParameterOff = 0;
    public const uint ParameterOn = 1;

    public const uint ConditionAvailable = 0x01;
    public const uint ConditionOccupied = 0x02;
    public const uint FeatureFdCapable = 0x01;

    public const ushort LanguageEnglish = 0x09;

    /// <summary>Handles of the USB channels 1–16 (1–8 and 9–16 are not contiguous).</summary>
    public static readonly ushort[] UsbHandles =
    [
        0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x509, 0x50A, 0x50B, 0x50C, 0x50D, 0x50E, 0x50F, 0x510,
    ];

    [LibraryImport(Library, EntryPoint = "CAN_Initialize")]
    public static partial uint Initialize(ushort channel, ushort btr0Btr1, byte hwType, uint ioPort, ushort interrupt);

    [LibraryImport(Library, EntryPoint = "CAN_InitializeFD", StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint InitializeFd(ushort channel, string bitrateFd);

    [LibraryImport(Library, EntryPoint = "CAN_Uninitialize")]
    public static partial uint Uninitialize(ushort channel);

    [LibraryImport(Library, EntryPoint = "CAN_GetStatus")]
    public static partial uint GetStatus(ushort channel);

    [LibraryImport(Library, EntryPoint = "CAN_Read")]
    public static partial uint Read(ushort channel, out Msg message, out Timestamp timestamp);

    [LibraryImport(Library, EntryPoint = "CAN_ReadFD")]
    public static partial uint ReadFd(ushort channel, out MsgFd message, out ulong timestampMicroseconds);

    [LibraryImport(Library, EntryPoint = "CAN_Write")]
    public static partial uint Write(ushort channel, in Msg message);

    [LibraryImport(Library, EntryPoint = "CAN_WriteFD")]
    public static partial uint WriteFd(ushort channel, in MsgFd message);

    [LibraryImport(Library, EntryPoint = "CAN_GetValue")]
    public static partial uint GetValue(ushort channel, byte parameter, void* buffer, uint bufferLength);

    [LibraryImport(Library, EntryPoint = "CAN_SetValue")]
    public static partial uint SetValue(ushort channel, byte parameter, void* buffer, uint bufferLength);

    [LibraryImport(Library, EntryPoint = "CAN_GetErrorText")]
    public static partial uint GetErrorText(uint error, ushort language, byte* buffer);

    public static uint SetUInt32(ushort channel, byte parameter, uint value) => SetValue(channel, parameter, &value, sizeof(uint));

    public static uint GetUInt32(ushort channel, byte parameter, out uint value)
    {
        uint v = 0;
        uint status = GetValue(channel, parameter, &v, sizeof(uint));
        value = v;
        return status;
    }

    public static string? GetString(ushort channel, byte parameter)
    {
        byte* buffer = stackalloc byte[256];
        new Span<byte>(buffer, 256).Clear();
        return GetValue(channel, parameter, buffer, 256) == Ok ? Marshal.PtrToStringAnsi((nint)buffer) : null;
    }

    public static string ErrorText(uint status)
    {
        byte* buffer = stackalloc byte[256];
        new Span<byte>(buffer, 256).Clear();
        return GetErrorText(status, LanguageEnglish, buffer) == Ok
            ? Marshal.PtrToStringAnsi((nint)buffer) ?? $"PCAN error 0x{status:X}"
            : $"PCAN error 0x{status:X}";
    }

    /// <summary>TPCANMsg: a Classic CAN message.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public uint Id;
        public byte MsgType;
        public byte Len;
        public Bytes8 Data;
    }

    /// <summary>TPCANMsgFD: DLC is the code 0–15, not the length.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MsgFd
    {
        public uint Id;
        public byte MsgType;
        public byte Dlc;
        public Bytes64 Data;
    }

    /// <summary>TPCANTimestamp: time since Windows started.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Timestamp
    {
        public uint Millis;
        public ushort MillisOverflow;
        public ushort Micros;

        public readonly ulong TotalMicroseconds => Micros + (1000UL * Millis) + (1000UL * 0x1_0000_0000UL * MillisOverflow);
    }

    /// <summary>TPCANChannelInformation, as listed by PCAN_ATTACHED_CHANNELS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ChannelInformation
    {
        public ushort ChannelHandle;
        public byte DeviceType;
        public byte ControllerNumber;
        public uint DeviceFeatures;
        public Bytes33 DeviceName;
        public uint DeviceId;
        public uint ChannelCondition;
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

    [InlineArray(33)]
    public struct Bytes33
    {
        private byte _element;
    }
}
