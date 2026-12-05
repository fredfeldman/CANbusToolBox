using System.Globalization;
using System.Runtime.InteropServices;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Pcan;

/// <summary>PEAK-System interfaces (PCAN-USB, PCAN-USB FD, PCAN-USB Pro FD, …) through PCAN-Basic.</summary>
public sealed class PcanAdapter : IBusAdapter
{
    public const string AdapterId = "pcan";

    private readonly Lazy<string?> _loadError = new(() => NativeLibrary.TryLoad(PcanNative.Library, typeof(PcanAdapter).Assembly, null, out _)
        ? null
        : "PCAN-Basic is not installed. Install PEAK's device driver package, which includes PCANBasic.dll.");

    public string Id => AdapterId;

    public string DisplayName => "PEAK PCAN";

    public bool IsAvailable => _loadError.Value is null;

    public string? UnavailableReason => _loadError.Value;

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>([]);
        return ValueTask.FromResult(Enumerate());
    }

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
        ushort handle = ushort.Parse(device.DeviceId, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ValueTask.FromResult<IBusChannel>(PcanChannel.Open(handle, device, config));
    }

    internal static AdapterCapabilities CapabilitiesFor(bool fd) => new()
    {
        SupportsFd = fd,
        HardwareTimestamps = true,
        ListenOnly = true,
    };

    private static unsafe IReadOnlyList<DeviceInfo> Enumerate()
    {
        var devices = new List<DeviceInfo>();

        // A device plugged in between asking for the count and reading the list makes the buffer too small:
        // leave room for a few more, and ask once more if it still does not fit.
        const int spare = 4;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (PcanNative.GetUInt32(PcanNative.NoneBus, PcanNative.ParamAttachedChannelsCount, out uint count) != PcanNative.Ok) break;
            if (count == 0) return devices;
            var infos = new PcanNative.ChannelInformation[count + spare];
            uint status;
            fixed (PcanNative.ChannelInformation* p = infos)
            {
                status = PcanNative.GetValue(PcanNative.NoneBus, PcanNative.ParamAttachedChannels, p, (uint)(infos.Length * sizeof(PcanNative.ChannelInformation)));
            }

            if (status != PcanNative.Ok) continue;
            foreach (PcanNative.ChannelInformation info in infos)
            {
                if (info.ChannelHandle == 0) continue; // spare room the driver did not fill
                if ((info.ChannelCondition & (PcanNative.ConditionAvailable | PcanNative.ConditionOccupied)) == 0) continue;
                devices.Add(Describe(info));
            }

            return devices;
        }

        // Older PCAN-Basic versions cannot list channels: ask each USB handle instead.
        foreach (ushort handle in PcanNative.UsbHandles)
        {
            if (PcanNative.GetUInt32(handle, PcanNative.ParamChannelCondition, out uint condition) != PcanNative.Ok) continue;
            if ((condition & (PcanNative.ConditionAvailable | PcanNative.ConditionOccupied)) == 0) continue;
            bool fd = PcanNative.GetUInt32(handle, PcanNative.ParamChannelFeatures, out uint features) == PcanNative.Ok
                && (features & PcanNative.FeatureFdCapable) != 0;
            int number = Array.IndexOf(PcanNative.UsbHandles, handle) + 1;
            string name = $"PCAN-USB {number}" + (condition == PcanNative.ConditionOccupied ? " (in use)" : string.Empty);
            devices.Add(new DeviceInfo(AdapterId, handle.ToString("X", CultureInfo.InvariantCulture), name, CapabilitiesFor(fd)));
        }

        return devices;
    }

    internal static DeviceInfo Describe(PcanNative.ChannelInformation info)
    {
        ReadOnlySpan<byte> raw = info.DeviceName;
        int end = raw.IndexOf((byte)0);
        string device = System.Text.Encoding.ASCII.GetString(end < 0 ? raw : raw[..end]).Trim();
        if (device.Length == 0) device = "PCAN";
        bool fd = (info.DeviceFeatures & PcanNative.FeatureFdCapable) != 0;
        string name = $"{device} CAN{info.ControllerNumber + 1}";
        if (info.DeviceId != 0) name += $" (device {info.DeviceId})";
        if (info.ChannelCondition == PcanNative.ConditionOccupied) name += " (in use)";

        return new DeviceInfo(AdapterId, info.ChannelHandle.ToString("X", CultureInfo.InvariantCulture), name, CapabilitiesFor(fd))
        {
            Properties = new Dictionary<string, string>
            {
                ["handle"] = $"0x{info.ChannelHandle:X}",
                ["deviceId"] = info.DeviceId.ToString(CultureInfo.InvariantCulture),
            },
        };
    }
}
