using System.Runtime.InteropServices;

namespace CanToolBox.Adapters.Kvaser;

/// <summary>
/// Kvaser CANlib (canlib32.dll, installed with Kvaser's driver; the 64-bit DLL keeps that name).
/// Values follow Kvaser's canlib.h. C <c>long</c> is 32 bits on Windows.
/// </summary>
internal static unsafe partial class KvaserNative
{
    public const string Library = "canlib32.dll";

    public const int Ok = 0;
    public const int ErrNoMsg = -2;
    public const int ErrTxBufferOverflow = -13;

    public const int OpenAcceptVirtual = 0x0020;
    public const int OpenCanFd = 0x0400;

    public const uint MsgRtr = 0x0001;
    public const uint MsgStd = 0x0002;
    public const uint MsgExt = 0x0004;
    public const uint MsgErrorFrame = 0x0020;
    public const uint MsgTxAck = 0x0040;
    public const uint MsgTxRq = 0x0080;
    public const uint MsgErrOverrun = 0x0600; // hardware or software receive overrun
    public const uint FdMsgFdf = 0x010000;
    public const uint FdMsgBrs = 0x020000;
    public const uint FdMsgEsi = 0x040000;

    public const int Bitrate1M = -1;
    public const int Bitrate500K = -2;
    public const int Bitrate250K = -3;
    public const int Bitrate125K = -4;
    public const int Bitrate100K = -5;
    public const int Bitrate62K = -6;
    public const int Bitrate50K = -7;
    public const int Bitrate83K = -8;
    public const int Bitrate10K = -9;

    public const uint DriverSilent = 1;
    public const uint DriverNormal = 4;

    public const uint StatErrorPassive = 0x01;
    public const uint StatBusOff = 0x02;
    public const uint StatErrorWarning = 0x04;

    public const uint IoctlSetTimerScale = 6;
    public const uint IoctlSetTxAck = 7;
    public const uint IoctlGetEventHandle = 14;

    public const int DataChannelCap = 1;
    public const int DataChanNoOnCard = 6;
    public const int DataCardSerialNo = 7;
    public const int DataChannelName = 13;
    public const int DataDevDescrAscii = 26;

    public const uint CapVirtual = 0x10000;
    public const uint CapSimulated = 0x20000;
    public const uint CapCanFd = 0x80000;

    [LibraryImport(Library, EntryPoint = "canInitializeLibrary")]
    public static partial void InitializeLibrary();

    [LibraryImport(Library, EntryPoint = "canGetNumberOfChannels")]
    public static partial int GetNumberOfChannels(out int count);

    [LibraryImport(Library, EntryPoint = "canGetChannelData")]
    public static partial int GetChannelData(int channel, int item, void* buffer, nuint size);

    [LibraryImport(Library, EntryPoint = "canOpenChannel")]
    public static partial int OpenChannel(int channel, int flags);

    [LibraryImport(Library, EntryPoint = "canClose")]
    public static partial int Close(int handle);

    [LibraryImport(Library, EntryPoint = "canSetBusParams")]
    public static partial int SetBusParams(int handle, int freq, uint tseg1, uint tseg2, uint sjw, uint noSamp, uint syncMode);

    [LibraryImport(Library, EntryPoint = "canSetBusParamsFd")]
    public static partial int SetBusParamsFd(int handle, int freqBrs, uint tseg1, uint tseg2, uint sjw);

    [LibraryImport(Library, EntryPoint = "canSetBusOutputControl")]
    public static partial int SetBusOutputControl(int handle, uint driverType);

    [LibraryImport(Library, EntryPoint = "canBusOn")]
    public static partial int BusOn(int handle);

    [LibraryImport(Library, EntryPoint = "canBusOff")]
    public static partial int BusOff(int handle);

    [LibraryImport(Library, EntryPoint = "canRead")]
    public static partial int Read(int handle, out int id, void* data, out uint dlc, out uint flags, out uint time);

    [LibraryImport(Library, EntryPoint = "canWrite")]
    public static partial int Write(int handle, int id, void* data, uint dlc, uint flags);

    [LibraryImport(Library, EntryPoint = "canIoCtl")]
    public static partial int IoCtl(int handle, uint function, void* buffer, uint length);

    [LibraryImport(Library, EntryPoint = "canReadStatus")]
    public static partial int ReadStatus(int handle, out uint flags);

    [LibraryImport(Library, EntryPoint = "canReadErrorCounters")]
    public static partial int ReadErrorCounters(int handle, out uint txErrors, out uint rxErrors, out uint overruns);

    [LibraryImport(Library, EntryPoint = "canGetErrorText")]
    public static partial int GetErrorText(int status, byte* buffer, uint size);

    public static string ErrorText(int status)
    {
        byte* buffer = stackalloc byte[256];
        new Span<byte>(buffer, 256).Clear();
        return GetErrorText(status, buffer, 256) == Ok
            ? Marshal.PtrToStringAnsi((nint)buffer) ?? $"CANlib error {status}"
            : $"CANlib error {status}";
    }

    public static string? GetString(int channel, int item)
    {
        byte* buffer = stackalloc byte[256];
        new Span<byte>(buffer, 256).Clear();
        return GetChannelData(channel, item, buffer, 256) == Ok ? Marshal.PtrToStringAnsi((nint)buffer)?.Trim() : null;
    }

    public static uint? GetUInt32(int channel, int item)
    {
        uint value = 0;
        return GetChannelData(channel, item, &value, sizeof(uint)) == Ok ? value : null;
    }

    public static ulong? GetUInt64(int channel, int item)
    {
        ulong value = 0;
        return GetChannelData(channel, item, &value, sizeof(ulong)) == Ok ? value : null;
    }
}
