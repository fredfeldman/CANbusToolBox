using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Network;

/// <summary>
/// Reaches Linux SocketCAN interfaces over the network, through socketcand (TCP) or cannelloni (UDP).
/// Lists the bridges it was told about plus any socketcand server whose beacon it has heard.
/// </summary>
public sealed class NetworkAdapter : IBusAdapter, IDisposable
{
    public const string AdapterId = "network";

    /// <summary>socketcand servers announce themselves by UDP broadcast to this port every 2 seconds.</summary>
    public const int BeaconPort = 42000;

    private readonly Func<IEnumerable<NetworkEndpoint>> _configured;
    private readonly ConcurrentDictionary<string, (NetworkEndpoint Endpoint, string Name, DateTime Seen)> _heard = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    /// <param name="configured">The bridges the user added; read again on every enumeration.</param>
    /// <param name="listenForBeacons">Listen for socketcand beacons on UDP port 42000.</param>
    public NetworkAdapter(Func<IEnumerable<NetworkEndpoint>>? configured = null, bool listenForBeacons = true)
    {
        _configured = configured ?? (() => []);
        if (listenForBeacons) _listener = Task.Run(() => ListenForBeaconsAsync(_stop.Token));
    }

    public string Id => AdapterId;

    public string DisplayName => "Network (socketcand, cannelloni)";

    public bool IsAvailable => true;

    public string? UnavailableReason => null;

    /// <summary>Why listening for beacons failed (for example, another program holds port 42000).</summary>
    public string? BeaconProblem { get; private set; }

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var devices = new List<DeviceInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NetworkEndpoint endpoint in _configured())
        {
            if (seen.Add(endpoint.Url)) devices.Add(endpoint.ToDevice());
        }

        DateTime cutoff = DateTime.UtcNow.AddSeconds(-30);
        foreach ((NetworkEndpoint endpoint, string name, DateTime when) in _heard.Values.OrderBy(h => h.Endpoint.Url, StringComparer.Ordinal))
        {
            if (when >= cutoff && seen.Add(endpoint.Url)) devices.Add(endpoint.ToDevice($"found: {name}"));
        }

        return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
    }

    public async ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (device.AdapterId != AdapterId) throw new ArgumentException($"Device '{device.DisplayName}' does not belong to the network adapter.", nameof(device));
        if (config.XlEnabled) throw new NotSupportedException("socketcand and cannelloni do not carry CAN XL.");
        NetworkEndpoint endpoint = NetworkEndpoint.Parse(device.DeviceId);
        return endpoint.Kind switch
        {
            BridgeKind.Socketcand => await SocketcandChannel.OpenAsync(device, config, endpoint, cancellationToken).ConfigureAwait(false),
            _ => await CannelloniChannel.OpenAsync(device, config, endpoint, cancellationToken).ConfigureAwait(false),
        };
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listener?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // The listener's own failure was already recorded in BeaconProblem.
        }

        _listener = null;
        _stop.Dispose();
    }

    /// <summary>
    /// Reads a socketcand beacon:
    /// <c>&lt;CANBeacon name="pi" type="SocketCAN" description="…"&gt;&lt;URL&gt;can://192.168.1.10:29536&lt;/URL&gt;&lt;Bus name="can0"/&gt;…&lt;/CANBeacon&gt;</c>.
    /// </summary>
    internal static IReadOnlyList<(NetworkEndpoint Endpoint, string Name)> ParseBeacon(string xml, IPAddress? sender = null)
    {
        var found = new List<(NetworkEndpoint, string)>();
        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return found;
        }

        if (root.Name.LocalName != "CANBeacon") return found;
        string name = (string?)root.Attribute("name") ?? "socketcand";
        string? url = root.Element("URL")?.Value;
        if (url is null || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)) return found;
        string host = uri.Host.Trim('[', ']');
        if ((host.Length == 0 || host is "0.0.0.0") && sender is not null) host = sender.ToString();
        int port = uri.IsDefaultPort || uri.Port <= 0 ? NetworkEndpoint.SocketcandPort : uri.Port;
        foreach (XElement bus in root.Elements("Bus"))
        {
            if ((string?)bus.Attribute("name") is { Length: > 0 } busName) found.Add((NetworkEndpoint.Socketcand(host, busName, port), name));
        }

        return found;
    }

    private async Task ListenForBeaconsAsync(CancellationToken ct)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, BeaconPort));
        }
        catch (SocketException ex)
        {
            BeaconProblem = $"Cannot listen for socketcand beacons on UDP {BeaconPort}: {ex.Message}";
            return;
        }

        using (udp)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try
                {
                    packet = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    continue;
                }

                foreach ((NetworkEndpoint endpoint, string name) in ParseBeacon(Encoding.UTF8.GetString(packet.Buffer), packet.RemoteEndPoint.Address))
                {
                    _heard[endpoint.Url] = (endpoint, name, DateTime.UtcNow);
                }
            }
        }
    }
}
