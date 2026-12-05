using System.Runtime.InteropServices;
using System.Text;

namespace CanToolBox.Adapters.Plin;

/// <summary>
/// PEAK PLIN-API (PLinApi.dll, installed with the PLIN driver) for PCAN-USB Pro (FD) LIN channels and
/// PLIN-USB. Values follow PEAK's PLinApi.h. A client registers, connects to a hardware handle, and reads
/// and writes messages; frame IDs in messages are protected IDs (with parity).
/// </summary>
internal static partial class PlinNative
{
    public const string Library = "PLinApi.dll";

    // TLINError (PLinApi.h): errOK = 0, errXmtQueueFull = 1, errIllegalPeriod = 2, errRcvQueueEmpty = 3, …
    public const int Ok = 0;
    public const int ErrXmtQueueFull = 1;
    public const int ErrRcvQueueEmpty = 3;

    // TLINHardwareMode
    public const byte ModeNone = 0;
    public const byte ModeSlave = 1;
    public const byte ModeMaster = 2;

    // TLINDirection
    public const byte DirDisabled = 0;
    public const byte DirPublisher = 1;
    public const byte DirSubscriber = 2;
    public const byte DirSubscriberAutoLength = 3;

    // TLINChecksumType
    public const byte ChecksumCustom = 0;
    public const byte ChecksumClassic = 1;
    public const byte ChecksumEnhanced = 2;
    public const byte ChecksumAuto = 3;

    // TLINMsgType
    public const byte MsgStandard = 0;
    public const byte MsgBusSleep = 1;
    public const byte MsgBusWakeUp = 2;
    public const byte MsgOverrun = 5;
    public const byte MsgQueueOverrun = 6;
    public const byte MsgClientQueueOverrun = 7;

    // TLINMsgErrors
    public const int ErrInconsistentSync = 0x001;
    public const int ErrIdParityBit0 = 0x002;
    public const int ErrIdParityBit1 = 0x004;
    public const int ErrSlaveNotResponding = 0x008;
    public const int ErrTimeout = 0x010;
    public const int ErrChecksum = 0x020;
    public const int ErrGroundShort = 0x040;
    public const int ErrVbatShort = 0x080;
    public const int ErrSlotDelay = 0x100;
    public const int ErrOtherResponse = 0x200;

    // Hardware parameters (TLINHardwareParam)
    public const ushort HwpName = 1;
    public const ushort HwpDeviceNumber = 2;
    public const ushort HwpChannelNumber = 3;

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct LinMsg
    {
        public byte FrameId;
        public byte Length;
        public byte Direction;
        public byte ChecksumType;
        public fixed byte Data[8];
        public byte Checksum;
    }

    /// <summary>
    /// TLINRcvMsg. PLinApi.h declares it without a #pragma pack, so it has default (8-byte) alignment:
    /// 14 bytes of byte fields, ErrorFlags (TLINMsgErrors, an int) at 16, TimeStamp (unsigned __int64) at 24,
    /// hHw (HLINHW, a WORD) at 32, padded to 40 bytes.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct LinRcvMsg
    {
        public byte Type;
        public byte FrameId;
        public byte Length;
        public byte Direction;
        public byte ChecksumType;
        public fixed byte Data[8];
        public byte Checksum;
        public int ErrorFlags;
        public ulong TimeStamp; // microseconds
        public ushort HardwareHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct LinFrameEntry
    {
        public byte FrameId;
        public byte Length;
        public byte Direction;
        public byte ChecksumType;
        public ushort Flags;
        public fixed byte InitialData[8];
    }

    [LibraryImport(Library, EntryPoint = "LIN_RegisterClient", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int RegisterClient(string name, uint windowHandle, out byte client);

    [LibraryImport(Library, EntryPoint = "LIN_RemoveClient")]
    public static partial int RemoveClient(byte client);

    [LibraryImport(Library, EntryPoint = "LIN_ConnectClient")]
    public static partial int ConnectClient(byte client, ushort hardware);

    [LibraryImport(Library, EntryPoint = "LIN_DisconnectClient")]
    public static partial int DisconnectClient(byte client, ushort hardware);

    [LibraryImport(Library, EntryPoint = "LIN_SetClientFilter")]
    public static partial int SetClientFilter(byte client, ushort hardware, ulong mask);

    [LibraryImport(Library, EntryPoint = "LIN_InitializeHardware")]
    public static partial int InitializeHardware(byte client, ushort hardware, byte mode, ushort baudrate);

    [LibraryImport(Library, EntryPoint = "LIN_GetAvailableHardware")]
    public static partial int GetAvailableHardware([Out] ushort[] buffer, ushort bufferSize, out int count);

    [LibraryImport(Library, EntryPoint = "LIN_GetHardwareParam")]
    public static unsafe partial int GetHardwareParam(ushort hardware, ushort parameter, void* buffer, ushort bufferSize);

    [LibraryImport(Library, EntryPoint = "LIN_SetFrameEntry")]
    public static partial int SetFrameEntry(byte client, ushort hardware, ref LinFrameEntry entry);

    [LibraryImport(Library, EntryPoint = "LIN_Read")]
    public static partial int Read(byte client, out LinRcvMsg message);

    [LibraryImport(Library, EntryPoint = "LIN_Write")]
    public static partial int Write(byte client, ushort hardware, ref LinMsg message);

    [LibraryImport(Library, EntryPoint = "LIN_CalculateChecksum")]
    public static partial int CalculateChecksum(ref LinMsg message);

    [LibraryImport(Library, EntryPoint = "LIN_GetErrorText")]
    public static unsafe partial int GetErrorText(int error, byte language, byte* buffer, ushort bufferSize);

    public static unsafe string ErrorText(int error)
    {
        byte* buffer = stackalloc byte[256];
        return GetErrorText(error, 0x09, buffer, 256) == Ok
            ? Marshal.PtrToStringAnsi((nint)buffer) ?? $"PLIN error {error}"
            : $"PLIN error {error}";
    }

    public static unsafe string? GetName(ushort hardware)
    {
        byte* buffer = stackalloc byte[64];
        return GetHardwareParam(hardware, HwpName, buffer, 64) == Ok ? Marshal.PtrToStringAnsi((nint)buffer) : null;
    }

    public static unsafe int? GetInt(ushort hardware, ushort parameter)
    {
        int value;
        return GetHardwareParam(hardware, parameter, &value, sizeof(int)) == Ok ? value : null;
    }
}
