using System.Globalization;
using System.Runtime.InteropServices;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Vector;

/// <summary>Vector interfaces (VN1610/1630/1640, VN16xx, VN5xxx, …) and Vector's virtual channels, through the XL Driver Library.</summary>
public sealed class VectorAdapter : IBusAdapter
{
    public const string AdapterId = "vector";

    /// <summary>The application name the channels are opened under, as shown in Vector Hardware Config.</summary>
    public const string ApplicationName = "CANbus Tool Box";

    private static readonly Lazy<string?> LoadError = new(() =>
        NativeLibrary.TryLoad(VectorNative.Library, typeof(VectorAdapter).Assembly, null, out _)
            ? null
            : "The Vector XL Driver Library is not installed. Install the Vector driver setup, which includes vxlapi64.dll.");

    public string Id => AdapterId;

    public string DisplayName => "Vector";

    public bool IsAvailable => LoadError.Value is null;

    public string? UnavailableReason => LoadError.Value;

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>([]);
        IReadOnlyList<VectorNative.ChannelConfig> channels = ReadChannels();
        var devices = new List<DeviceInfo>();
        foreach (VectorNative.ChannelConfig c in channels)
        {
            if ((c.BusCapabilities & VectorNative.BusActiveCapCan) == 0) continue;
            devices.Add(Describe(c));
        }

        return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
    }

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
        ulong mask = ulong.Parse(device.Properties["mask"].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ValueTask.FromResult<IBusChannel>(VectorChannel.Open(mask, device, config));
    }

    internal static DeviceInfo Describe(VectorNative.ChannelConfig c)
    {
        string name = c.Name.Length > 0 ? c.Name : $"Vector channel {c.ChannelIndex + 1}";
        if (c.SerialNumber != 0 && c.HwType != VectorNative.HwTypeVirtual) name += $", S/N {c.SerialNumber}";
        var caps = new AdapterCapabilities
        {
            SupportsFd = (c.ChannelCapabilities & VectorNative.ChannelCanFdIsoSupport) != 0,
            HardwareTimestamps = true,
            ListenOnly = true,
        };
        return new DeviceInfo(AdapterId, c.ChannelIndex.ToString(CultureInfo.InvariantCulture), name, caps)
        {
            Properties = new Dictionary<string, string>
            {
                ["mask"] = $"0x{c.ChannelMask:X}",
                ["hwType"] = c.HwType.ToString(CultureInfo.InvariantCulture),
                ["serial"] = c.SerialNumber.ToString(CultureInfo.InvariantCulture),
                ["transceiver"] = c.TransceiverName,
            },
        };
    }

    private static unsafe IReadOnlyList<VectorNative.ChannelConfig> ReadChannels()
    {
        Check(VectorNative.OpenDriver(), "open the driver");
        try
        {
            return ReadChannelsWithDriverOpen();
        }
        finally
        {
            VectorNative.CloseDriver();
        }
    }

    /// <summary>Reads the channel list; the caller has the driver open.</summary>
    internal static unsafe IReadOnlyList<VectorNative.ChannelConfig> ReadChannelsWithDriverOpen()
    {
        byte[] buffer = new byte[VectorNative.DriverConfigBufferSize];
        fixed (byte* p = buffer)
        {
            Check(VectorNative.GetDriverConfig(p), "read the channel list");
        }

        return VectorNative.ParseDriverConfig(buffer);
    }

    internal static void Check(short status, string what)
    {
        if (status != VectorNative.Success) throw new IOException($"Vector could not {what}: {VectorNative.ErrorText(status)}");
    }
}
