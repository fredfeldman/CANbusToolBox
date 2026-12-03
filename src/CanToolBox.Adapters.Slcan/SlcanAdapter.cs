using System.Globalization;
using System.IO.Ports;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Slcan;

/// <summary>
/// SLCAN devices on serial ports: CANable 2.0 and clones such as the Jhoinrch RH-02 PRO, USBtin,
/// Lawicel CANUSB and similar.
/// </summary>
/// <remarks>
/// <para>Ports whose USB ID belongs to a known adapter are listed by name with the right firmware
/// dialect. Other serial ports (except Bluetooth links) are listed as generic Lawicel SLCAN ports,
/// with their Windows device name so a radio or GPS is not mistaken for a CAN adapter.
/// Ports are never probed while listing.</para>
/// <para>Options in <see cref="BusConfig.AdapterOptions"/>: <c>baud</c> (serial speed, default 115200;
/// USB devices ignore it, real RS-232 adapters need the right value) and <c>dialect</c>
/// (<c>lawicel</c> or <c>canable2</c>, to override the detected firmware).</para>
/// </remarks>
public sealed class SlcanAdapter : IBusAdapter
{
    public const string AdapterId = "slcan";
    public const string BaudOption = "baud";
    public const string DialectOption = "dialect";
    public const string DialectProperty = "dialect";
    public const string UsbIdProperty = "usb";
    public const int DefaultBaudRate = 115_200;

    private readonly Func<IReadOnlyList<SerialPortInfo>> _listPorts;

    public SlcanAdapter()
        : this(SerialPortCatalog.List)
    {
    }

    /// <param name="listPorts">Supplies the serial ports; tests pass a fixed list.</param>
    public SlcanAdapter(Func<IReadOnlyList<SerialPortInfo>> listPorts) => _listPorts = listPorts;

    public string Id => AdapterId;

    public string DisplayName => "SLCAN (serial)";

    public bool IsAvailable => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public string? UnavailableReason => IsAvailable ? null : "Serial ports are not supported on this platform.";

    public static AdapterCapabilities CapabilitiesFor(SlcanDialect dialect) => new()
    {
        SupportsFd = dialect.SupportsFd,
        SupportsXl = false,
        HardwareTimestamps = false,
        ListenOnly = true,
        FixedNominalBitrates = [.. dialect.NominalBitrateCodes.Keys.Order()],
        FixedDataBitrates = dialect.SupportsFd ? [.. dialect.DataBitrateCodes.Keys.Order()] : null,
    };

    public async ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        // WMI can take a few hundred milliseconds; keep it off the caller's thread.
        IReadOnlyList<SerialPortInfo> ports = await Task.Run(_listPorts, cancellationToken).ConfigureAwait(false);
        return Describe(ports);
    }

    /// <summary>Turns serial ports into devices: known adapters first, Bluetooth links left out.</summary>
    public static IReadOnlyList<DeviceInfo> Describe(IEnumerable<SerialPortInfo> ports)
    {
        var known = new List<DeviceInfo>();
        var generic = new List<DeviceInfo>();
        foreach (SerialPortInfo port in ports.OrderBy(p => PortSortKey(p.PortName)).ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase))
        {
            if (port.IsBluetooth) continue;

            var properties = new Dictionary<string, string>();
            if (port.UsbId is { } usbId) properties[UsbIdProperty] = usbId;

            if (SerialPortCatalog.Recognise(port) is { } match)
            {
                properties[DialectProperty] = match.Dialect.Name;
                known.Add(new DeviceInfo(AdapterId, port.PortName, $"{match.Name} on {port.PortName}", CapabilitiesFor(match.Dialect))
                {
                    Properties = properties,
                });
            }
            else
            {
                properties[DialectProperty] = SlcanDialect.Lawicel.Name;
                string what = port.Description ?? port.PortName;
                generic.Add(new DeviceInfo(AdapterId, port.PortName, $"SLCAN? {what}", CapabilitiesFor(SlcanDialect.Lawicel))
                {
                    Properties = properties,
                });
            }
        }

        return [.. known, .. generic];
    }

    /// <summary>The dialect to use: the <c>dialect</c> option if given, else what enumeration detected, else Lawicel.</summary>
    public static SlcanDialect ResolveDialect(DeviceInfo device, BusConfig config)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (config.AdapterOptions.TryGetValue(DialectOption, out string? requested))
        {
            return SlcanDialect.FromName(requested)
                ?? throw new ArgumentException($"Unknown SLCAN dialect '{requested}'. Known: {string.Join(", ", SlcanDialect.All.Select(d => d.Name))}.", nameof(config));
        }

        return device.Properties.TryGetValue(DialectProperty, out string? detected) && SlcanDialect.FromName(detected) is { } dialect
            ? dialect
            : SlcanDialect.Lawicel;
    }

    public async ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (device.AdapterId != AdapterId)
        {
            throw new ArgumentException($"Device '{device.DisplayName}' does not belong to the SLCAN adapter.", nameof(device));
        }

        SlcanDialect dialect = ResolveDialect(device, config);
        int baud = DefaultBaudRate;
        if (config.AdapterOptions.TryGetValue(BaudOption, out string? baudText)
            && !int.TryParse(baudText, NumberStyles.Integer, CultureInfo.InvariantCulture, out baud))
        {
            throw new ArgumentException($"The '{BaudOption}' option must be a whole number, not '{baudText}'.", nameof(config));
        }

        // Opening a port and the command handshake are blocking calls; keep them off the caller's thread.
        return await Task.Run<IBusChannel>(() =>
        {
            var port = new SerialPort(device.DeviceId, baud)
            {
                ReadTimeout = 100,
                WriteTimeout = 1000,
                DtrEnable = true,
                RtsEnable = true,
            };
            try
            {
                port.Open();
                return SlcanChannel.Open(port.BaseStream, device, config, dialect, port.Dispose);
            }
            catch
            {
                port.Dispose();
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sorts COM2 before COM10.</summary>
    private static int PortSortKey(string port)
    {
        int i = port.Length;
        while (i > 0 && char.IsDigit(port[i - 1])) i--;
        return int.TryParse(port.AsSpan(i), out int n) ? n : int.MaxValue;
    }
}
