using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Network;

public enum BridgeKind
{
    /// <summary>socketcand: a TCP text protocol in front of one SocketCAN interface.</summary>
    Socketcand,

    /// <summary>cannelloni: SocketCAN frames in UDP packets, between two fixed ports.</summary>
    Cannelloni,
}

/// <summary>
/// Where a bridge to a Linux SocketCAN interface is, written as a URL:
/// <c>socketcand://host[:port]/can0</c> (port 29536 by default) or
/// <c>cannelloni://host[:port][?local=port]</c> (both ports 20000 by default).
/// </summary>
public sealed record NetworkEndpoint(BridgeKind Kind, string Host, int Port, string Bus, int LocalPort)
{
    public const int SocketcandPort = 29536;
    public const int CannelloniPort = 20000;

    public static NetworkEndpoint Socketcand(string host, string bus, int port = SocketcandPort) => new(BridgeKind.Socketcand, host, port, bus, 0);

    public static NetworkEndpoint Cannelloni(string host, int port = CannelloniPort, int localPort = CannelloniPort) => new(BridgeKind.Cannelloni, host, port, string.Empty, localPort);

    public string Url => Kind switch
    {
        BridgeKind.Socketcand => $"socketcand://{HostText}:{Port.ToString(CultureInfo.InvariantCulture)}/{Bus}",
        _ => $"cannelloni://{HostText}:{Port.ToString(CultureInfo.InvariantCulture)}?local={LocalPort.ToString(CultureInfo.InvariantCulture)}",
    };

    public string DisplayName => Kind switch
    {
        BridgeKind.Socketcand => $"socketcand: {Bus} on {HostText}",
        _ => $"cannelloni: {HostText}:{Port.ToString(CultureInfo.InvariantCulture)}",
    };

    private string HostText => Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;

    public override string ToString() => Url;

    public static NetworkEndpoint Parse(string text) =>
        TryParse(text, out NetworkEndpoint? endpoint, out string? error) ? endpoint : throw new FormatException(error);

    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NetworkEndpoint? endpoint, out string? error)
    {
        endpoint = null;
        error = "Write socketcand://host[:port]/can0 or cannelloni://host[:port][?local=port].";
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) || uri.Host.Length == 0) return false;
        string host = uri.Host.Trim('[', ']');
        switch (uri.Scheme.ToLowerInvariant())
        {
            case "socketcand":
                string bus = uri.AbsolutePath.Trim('/');
                if (bus.Length == 0 || bus.Contains('/', StringComparison.Ordinal))
                {
                    error = "Name the SocketCAN interface after the host, as in socketcand://192.168.1.10/can0.";
                    return false;
                }

                endpoint = Socketcand(host, bus, uri.IsDefaultPort ? SocketcandPort : uri.Port);
                break;
            case "cannelloni":
                int local = CannelloniPort;
                foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = pair.Split('=', 2);
                    if (kv.Length == 2 && kv[0].Equals("local", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p is > 0 and < 65536)
                    {
                        local = p;
                    }
                    else
                    {
                        error = $"'{pair}' is not understood; the only option is local=<port>.";
                        return false;
                    }
                }

                endpoint = Cannelloni(host, uri.IsDefaultPort ? CannelloniPort : uri.Port, local);
                break;
            default:
                return false;
        }

        error = null;
        return true;
    }

    /// <summary>The device the network adapter opens for this endpoint.</summary>
    public DeviceInfo ToDevice(string? description = null) => new(NetworkAdapter.AdapterId, Url, description is null ? DisplayName : $"{DisplayName} ({description})", Capabilities)
    {
        Properties = new Dictionary<string, string> { ["url"] = Url },
    };

    private AdapterCapabilities Capabilities => new()
    {
        // The bitrate is set on the Linux side (ip link set can0 type can bitrate …); the bridge only carries frames,
        // so the bitrate chosen here only feeds the bus-load figure.
        SupportsFd = Kind == BridgeKind.Cannelloni,
    };
}
