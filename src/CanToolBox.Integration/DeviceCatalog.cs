using System.Globalization;
using CanToolBox.Adapters.GsUsb;
using CanToolBox.Adapters.Kvaser;
using CanToolBox.Adapters.Network;
using CanToolBox.Adapters.Pcan;
using CanToolBox.Adapters.Plin;
using CanToolBox.Adapters.Slcan;
using CanToolBox.Adapters.Vector;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Logging;

namespace CanToolBox.Integration;

/// <summary>A device found from a device text, not opened yet.</summary>
public sealed record FoundDevice(IBusAdapter Adapter, DeviceInfo Device, IReadOnlyDictionary<string, string> Options);

/// <summary>The adapters, and how a device text (<c>virtual:demo</c>, part of a name, a URL, a log file) picks one device.</summary>
public static class DeviceCatalog
{
    /// <summary>Every adapter the tool box knows. Those whose driver is missing say so in <see cref="IBusAdapter.UnavailableReason"/>.</summary>
    public static IReadOnlyList<IBusAdapter> CreateAll(VirtualBusNetwork? network = null) =>
    [
        new VirtualAdapter(network), new SlcanAdapter(), new GsUsbAdapter(), new PcanAdapter(), new KvaserAdapter(), new VectorAdapter(),
        new PlinAdapter(), new NetworkAdapter(listenForBeacons: false), new LogPlaybackAdapter(),
    ];

    /// <summary>The text that picks <paramref name="device"/>: <c>adapter:id</c>.</summary>
    public static string Spec(DeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return $"{device.AdapterId}:{device.DeviceId}";
    }

    /// <summary>True for <c>socketcand://…</c> and <c>cannelloni://…</c>.</summary>
    public static bool IsUrl(string spec) => spec?.Contains("://", StringComparison.Ordinal) == true;

    /// <summary>True for a log file to play back as the bus: <c>playback:file</c>, or a name with a log extension.</summary>
    public static bool IsLog(string spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.StartsWith("playback:", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            LogFormats.ForPath(spec);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the device <paramref name="spec"/> names, without opening it. Throws <see cref="ToolBoxException"/>:
    /// <see cref="ToolBoxErrorKind.BadRequest"/> for a malformed text, <see cref="ToolBoxErrorKind.NotFound"/> when no
    /// device or more than one matches, <see cref="ToolBoxErrorKind.Failed"/> when the adapter cannot be used.
    /// </summary>
    /// <param name="playbackSpeed">For a log file: 1 = real time (default), 0 = as fast as possible.</param>
    public static async Task<FoundDevice> FindAsync(string spec, IReadOnlyList<IBusAdapter> adapters, double? playbackSpeed = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spec);
        ArgumentNullException.ThrowIfNull(adapters);
        var options = new Dictionary<string, string>();

        // socketcand://host/can0 or cannelloni://host:port
        if (IsUrl(spec))
        {
            if (!NetworkEndpoint.TryParse(spec, out NetworkEndpoint? endpoint, out string? error)) throw new ToolBoxException(ToolBoxErrorKind.BadRequest, error ?? "Not a network device.");
            IBusAdapter network = adapters.OfType<NetworkAdapter>().FirstOrDefault() ?? throw new ToolBoxException(ToolBoxErrorKind.Failed, "There is no network adapter.");
            return new FoundDevice(network, endpoint.ToDevice(), options);
        }

        // A log file played back as if it were the bus.
        if (IsLog(spec))
        {
            string file = spec.StartsWith("playback:", StringComparison.OrdinalIgnoreCase) ? spec["playback:".Length..] : spec;
            if (!File.Exists(file)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The log file {file} does not exist.");
            options[LogPlaybackAdapter.FileOption] = Path.GetFullPath(file);
            options[LogPlaybackAdapter.SpeedOption] = (playbackSpeed ?? 1).ToString(CultureInfo.InvariantCulture);
            IBusAdapter playback = adapters.OfType<LogPlaybackAdapter>().FirstOrDefault() ?? throw new ToolBoxException(ToolBoxErrorKind.Failed, "There is no log playback adapter.");
            return new FoundDevice(playback, LogPlaybackAdapter.Device, options);
        }

        // adapter:id, as the device list shows it.
        int colon = spec.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && adapters.FirstOrDefault(a => a.Id.Equals(spec[..colon], StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            if (!named.IsAvailable) throw new ToolBoxException(ToolBoxErrorKind.Failed, $"{named.DisplayName} cannot be used: {named.UnavailableReason}");
            string id = spec[(colon + 1)..];
            IReadOnlyList<DeviceInfo> found = await named.EnumerateAsync(ct).ConfigureAwait(false);
            DeviceInfo device = found.FirstOrDefault(d => d.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, found.Count == 0
                    ? $"{named.DisplayName} finds no device."
                    : $"{named.DisplayName} has no device '{id}'. It has: {string.Join(", ", found.Select(Spec))}.");
            return new FoundDevice(named, device, options);
        }

        // Part of a device's name.
        var matches = new List<(IBusAdapter Adapter, DeviceInfo Device)>();
        foreach (IBusAdapter adapter in adapters.Where(a => a.IsAvailable))
        {
            foreach (DeviceInfo d in await adapter.EnumerateAsync(ct).ConfigureAwait(false))
            {
                if (d.DisplayName.Contains(spec, StringComparison.OrdinalIgnoreCase)) matches.Add((adapter, d));
            }
        }

        return matches.Count switch
        {
            1 => new FoundDevice(matches[0].Adapter, matches[0].Device, options),
            0 => throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"No device is called '{spec}'. List them with 'cantoolbox devices'."),
            _ => throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"'{spec}' matches {matches.Count} devices: {string.Join(", ", matches.Select(m => Spec(m.Device)))}. Give one of these."),
        };
    }

    /// <summary>
    /// The bus settings for <paramref name="device"/>, checked against what it can do. Throws
    /// <see cref="ToolBoxException"/> (<see cref="ToolBoxErrorKind.BadRequest"/>) when it cannot do FD or listen-only.
    /// </summary>
    public static BusConfig Config(DeviceInfo device, int channel, int? bitrate, bool fd, int? dataBitrate, bool listenOnly, IReadOnlyDictionary<string, string>? options = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        bool lin = device.Capabilities.IsLin;
        if (fd && !device.Capabilities.SupportsFd) throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"{device.DisplayName} cannot do CAN FD.");
        if (listenOnly && !device.Capabilities.ListenOnly) throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"{device.DisplayName} has no listen-only mode.");
        if (bitrate is <= 0 || dataBitrate is <= 0) throw new ToolBoxException(ToolBoxErrorKind.BadRequest, "A bitrate must be above 0.");
        return new BusConfig
        {
            Channel = channel,
            NominalBitrate = bitrate ?? (lin ? 19_200 : 500_000),
            FdEnabled = fd,
            DataBitrate = dataBitrate ?? 2_000_000,
            ListenOnly = listenOnly,
            AdapterOptions = options is null ? new Dictionary<string, string>() : new Dictionary<string, string>(options),
        };
    }

    public static async ValueTask DisposeAllAsync(IEnumerable<IBusAdapter> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        foreach (IBusAdapter a in adapters)
        {
            if (a is IAsyncDisposable ad) await ad.DisposeAsync().ConfigureAwait(false);
            else if (a is IDisposable d) d.Dispose();
        }
    }
}
