using System.Collections.Concurrent;
using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Adapters.GsUsb;

/// <summary>
/// candleLight and other gs_usb adapters (CANable with candleLight firmware, CANtact, CES CANext FD, …),
/// reached directly through WinUSB. The firmware's Microsoft OS descriptors make Windows bind WinUSB
/// on its own, so no driver install is needed.
/// </summary>
public sealed class GsUsbAdapter : IBusAdapter
{
    public const string AdapterId = "gsusb";

    /// <summary>The DeviceInterfaceGUID candleLight firmware announces.</summary>
    public static readonly Guid InterfaceGuid = new("c15b4308-04d3-11e6-b3ea-6057189e6443");

    /// <summary>Devices this process has open, so enumerating does not try to open them again.</summary>
    internal static readonly ConcurrentDictionary<string, IReadOnlyList<DeviceInfo>> OpenDevices = new(StringComparer.OrdinalIgnoreCase);

    public string Id => AdapterId;

    public string DisplayName => "candleLight / gs_usb";

    public bool IsAvailable => OperatingSystem.IsWindows();

    public string? UnavailableReason => IsAvailable ? null : "gs_usb through WinUSB needs Windows.";

    public async ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        // SetupAPI and opening each device are blocking calls; keep them off the caller's thread.
        return await Task.Run<IReadOnlyList<DeviceInfo>>(() =>
        {
            var devices = new List<DeviceInfo>();
            foreach (string path in WinUsbNative.FindDevicePaths(InterfaceGuid))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (OpenDevices.TryGetValue(path, out IReadOnlyList<DeviceInfo>? known))
                {
                    devices.AddRange(known);
                    continue;
                }

                devices.AddRange(Probe(path));
            }

            return devices;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        string path = device.Properties["path"];
        byte channel = byte.Parse(device.Properties["channel"], CultureInfo.InvariantCulture);

        // Control transfers block; keep them off the caller's thread.
        return await Task.Run<IBusChannel>(() => GsUsbChannel.Open(path, channel, device, config), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a device briefly to learn its channels and what each can do. Never throws: a device that is in use
    /// or answers oddly is still listed, and does not hide the other devices.
    /// </summary>
    private static List<DeviceInfo> Probe(string path)
    {
        string product = GsUsbProtocol.ProductName(0, 0);
        string usb = "?";
        var result = new List<DeviceInfo>();
        try
        {
            (ushort vid, ushort pid) = WinUsbNative.UsbIds(path);
            product = GsUsbProtocol.ProductName(vid, pid);
            usb = $"{vid:X4}:{pid:X4}";
            using GsUsbDevice device = GsUsbDevice.Open(path);
            device.ControlOut(GsUsbProtocol.ReqHostFormat, 1, GsUsbProtocol.UInt32(GsUsbProtocol.HostFormatMagic));
            GsUsbProtocol.DeviceConfig config = GsUsbProtocol.ParseDeviceConfig(device.ControlIn(GsUsbProtocol.ReqDeviceConfig, 1, GsUsbProtocol.DeviceConfigSize));
            for (int ch = 0; ch < config.ChannelCount; ch++)
            {
                GsUsbProtocol.BtConst bt = GsUsbProtocol.ParseBtConst(device.ControlIn(GsUsbProtocol.ReqBtConst, (ushort)ch, GsUsbProtocol.BtConstSize));
                result.Add(Describe(path, product, usb, ch, config.ChannelCount, bt.Features));
            }
        }
        catch (IOException)
        {
            // In use by another program, or a reply too short to read: list it so the user sees it, without knowing its features.
            result.Clear();
            result.Add(Describe(path, product + " (in use?)", usb, 0, 1, 0));
        }
        catch (Exception)
        {
            result.Clear();
            result.Add(Describe(path, product + " (not readable)", usb, 0, 1, 0));
        }

        return result;
    }

    internal static DeviceInfo Describe(string path, string product, string usb, int channel, int channelCount, uint features)
    {
        string name = channelCount > 1 ? $"{product} CAN{channel + 1}" : product;
        var caps = new AdapterCapabilities
        {
            SupportsFd = (features & GsUsbProtocol.FeatureFd) != 0,
            HardwareTimestamps = (features & GsUsbProtocol.FeatureHwTimestamp) != 0,
            ListenOnly = (features & GsUsbProtocol.FeatureListenOnly) != 0,
            SwitchableTermination = (features & GsUsbProtocol.FeatureTermination) != 0,
        };
        return new DeviceInfo(AdapterId, $"{path}|{channel}", name, caps)
        {
            Properties = new Dictionary<string, string>
            {
                ["path"] = path,
                ["channel"] = channel.ToString(CultureInfo.InvariantCulture),
                ["usb"] = usb,
                ["features"] = $"0x{features:X}",
            },
        };
    }
}
