using System.Globalization;
using System.IO.Ports;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Slcan;

/// <summary>
/// SLCAN (Lawicel protocol) devices on serial ports: CANable, USBtin, CANUSB and similar.
/// </summary>
/// <remarks>
/// A serial port cannot say whether an SLCAN device is behind it, and probing random ports could
/// disturb other equipment, so every COM port is listed and the user picks one.
/// Options in <see cref="BusConfig.AdapterOptions"/>: <c>baud</c> (serial speed; default 115200;
/// ignored by USB devices such as CANable, but real RS-232 adapters need the right value).
/// </remarks>
public sealed class SlcanAdapter : IBusAdapter
{
    public const string AdapterId = "slcan";
    public const string BaudOption = "baud";
    public const int DefaultBaudRate = 115_200;

    public static AdapterCapabilities Capabilities { get; } = new()
    {
        SupportsFd = true, // only with CAN FD firmware such as CANable 2.0; the device refuses Yn otherwise
        SupportsXl = false,
        HardwareTimestamps = false,
        ListenOnly = true,
        FixedNominalBitrates = [.. SlcanProtocol.NominalBitrateCodes.Keys.Order()],
        FixedDataBitrates = [.. SlcanProtocol.DataBitrateCodes.Keys.Order()],
    };

    public string Id => AdapterId;

    public string DisplayName => "SLCAN (serial)";

    public bool IsAvailable => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public string? UnavailableReason => IsAvailable ? null : "Serial ports are not supported on this platform.";

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DeviceInfo> devices = SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(PortSortKey)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(port => new DeviceInfo(AdapterId, port, $"SLCAN on {port}", Capabilities))
            .ToList();
        return ValueTask.FromResult(devices);
    }

    public async ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (device.AdapterId != AdapterId)
        {
            throw new ArgumentException($"Device '{device.DisplayName}' does not belong to the SLCAN adapter.", nameof(device));
        }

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
                return SlcanChannel.Open(port.BaseStream, device, config, port.Dispose);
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
