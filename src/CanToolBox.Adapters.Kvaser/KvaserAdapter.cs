using System.Globalization;
using System.Runtime.InteropServices;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Kvaser;

/// <summary>Kvaser interfaces (Leaf, U100, Memorator, …) and Kvaser's virtual channels, through CANlib.</summary>
public sealed class KvaserAdapter : IBusAdapter
{
    public const string AdapterId = "kvaser";

    private static readonly Lazy<string?> LoadError = new(() =>
    {
        if (!NativeLibrary.TryLoad(KvaserNative.Library, typeof(KvaserAdapter).Assembly, null, out _))
        {
            return "Kvaser CANlib is not installed. Install the Kvaser drivers for Windows, which include canlib32.dll.";
        }

        KvaserNative.InitializeLibrary();
        return null;
    });

    public string Id => AdapterId;

    public string DisplayName => "Kvaser";

    public bool IsAvailable => LoadError.Value is null;

    public string? UnavailableReason => LoadError.Value;

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>([]);
        int status = KvaserNative.GetNumberOfChannels(out int count);
        if (status != KvaserNative.Ok) throw new IOException($"CANlib could not count channels: {KvaserNative.ErrorText(status)}");

        var devices = new List<DeviceInfo>();
        for (int channel = 0; channel < count; channel++)
        {
            uint caps = KvaserNative.GetUInt32(channel, KvaserNative.DataChannelCap) ?? 0;
            string name = KvaserNative.GetString(channel, KvaserNative.DataChannelName)
                ?? KvaserNative.GetString(channel, KvaserNative.DataDevDescrAscii)
                ?? $"Kvaser channel {channel}";
            ulong serial = KvaserNative.GetUInt64(channel, KvaserNative.DataCardSerialNo) ?? 0;
            if (serial != 0 && (caps & KvaserNative.CapVirtual) == 0) name += $", S/N {serial}";

            devices.Add(new DeviceInfo(AdapterId, channel.ToString(CultureInfo.InvariantCulture), name, CapabilitiesFor(caps))
            {
                Properties = new Dictionary<string, string>
                {
                    ["channel"] = channel.ToString(CultureInfo.InvariantCulture),
                    ["capabilities"] = $"0x{caps:X}",
                    ["serial"] = serial.ToString(CultureInfo.InvariantCulture),
                },
            });
        }

        return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
    }

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
        int channel = int.Parse(device.DeviceId, CultureInfo.InvariantCulture);
        return ValueTask.FromResult<IBusChannel>(KvaserChannel.Open(channel, device, config));
    }

    internal static AdapterCapabilities CapabilitiesFor(uint caps) => new()
    {
        SupportsFd = (caps & KvaserNative.CapCanFd) != 0,
        HardwareTimestamps = true,
        ListenOnly = true,
    };
}
