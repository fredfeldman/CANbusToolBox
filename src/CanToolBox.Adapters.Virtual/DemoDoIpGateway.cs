using System.Net;
using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// A DoIP gateway with the demo ECU behind it on its own virtual CAN bus: the gateway at 0x1000, the engine ECU
/// at 0x1001 (7E0/7E8) and the body controller at 0x1002 (6F1/640, extended addressing). For trying DoIP without a car.
/// </summary>
public sealed class DemoDoIpGateway : IAsyncDisposable
{
    public const ushort GatewayAddress = 0x1000;
    public const ushort EngineAddress = 0x1001;
    public const ushort BodyAddress = 0x1002;

    public static readonly byte[] Eid = [0x02, 0xC7, 0xB0, 0x00, 0x13, 0x40];

    private static readonly DeviceInfo GatewayDevice = new(VirtualAdapter.AdapterId, "doip-gateway", "Demo DoIP gateway", new AdapterCapabilities { SupportsFd = true });
    private static readonly DeviceInfo EcuDevice = new(VirtualAdapter.AdapterId, "doip-ecu", "Demo diagnostic ECU", new AdapterCapabilities { SupportsFd = true });

    private readonly DemoEcu _ecu;
    private readonly VirtualChannel _canSide;

    private DemoDoIpGateway(DoIpGateway gateway, DemoEcu ecu, VirtualChannel canSide)
    {
        Gateway = gateway;
        _ecu = ecu;
        _canSide = canSide;
    }

    public DoIpGateway Gateway { get; }

    /// <summary>The routes the demo gateway has.</summary>
    public static IReadOnlyList<DoIpRoute> Routes { get; } =
    [
        new(EngineAddress, "Engine ECU", new IsoTpOptions { TxId = DemoEcu.RequestId, RxId = DemoEcu.ResponseId }),
        new(BodyAddress, "Body controller", new IsoTpOptions
        {
            TxId = DemoEcu.BodyRequestId,
            RxId = DemoEcu.BodyResponseId,
            Addressing = IsoTpAddressing.Extended,
            TargetAddress = DemoEcu.BodyAddress,
            SourceAddress = DemoEcu.TesterAddress,
        }),
    ];

    /// <summary>
    /// Starts the gateway on <paramref name="address"/> (loopback when null). Port 0 picks a free one; a
    /// <see cref="System.Net.Sockets.SocketException"/> when a port is taken.
    /// </summary>
    public static DemoDoIpGateway Start(IPAddress? address = null, int tcpPort = DoIp.Port, int? udpPort = DoIp.Port)
    {
        var bus = new VirtualBus($"doip-demo-{Guid.NewGuid():N}");
        var ecu = new DemoEcu(new VirtualChannel(bus, EcuDevice, new BusConfig { FdEnabled = true, ReceiveOwnMessages = false }));
        var canSide = new VirtualChannel(bus, GatewayDevice, new BusConfig { FdEnabled = true, ReceiveOwnMessages = false });
        var gateway = new DoIpGateway(
            new DoIpGatewayOptions
            {
                Address = address ?? IPAddress.Loopback,
                TcpPort = tcpPort,
                UdpPort = udpPort,
                Vin = DemoEcu.Vin,
                LogicalAddress = GatewayAddress,
                Eid = Eid,
                Name = "Demo DoIP gateway",
                Routes = Routes,
            },
            canSide);
        try
        {
            gateway.Start();
        }
        catch
        {
            gateway.DisposeAsync().AsTask().GetAwaiter().GetResult();
            ecu.DisposeAsync().AsTask().GetAwaiter().GetResult();
            canSide.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return new DemoDoIpGateway(gateway, ecu, canSide);
    }

    /// <summary>
    /// Starts on port 13400 when it is free, otherwise on a free port, with TCP and UDP on the same number so a
    /// discovered entity's port is also where to connect.
    /// </summary>
    public static DemoDoIpGateway StartOnFreePort(IPAddress? address = null)
    {
        try
        {
            return Start(address);
        }
        catch (System.Net.Sockets.SocketException)
        {
        }

        for (int attempt = 0; ; attempt++)
        {
            using var probe = new System.Net.Sockets.TcpListener(address ?? IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            try
            {
                return Start(address, port, port);
            }
            catch (System.Net.Sockets.SocketException) when (attempt < 10)
            {
                // Someone took the port in between; try another.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Gateway.DisposeAsync().ConfigureAwait(false);
        await _ecu.DisposeAsync().ConfigureAwait(false);
        await _canSide.DisposeAsync().ConfigureAwait(false);
    }
}
