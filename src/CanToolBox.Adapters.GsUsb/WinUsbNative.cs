using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CanToolBox.Adapters.GsUsb;

/// <summary>SetupAPI (to find devices by interface GUID), CreateFile and WinUSB.</summary>
internal static unsafe partial class WinUsbNative
{
    public const uint DigcfPresent = 0x02;
    public const uint DigcfDeviceInterface = 0x10;
    public const uint GenericRead = 0x8000_0000;
    public const uint GenericWrite = 0x4000_0000;
    public const uint FileShareReadWrite = 0x3;
    public const uint OpenExisting = 3;
    public const uint FileAttributeNormal = 0x80;
    public const uint FileFlagOverlapped = 0x4000_0000;
    public const uint PipeTransferTimeout = 0x03;
    public const int ErrorSemTimeout = 121;
    public const int ErrorNoMoreItems = 259;
    public const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nuint Reserved;
    }

    /// <summary>WINUSB_SETUP_PACKET, passed by value.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SetupPacket
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    /// <summary>WINUSB_PIPE_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PipeInformation
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    public const int PipeTypeBulk = 2;

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
    public static partial nint SetupDiGetClassDevs(in Guid classGuid, nint enumerator, nint parent, uint flags);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiEnumDeviceInterfaces", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiEnumDeviceInterfaces(nint deviceInfoSet, nint deviceInfoData, in Guid interfaceClassGuid, uint memberIndex, ref DeviceInterfaceData data);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiGetDeviceInterfaceDetail(nint deviceInfoSet, ref DeviceInterfaceData data, byte* detail, uint detailSize, out uint requiredSize, nint deviceInfoData);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_Initialize", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Initialize(SafeFileHandle device, out nint interfaceHandle);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_Free")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Free(nint interfaceHandle);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ControlTransfer(nint interfaceHandle, SetupPacket setup, byte* buffer, uint length, out uint transferred, nint overlapped);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_ReadPipe", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadPipe(nint interfaceHandle, byte pipeId, byte* buffer, uint length, out uint transferred, nint overlapped);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_WritePipe", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WritePipe(nint interfaceHandle, byte pipeId, byte* buffer, uint length, out uint transferred, nint overlapped);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_SetPipePolicy", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetPipePolicy(nint interfaceHandle, byte pipeId, uint policyType, uint valueLength, void* value);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_QueryPipe", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryPipe(nint interfaceHandle, byte alternateSetting, byte pipeIndex, out PipeInformation info);

    [LibraryImport("winusb.dll", EntryPoint = "WinUsb_AbortPipe", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AbortPipe(nint interfaceHandle, byte pipeId);

    /// <summary>Device paths of every present device that exposes <paramref name="interfaceGuid"/>.</summary>
    public static List<string> FindDevicePaths(Guid interfaceGuid)
    {
        var paths = new List<string>();
        nint set = SetupDiGetClassDevs(interfaceGuid, 0, 0, DigcfPresent | DigcfDeviceInterface);
        if (set == -1) return paths;
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new DeviceInterfaceData { CbSize = (uint)sizeof(DeviceInterfaceData) };
                if (!SetupDiEnumDeviceInterfaces(set, 0, interfaceGuid, i, ref data)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref data, null, 0, out uint required, 0);
                if (required == 0) continue;
                byte[] buffer = new byte[required];
                fixed (byte* p = buffer)
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W: cbSize is 8 in 64-bit processes (DWORD + one WCHAR, aligned).
                    *(uint*)p = IntPtr.Size == 8 ? 8u : 6u;
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, p, required, out _, 0)) continue;
                    string? path = Marshal.PtrToStringUni((nint)(p + 4));
                    if (!string.IsNullOrEmpty(path)) paths.Add(path);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return paths;
    }

    /// <summary>Reads "vid_XXXX&amp;pid_XXXX" out of a device path.</summary>
    public static (ushort Vid, ushort Pid) UsbIds(string path)
    {
        ushort Hex(string key)
        {
            int at = path.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            return at >= 0 && at + key.Length + 4 <= path.Length
                && ushort.TryParse(path.AsSpan(at + key.Length, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ushort v)
                ? v
                : (ushort)0;
        }

        return (Hex("vid_"), Hex("pid_"));
    }
}
