using System.Globalization;
using System.IO.Ports;
using System.Management;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace CanToolBox.Adapters.Slcan;

/// <summary>A serial port and what Windows knows about the device behind it.</summary>
/// <param name="Description">The device's friendly name, such as "USB Serial Device (COM5)".</param>
/// <param name="PnpDeviceId">The Plug and Play instance ID, such as "USB\VID_16D0&amp;PID_117E\…".</param>
public sealed record SerialPortInfo(string PortName, string? Description, ushort? VendorId, ushort? ProductId, string? PnpDeviceId)
{
    /// <summary>A virtual port for a Bluetooth link; never a CAN adapter.</summary>
    public bool IsBluetooth => PnpDeviceId?.StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase) == true;

    public string? UsbId => VendorId is ushort v && ProductId is ushort p ? $"{v:X4}:{p:X4}" : null;
}

/// <summary>An SLCAN adapter that can be recognised by its USB vendor and product ID.</summary>
public sealed record KnownSlcanDevice(ushort VendorId, ushort ProductId, string Name, SlcanDialect Dialect);

public static partial class SerialPortCatalog
{
    /// <summary>Adapters recognised by USB ID. Anything else is offered as a generic Lawicel SLCAN port.</summary>
    public static IReadOnlyList<KnownSlcanDevice> KnownDevices { get; } =
    [
        // Openlight Labs ID used by the CANable 2.0 firmware, and by clones that run it such as the Jhoinrch RH-02 PRO.
        new(0x16D0, 0x117E, "CANable 2.0 FD / RH-02 PRO", SlcanDialect.CanableFd),
        new(0x04D8, 0x000A, "USBtin", SlcanDialect.Lawicel),
    ];

    /// <summary>The serial ports present now, with USB details where Windows has them.</summary>
    public static IReadOnlyList<SerialPortInfo> List()
    {
        Dictionary<string, SerialPortInfo> details = OperatingSystem.IsWindows()
            ? QueryWindowsPorts()
            : new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);

        return SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => details.TryGetValue(name, out SerialPortInfo? info) ? info : new SerialPortInfo(name, null, null, null, null))
            .ToList();
    }

    public static KnownSlcanDevice? Recognise(SerialPortInfo port) =>
        KnownDevices.FirstOrDefault(k => k.VendorId == port.VendorId && k.ProductId == port.ProductId);

    /// <summary>Reads the USB vendor and product ID from a Plug and Play instance ID (USB or FTDI bus).</summary>
    public static bool TryParseUsbIds(string? pnpDeviceId, out ushort vendorId, out ushort productId)
    {
        vendorId = productId = 0;
        if (pnpDeviceId is null) return false;
        Match m = UsbIdPattern().Match(pnpDeviceId);
        return m.Success
            && ushort.TryParse(m.Groups["vid"].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorId)
            && ushort.TryParse(m.Groups["pid"].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out productId);
    }

    /// <summary>The COM port name inside a friendly name such as "USB Serial Device (COM5)".</summary>
    public static string? PortNameFromDescription(string? description)
    {
        if (description is null) return null;
        Match m = PortInNamePattern().Match(description);
        return m.Success ? m.Groups["port"].Value : null;
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, SerialPortInfo> QueryWindowsPorts()
    {
        var result = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // The Ports device class; only devices that are present are returned.
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE ClassGuid = '{4d36e978-e325-11ce-bfc1-08002be10318}'");
            foreach (ManagementBaseObject device in searcher.Get())
            {
                using (device)
                {
                    string? name = device["Name"] as string;
                    string? pnpId = device["PNPDeviceID"] as string;
                    string? port = PortNameFromDescription(name);
                    if (port is null) continue;

                    ushort? vid = null, pid = null;
                    if (TryParseUsbIds(pnpId, out ushort v, out ushort p))
                    {
                        vid = v;
                        pid = p;
                    }

                    result[port] = new SerialPortInfo(port, name, vid, pid, pnpId);
                }
            }
        }
        catch (ManagementException)
        {
            // WMI unavailable: fall back to bare port names.
        }
        catch (System.Runtime.InteropServices.COMException)
        {
        }

        return result;
    }

    // USB\VID_16D0&PID_117E\…  or  FTDIBUS\VID_0403+PID_6001+…
    [GeneratedRegex(@"VID_(?<vid>[0-9A-Fa-f]{4})[&+]PID_(?<pid>[0-9A-Fa-f]{4})")]
    private static partial Regex UsbIdPattern();

    [GeneratedRegex(@"\((?<port>COM\d+)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PortInNamePattern();
}
