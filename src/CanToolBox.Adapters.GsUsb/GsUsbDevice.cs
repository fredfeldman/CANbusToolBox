using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CanToolBox.Adapters.GsUsb;

/// <summary>One opened gs_usb device: its WinUSB handle, its two bulk pipes and control requests.</summary>
internal sealed unsafe class GsUsbDevice : IDisposable
{
    private readonly SafeFileHandle _file;
    private readonly nint _usb;
    private int _disposed;

    private GsUsbDevice(string path, SafeFileHandle file, nint usb, byte inPipe, byte outPipe)
    {
        Path = path;
        _file = file;
        _usb = usb;
        InPipe = inPipe;
        OutPipe = outPipe;
    }

    public string Path { get; }

    public byte InPipe { get; }

    public byte OutPipe { get; }

    public static GsUsbDevice Open(string path)
    {
        SafeFileHandle file = WinUsbNative.CreateFile(path, WinUsbNative.GenericRead | WinUsbNative.GenericWrite, WinUsbNative.FileShareReadWrite,
            0, WinUsbNative.OpenExisting, WinUsbNative.FileAttributeNormal | WinUsbNative.FileFlagOverlapped, 0);
        if (file.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            file.Dispose();
            throw new IOException($"Cannot open the USB device: {new Win32Exception(error).Message}");
        }

        if (!WinUsbNative.Initialize(file, out nint usb))
        {
            int error = Marshal.GetLastPInvokeError();
            file.Dispose();
            throw new IOException($"WinUSB cannot use the device (is another program using it?): {new Win32Exception(error).Message}");
        }

        // candleLight uses IN 0x81 and OUT 0x02; ask the descriptors in case a device differs.
        byte inPipe = 0x81, outPipe = 0x02;
        for (byte i = 0; i < 4 && WinUsbNative.QueryPipe(usb, 0, i, out WinUsbNative.PipeInformation pipe); i++)
        {
            if (pipe.PipeType != WinUsbNative.PipeTypeBulk) continue;
            if ((pipe.PipeId & 0x80) != 0) inPipe = pipe.PipeId;
            else outPipe = pipe.PipeId;
        }

        return new GsUsbDevice(path, file, usb, inPipe, outPipe);
    }

    public void ControlOut(byte request, ushort value, ReadOnlySpan<byte> payload)
    {
        var setup = new WinUsbNative.SetupPacket
        {
            RequestType = GsUsbProtocol.RequestTypeOut,
            Request = request,
            Value = value,
            Index = 0,
            Length = (ushort)payload.Length,
        };
        fixed (byte* p = payload)
        {
            if (!WinUsbNative.ControlTransfer(_usb, setup, p, (uint)payload.Length, out _, 0))
            {
                throw Error($"control request {request}");
            }
        }
    }

    public byte[] ControlIn(byte request, ushort value, int length)
    {
        var setup = new WinUsbNative.SetupPacket
        {
            RequestType = GsUsbProtocol.RequestTypeIn,
            Request = request,
            Value = value,
            Index = 0,
            Length = (ushort)length,
        };
        byte[] buffer = new byte[length];
        fixed (byte* p = buffer)
        {
            if (!WinUsbNative.ControlTransfer(_usb, setup, p, (uint)length, out uint got, 0))
            {
                throw Error($"control request {request}");
            }

            return got == length ? buffer : buffer[..(int)got];
        }
    }

    public void SetTimeout(byte pipe, uint milliseconds)
    {
        WinUsbNative.SetPipePolicy(_usb, pipe, WinUsbNative.PipeTransferTimeout, sizeof(uint), &milliseconds);
    }

    /// <summary>Reads one transfer; returns 0 on timeout.</summary>
    public int Read(byte[] buffer)
    {
        fixed (byte* p = buffer)
        {
            if (WinUsbNative.ReadPipe(_usb, InPipe, p, (uint)buffer.Length, out uint got, 0)) return (int)got;
        }

        int error = Marshal.GetLastPInvokeError();
        if (error == WinUsbNative.ErrorSemTimeout) return 0;
        throw new IOException($"Reading from the adapter failed: {new Win32Exception(error).Message}");
    }

    public void Write(byte[] data)
    {
        fixed (byte* p = data)
        {
            if (!WinUsbNative.WritePipe(_usb, OutPipe, p, (uint)data.Length, out uint sent, 0) || sent != data.Length)
            {
                throw Error("sending a frame");
            }
        }
    }

    public void AbortReads() => WinUsbNative.AbortPipe(_usb, InPipe);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        WinUsbNative.Free(_usb);
        _file.Dispose();
    }

    private static IOException Error(string what) =>
        new($"The adapter refused {what}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
}
