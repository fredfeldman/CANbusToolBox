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

namespace CanToolBox.Cli;

/// <summary>A runtime problem (no such device, a file that cannot be read): the message is shown and the exit code is 3.</summary>
internal sealed class CliException(string message) : Exception(message);

/// <summary>The adapters, and how a <c>--device</c> text picks one device.</summary>
internal static class Devices
{
    /// <summary>The options every command that opens a bus takes.</summary>
    public static IReadOnlyList<CliOption> BusOptions { get; } =
    [
        new("device", "DEVICE", "The device: adapter:id as 'devices' lists it (virtual:demo, slcan:COM5, pcan:…), part of its name, socketcand://host/can0, or a log file to play back as a bus"),
        new("bitrate", "RATE", "Nominal bitrate, such as 500k (default), 250k or 1M; the baud rate on LIN (default 19.2k)"),
        new("fd", null, "Open as CAN FD"),
        new("data-bitrate", "RATE", "CAN FD data bitrate (default 2M)"),
        new("listen-only", null, "Never acknowledge or send"),
        new("playback-speed", "X", "A log file as the bus: 1 = real time (default), 0 = as fast as possible"),
    ];

    /// <summary>Every adapter the app knows. Those whose driver is missing say so in <see cref="IBusAdapter.UnavailableReason"/>.</summary>
    public static IReadOnlyList<IBusAdapter> CreateAll(VirtualBusNetwork? network = null) =>
    [
        new VirtualAdapter(network), new SlcanAdapter(), new GsUsbAdapter(), new PcanAdapter(), new KvaserAdapter(), new VectorAdapter(),
        new PlinAdapter(), new NetworkAdapter(listenForBeacons: false), new LogPlaybackAdapter(),
    ];

    /// <summary>The text that picks <paramref name="device"/> with --device.</summary>
    public static string Spec(DeviceInfo device) => $"{device.AdapterId}:{device.DeviceId}";

    /// <summary>Opens the bus the command's options describe.</summary>
    public static async Task<IBusChannel> OpenAsync(CliArgs args, IReadOnlyList<IBusAdapter> adapters, CancellationToken cancellationToken)
    {
        string spec = args.Required("device");
        (IBusAdapter adapter, DeviceInfo device, Dictionary<string, string> options) = await FindAsync(spec, args, adapters, cancellationToken);
        bool lin = device.Capabilities.IsLin;
        bool fd = args.Has("fd");
        if (fd && !device.Capabilities.SupportsFd) throw new CliException($"{device.DisplayName} cannot do CAN FD.");
        if (args.Has("listen-only") && !device.Capabilities.ListenOnly) throw new CliException($"{device.DisplayName} has no listen-only mode.");
        var config = new BusConfig
        {
            Channel = 1,
            NominalBitrate = args.Bitrate("bitrate") ?? (lin ? 19_200 : 500_000),
            FdEnabled = fd,
            DataBitrate = args.Bitrate("data-bitrate") ?? 2_000_000,
            ListenOnly = args.Has("listen-only"),
            AdapterOptions = options,
        };

        try
        {
            return await adapter.OpenAsync(device, config, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CliException($"Cannot open {device.DisplayName}: {ex.Message}");
        }
    }

    /// <summary>Finds the device a --device text names, without opening it.</summary>
    public static async Task<(IBusAdapter Adapter, DeviceInfo Device, Dictionary<string, string> Options)> FindAsync(string spec, CliArgs args, IReadOnlyList<IBusAdapter> adapters, CancellationToken ct)
    {
        var options = new Dictionary<string, string>();

        // socketcand://host/can0 or cannelloni://host:port
        if (spec.Contains("://", StringComparison.Ordinal))
        {
            if (!NetworkEndpoint.TryParse(spec, out NetworkEndpoint? endpoint, out string? error)) throw new UsageException($"--device: {error}");
            IBusAdapter network = adapters.OfType<NetworkAdapter>().First();
            return (network, endpoint.ToDevice(), options);
        }

        // A log file played back as if it were the bus.
        string? file = spec.StartsWith("playback:", StringComparison.OrdinalIgnoreCase) ? spec["playback:".Length..] : IsLog(spec) ? spec : null;
        if (file is not null)
        {
            if (!File.Exists(file)) throw new CliException($"The log file {file} does not exist.");
            options[LogPlaybackAdapter.FileOption] = Path.GetFullPath(file);
            options[LogPlaybackAdapter.SpeedOption] = (args.Number("playback-speed", 0, 1000) ?? 1).ToString(CultureInfo.InvariantCulture);
            return (adapters.OfType<LogPlaybackAdapter>().First(), LogPlaybackAdapter.Device, options);
        }

        if (args.Has("playback-speed")) throw new UsageException("--playback-speed is for a log file played back as the bus.");

        // adapter:id, as 'devices' lists it.
        int colon = spec.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && adapters.FirstOrDefault(a => a.Id.Equals(spec[..colon], StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            if (!named.IsAvailable) throw new CliException($"{named.DisplayName} cannot be used: {named.UnavailableReason}");
            string id = spec[(colon + 1)..];
            IReadOnlyList<DeviceInfo> found = await named.EnumerateAsync(ct);
            DeviceInfo device = found.FirstOrDefault(d => d.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new CliException(found.Count == 0
                    ? $"{named.DisplayName} finds no device."
                    : $"{named.DisplayName} has no device '{id}'. It has: {string.Join(", ", found.Select(Spec))}.");
            return (named, device, options);
        }

        // Part of a device's name.
        var matches = new List<(IBusAdapter Adapter, DeviceInfo Device)>();
        foreach (IBusAdapter adapter in adapters.Where(a => a.IsAvailable))
        {
            foreach (DeviceInfo d in await adapter.EnumerateAsync(ct))
            {
                if (d.DisplayName.Contains(spec, StringComparison.OrdinalIgnoreCase)) matches.Add((adapter, d));
            }
        }

        return matches.Count switch
        {
            1 => (matches[0].Adapter, matches[0].Device, options),
            0 => throw new CliException($"No device is called '{spec}'. Run 'cantoolbox devices' to list them."),
            _ => throw new CliException($"'{spec}' matches {matches.Count} devices: {string.Join(", ", matches.Select(m => Spec(m.Device)))}. Give one of these."),
        };
    }

    private static bool IsLog(string spec)
    {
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

    public static async ValueTask DisposeAllAsync(IEnumerable<IBusAdapter> adapters)
    {
        foreach (IBusAdapter a in adapters)
        {
            if (a is IAsyncDisposable ad) await ad.DisposeAsync();
            else if (a is IDisposable d) d.Dispose();
        }
    }
}
