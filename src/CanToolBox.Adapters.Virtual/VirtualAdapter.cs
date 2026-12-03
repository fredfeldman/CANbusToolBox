using CanToolBox.Core;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// Software-only channels for tests and demos. "Virtual 1" and "Virtual 2" share one bus,
/// so a frame sent on one arrives on the other. "Demo traffic" opens a private bus with a
/// <see cref="DemoTrafficGenerator"/> on it.
/// </summary>
public sealed class VirtualAdapter : IBusAdapter
{
    public const string AdapterId = "virtual";
    public const string DemoDeviceId = "demo";
    public const string SharedBusName = "virtual-A";

    private static readonly AdapterCapabilities Capabilities = new()
    {
        SupportsFd = true,
        SupportsXl = true,
        HardwareTimestamps = false,
        ListenOnly = true,
    };

    private readonly VirtualBusNetwork _network;

    public VirtualAdapter(VirtualBusNetwork? network = null) => _network = network ?? VirtualBusNetwork.Shared;

    public string Id => AdapterId;

    public string DisplayName => "Virtual";

    public bool IsAvailable => true;

    public string? UnavailableReason => null;

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DeviceInfo> devices =
        [
            new(AdapterId, DemoDeviceId, "Virtual: demo traffic", Capabilities),
            new(AdapterId, "1", "Virtual 1 (shared bus)", Capabilities),
            new(AdapterId, "2", "Virtual 2 (shared bus)", Capabilities),
        ];
        return ValueTask.FromResult(devices);
    }

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (device.AdapterId != AdapterId)
        {
            throw new ArgumentException($"Device '{device.DisplayName}' does not belong to the virtual adapter.", nameof(device));
        }

        IBusChannel channel;
        if (device.DeviceId == DemoDeviceId)
        {
            VirtualBus bus = new($"demo-{Guid.NewGuid():N}");
            var generator = new DemoTrafficGenerator(bus, config.FdEnabled, config.XlEnabled);
            channel = new VirtualChannel(bus, device, config, generator);
        }
        else
        {
            channel = new VirtualChannel(_network.GetOrCreate(SharedBusName), device, config);
        }

        return ValueTask.FromResult(channel);
    }
}
