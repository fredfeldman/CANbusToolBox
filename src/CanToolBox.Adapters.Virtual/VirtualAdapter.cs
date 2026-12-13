using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// Software-only channels for tests and demos. "Virtual 1" and "Virtual 2" share one bus,
/// so a frame sent on one arrives on the other. "Demo traffic" opens a private bus with a
/// <see cref="DemoTrafficGenerator"/>, a diagnostic ECU and a CANopen I/O node on it. "LIN demo" opens a
/// private LIN bus with a simulated master and two slaves.
/// </summary>
public sealed class VirtualAdapter : IBusAdapter
{
    public const string AdapterId = "virtual";
    public const string DemoDeviceId = "demo";
    public const string LinDemoDeviceId = "lin-demo";
    public const string SharedBusName = "virtual-A";

    private static readonly AdapterCapabilities Capabilities = new()
    {
        SupportsFd = true,
        SupportsXl = true,
        HardwareTimestamps = false,
        ListenOnly = true,
    };

    private static readonly AdapterCapabilities LinCapabilities = new()
    {
        IsLin = true,
        ListenOnly = true,
        FixedNominalBitrates = LinBus.Bitrates,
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
            new(AdapterId, LinDemoDeviceId, "Virtual: LIN demo", LinCapabilities),
        ];
        return ValueTask.FromResult(devices);
    }

    private static readonly DeviceInfo DemoCanOpenDevice = new(AdapterId, "demo-canopen", "Demo CANopen I/O node", new AdapterCapabilities());

    private static readonly DeviceInfo DemoXcpDevice = new(AdapterId, "demo-xcp", "Demo XCP/CCP ECU", new AdapterCapabilities());

    private static readonly DeviceInfo DemoEcuDevice = new(AdapterId, "demo-diagnostics", "Demo diagnostic ECU", new AdapterCapabilities { SupportsFd = true });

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
            var ecuNode = new VirtualChannel(bus, DemoEcuDevice, new BusConfig { FdEnabled = true, ReceiveOwnMessages = false });
            var ecu = new DemoEcu(ecuNode);
            var ioNode = new DemoCanOpenNode(new VirtualChannel(bus, DemoCanOpenDevice, new BusConfig { ReceiveOwnMessages = false }));
            var xcpEcu = new DemoXcpEcu(new VirtualChannel(bus, DemoXcpDevice, new BusConfig { ReceiveOwnMessages = false }));
            channel = new VirtualChannel(bus, device, config, new Companions(ioNode, ecu, xcpEcu, generator));
        }
        else if (device.DeviceId == LinDemoDeviceId)
        {
            VirtualBus bus = new($"lin-demo-{Guid.NewGuid():N}");
            channel = new VirtualChannel(bus, device, config, new DemoLinNetwork(bus));
        }
        else
        {
            channel = new VirtualChannel(_network.GetOrCreate(SharedBusName), device, config);
        }

        return ValueTask.FromResult(channel);
    }

    private sealed class Companions(params IAsyncDisposable[] parts) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (IAsyncDisposable part in parts) await part.DisposeAsync().ConfigureAwait(false);
        }
    }
}
