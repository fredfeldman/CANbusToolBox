using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Integration;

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
    public static IReadOnlyList<IBusAdapter> CreateAll(VirtualBusNetwork? network = null) => DeviceCatalog.CreateAll(network);

    /// <summary>The text that picks <paramref name="device"/> with --device.</summary>
    public static string Spec(DeviceInfo device) => DeviceCatalog.Spec(device);

    /// <summary>Opens the bus the command's options describe.</summary>
    public static async Task<IBusChannel> OpenAsync(CliArgs args, IReadOnlyList<IBusAdapter> adapters, CancellationToken cancellationToken)
    {
        (IBusAdapter adapter, DeviceInfo device, Dictionary<string, string> options) = await FindAsync(args.Required("device"), args, adapters, cancellationToken);
        BusConfig config;
        try
        {
            config = DeviceCatalog.Config(device, 1, args.Bitrate("bitrate"), args.Has("fd"), args.Bitrate("data-bitrate"), args.Has("listen-only"), options);
        }
        catch (ToolBoxException ex)
        {
            throw new CliException(ex.Message);
        }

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
        bool log = !DeviceCatalog.IsUrl(spec) && DeviceCatalog.IsLog(spec);
        if (!log && args.Has("playback-speed")) throw new UsageException("--playback-speed is for a log file played back as the bus.");
        double? speed = log ? args.Number("playback-speed", 0, 1000) : null;
        try
        {
            FoundDevice found = await DeviceCatalog.FindAsync(spec, adapters, speed, ct);
            return (found.Adapter, found.Device, new Dictionary<string, string>(found.Options));
        }
        catch (ToolBoxException ex) when (ex.Kind == ToolBoxErrorKind.BadRequest)
        {
            throw new UsageException($"--device: {ex.Message}");
        }
        catch (ToolBoxException ex)
        {
            throw new CliException(ex.Message);
        }
    }

    public static ValueTask DisposeAllAsync(IEnumerable<IBusAdapter> adapters) => DeviceCatalog.DisposeAllAsync(adapters);
}
