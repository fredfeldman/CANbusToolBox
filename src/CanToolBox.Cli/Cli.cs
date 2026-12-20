using System.Globalization;
using System.Reflection;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;

namespace CanToolBox.Cli;

/// <summary>What a command gets: its arguments, where to write, and the adapters (made on first use).</summary>
internal sealed class CliContext(CliArgs args, TextWriter output, TextWriter error, CancellationToken token, Func<IReadOnlyList<IBusAdapter>> adapters)
{
    private IReadOnlyList<IBusAdapter>? _adapters;

    public CliArgs Args { get; } = args;

    public TextWriter Out { get; } = output;

    public TextWriter Error { get; } = error;

    /// <summary>Cancelled by Ctrl+C.</summary>
    public CancellationToken Token { get; } = token;

    public IReadOnlyList<IBusAdapter> Adapters => _adapters ??= adapters();

    public bool AdaptersMade => _adapters is not null;

    /// <summary>The signal databases given with --dbc.</summary>
    public DbcSet LoadDbc()
    {
        var set = new DbcSet();
        foreach (string path in Args.All("dbc"))
        {
            try
            {
                set.Add(DatabaseFile.Load(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidDataException or OverflowException)
            {
                throw new CliException($"Cannot load {path}: {ex.Message}");
            }
        }

        return set;
    }

    /// <summary>The names for DIDs, trouble codes and routines given with --names.</summary>
    public DiagnosticDatabase LoadNames()
    {
        if (Args.Get("names") is not { } path) return DiagnosticDatabase.Empty;
        try
        {
            return DiagnosticDatabase.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or NotSupportedException)
        {
            throw new CliException($"Cannot load {path}: {ex.Message}");
        }
    }
}

/// <summary>One command: <c>cantoolbox record …</c>.</summary>
internal sealed record CliCommand(string Name, string Arguments, string Summary, IReadOnlyList<CliOption> Options, Func<CliContext, Task<int>> Run, string? Example = null);

/// <summary>
/// The headless command line: record, convert, export, replay, and run scripts and test sequences, on the same
/// core as the app. Exit codes: 0 done (every test passed), 1 a test or script failed, 2 a mistake on the command
/// line, 3 something could not be done (no such device, a file that cannot be read).
/// </summary>
internal static class Cli
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int BadUsage = 2;
    public const int Error = 3;

    private static readonly CliOption Help = new("help", null, "Show this help");
    private static readonly CliOption Dbc = new("dbc", "FILE", "A DBC, LDF, ARXML, KCD or SYM file to decode with, or j1939 for the built-in J1939 groups; give it again for more", Repeatable: true);

    internal static IReadOnlyList<CliCommand> Commands { get; } =
    [
        new("devices", string.Empty, "List the adapters and the devices they find", [], BusCommands.DevicesAsync),
        new("record", string.Empty, "Record a bus to a log file (BLF, MF4, ASC, TRC, CSV, candump) until Ctrl+C, a time limit or a stop trigger",
            [
                .. Devices.BusOptions,
                new("output", "FILE", "The log to write; the extension picks the format (-o)"),
                new("duration", "TIME", "Stop after this long: 30s, 10m, 2h"),
                new("filter", "FILTER", "Only frames that pass, as in the app: 7DF, 100-1FF, !123, fd, err, ch1, data=11..33"),
                new("start", "TRIGGER", "Wait for this frame or signal condition before recording: 7DF, err, EngineSpeed > 3000"),
                new("stop", "TRIGGER", "Stop at this frame or signal condition"),
                new("pre", "SECONDS", "Keep this much from before the start trigger"),
                new("post", "SECONDS", "Go on this long after the stop trigger"),
                new("rearm", null, "After the stop trigger, wait for the start trigger again (numbered files)"),
                new("split-mb", "MB", "Start a new numbered file at about this size"),
                new("split-min", "MINUTES", "Start a new numbered file after this many minutes"),
                Dbc,
            ],
            BusCommands.RecordAsync,
            "cantoolbox record --device virtual:demo -o trace.blf --duration 10s"),
        new("convert", "INPUT OUTPUT", "Convert a log to another format (asc → blf, mf4 → trc …), or a signal database to DBC (arxml, kcd, sym → dbc)",
            [new("filter", "FILTER", "Only frames that pass")],
            FileCommands.ConvertAsync,
            "cantoolbox convert trace.asc trace.blf"),
        new("export", "INPUT OUTPUT", "Decode a log's signals with DBC files to CSV (a column per signal) or MF4",
            [
                Dbc,
                new("long", null, "CSV with a row per value (time, channel, message, signal, value, unit) instead of a column per signal"),
                new("fill-gaps", null, "CSV with a column per signal: repeat the last value so every row is complete"),
            ],
            FileCommands.ExportAsync,
            "cantoolbox export trace.mf4 signals.csv --dbc powertrain.dbc"),
        new("replay", "LOG", "Send a log onto a bus with its original timing",
            [
                .. Devices.BusOptions,
                new("speed", "X", "1 = real time (default), 2 = twice as fast, 0 = as fast as possible"),
                new("loop", null, "Start again at the end until Ctrl+C or --duration"),
                new("filter", "FILTER", "Only send frames that pass"),
                new("duration", "TIME", "Stop after this long"),
            ],
            BusCommands.ReplayAsync,
            "cantoolbox replay trace.blf --device pcan:usb1 --bitrate 250k"),
        new("run", "SCRIPT", "Run a C# script, as in the app's Scripts tab, until it ends, Ctrl+C or --timeout",
            [
                .. Devices.BusOptions,
                Dbc,
                new("timeout", "TIME", "Stop the script after this long (it then fails)"),
                new("log", "FILE", "Also record the bus to this log"),
            ],
            ScriptCommands.RunAsync,
            "cantoolbox run blink.csx --device virtual:demo --dbc demo.dbc"),
        new("test", "SCRIPT", "Run a test sequence (a script with Test(…) blocks) and report pass/fail",
            [
                .. Devices.BusOptions,
                Dbc,
                new("junit", "FILE", "Write a JUnit XML report, for CI servers"),
                new("html", "FILE", "Write an HTML report"),
                new("timeout", "TIME", "Stop after this long, failing what is left (default 10m)"),
                new("log", "FILE", "Also record the bus to this log"),
            ],
            ScriptCommands.TestAsync,
            "cantoolbox test samples\\demo-tests.csx --device virtual:demo --dbc samples\\demo.dbc --junit results.xml"),
        new("detect-bitrate", string.Empty, "Find a bus's bitrate by listening (listen-only) at each standard rate",
            [
                new("device", "DEVICE", "The device, as for the other commands; it must have a listen-only mode"),
                new("rates", "LIST", "Rates to try, in order, such as 500k,250k,1M (default: the standard rates)"),
                new("listen", "TIME", "The longest time to listen at each rate (default 1s)"),
                new("all", null, "Try every rate and take the best, instead of stopping at the first clean one"),
                new("fd", null, "Listen with CAN FD on, so FD frames count"),
                new("data-bitrate", "RATE", "CAN FD data bitrate to listen with (default 2M)"),
            ],
            HealthCommands.DetectBitrateAsync,
            "cantoolbox detect-bitrate --device pcan:usb1"),
        new("health", "[LOG]", "Bus health of a log or a live bus: error frames by type and position, error counters, load",
            [
                .. Devices.BusOptions,
                new("duration", "TIME", "With --device: stop after this long (otherwise Ctrl+C)"),
                new("csv", "FILE", "Write the one-second history (load, frames, errors, TEC, REC, state) as CSV"),
                new("errors", "N", "List the last N error frames"),
                new("fail-on-errors", null, "Exit with 1 if there were error frames, error-passive or bus-off"),
            ],
            HealthCommands.HealthAsync,
            "cantoolbox health trace.blf --bitrate 250k --errors 20"),
        new("uds", "[REQUEST …]", "Send UDS requests (hex) to an ECU on CAN over ISO-TP; read data identifiers and trouble codes by name",
            UdsCommands.Options,
            UdsCommands.RunAsync,
            "cantoolbox uds --device virtual:demo --names samples\\demo-ecu.diag --read \"Engine speed\" --read F190 --dtcs"),
        new("doip-discover", string.Empty, "Find DoIP entities (vehicles, gateways) on the network: vehicle identification over UDP",
            [
                new("address", "IP", "Ask this address only, instead of every network's broadcast and this PC"),
                new("port", "N", "UDP port (default 13400)"),
                new("listen", "TIME", "How long to collect answers (default 2s)"),
                new("vin", "VIN", "Ask only for this VIN"),
            ],
            DoIpCommands.DiscoverAsync,
            "cantoolbox doip-discover"),
        new("doip", "HOST [REQUEST …]", "Connect to a DoIP entity, activate routing and send UDS requests (hex) to an ECU",
            [
                new("target", "ADDR", "The ECU's logical address, hex (default: the entity's own)"),
                new("tester", "ADDR", "Our logical address, hex (default 0E80)"),
                new("activation", "TYPE", "Routing activation type, hex: 00 default, 01 WWH-OBD, E0 central security"),
                new("port", "N", "TCP port, when not in HOST (default 13400)"),
                .. UdsCommands.RequestOptions,
                new("verbose", null, "Show every DoIP message"),
            ],
            DoIpCommands.RequestAsync,
            "cantoolbox doip 192.168.0.10 --target 1001 \"10 03\" \"22 F1 90\" \"19 02 FF\""),
        new("doip-gateway", string.Empty, "Run a DoIP gateway: the demo ECU behind it, or a real bus with --device and --route",
            [
                .. Devices.BusOptions,
                new("route", "LOGICAL=REQ:RESP", "With --device: an ECU behind the gateway, such as 1001=7E0:7E8; give it again for more", Repeatable: true),
                new("vin", "VIN", "With --device: the VIN to announce"),
                new("logical-address", "ADDR", "With --device: the gateway's own logical address, hex (default 1000)"),
                new("address", "IP", "Listen on this address (default 127.0.0.1, this PC only; 0.0.0.0 for every network)"),
                new("port", "N", "TCP and UDP port (default 13400; 0 picks a free one)"),
                new("duration", "TIME", "Stop after this long (otherwise Ctrl+C)"),
                new("verbose", null, "Show connections and refusals"),
            ],
            DoIpCommands.GatewayAsync,
            "cantoolbox doip-gateway --verbose"),
        new("xcp", string.Empty, "Measure and calibrate an ECU with XCP on CAN or CCP and its A2L file: read, write, DAQ",
            XcpCommands.Options,
            XcpCommands.RunAsync,
            "cantoolbox xcp --device virtual:demo --a2l samples\\demo-xcp.a2l --read IdleSpeedTarget --write IdleSpeedTarget=900 --measure EngineSpeed,CoolantTemp --duration 5s"),
        new("serve", string.Empty, "Serve the integration API on this PC: HTTP and WebSocket at /api/v1, MCP at /mcp, socketcand if asked",
            [.. ServeCommands.ServeOptions, Dbc, UdsCommands.Names],
            ServeCommands.ServeAsync,
            "cantoolbox serve --device virtual:demo --dbc samples\\demo.dbc --permission transmit"),
        new("mcp", string.Empty, "Be an MCP server on stdin and stdout, for Claude Code or Claude Desktop to start",
            [.. ServeCommands.McpOptions, Dbc, UdsCommands.Names],
            c => ServeCommands.McpAsync(c, Console.OpenStandardInput(), Console.OpenStandardOutput()),
            "claude mcp add cantoolbox -- cantoolbox mcp --device virtual:demo --dbc samples\\demo.dbc"),
    ];

    /// <param name="network">The virtual buses to use (tests give their own).</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken cancellationToken, VirtualBusNetwork? network = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        output = TextWriter.Synchronized(output);
        error = TextWriter.Synchronized(error);
        if (args.Count == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            if (args.Count > 1 && Find(args[1]) is { } about) WriteHelp(about, output);
            else WriteHelp(output);
            return Ok;
        }

        if (args[0] is "--version")
        {
            output.WriteLine(Version);
            return Ok;
        }

        if (Find(args[0]) is not { } command)
        {
            error.WriteLine($"'{args[0]}' is not a command.");
            WriteHelp(error);
            return BadUsage;
        }

        CliContext? context = null;
        try
        {
            CliArgs parsed = CliArgs.Parse(args.Skip(1).ToList(), [.. command.Options, Help]);
            if (parsed.Has("help"))
            {
                WriteHelp(command, output);
                return Ok;
            }

            context = new CliContext(parsed, output, error, cancellationToken, () => Devices.CreateAll(network));
            return await command.Run(context);
        }
        catch (UsageException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine($"Usage: {Usage(command)}   (cantoolbox {command.Name} --help for more)");
            return BadUsage;
        }
        catch (CliException ex)
        {
            error.WriteLine(ex.Message);
            return Error;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("Stopped.");
            return Failed;
        }
        finally
        {
            if (context is { AdaptersMade: true }) await Devices.DisposeAllAsync(context.Adapters);
        }
    }

    private static CliCommand? Find(string name) => Commands.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string Version =>
        "cantoolbox " + (typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?");

    private static string Usage(CliCommand c) => $"cantoolbox {c.Name}{(c.Arguments.Length > 0 ? " " + c.Arguments : string.Empty)}{(c.Options.Count > 0 ? " [options]" : string.Empty)}";

    private static void WriteHelp(TextWriter w)
    {
        w.WriteLine($"{Version}: CAN, CAN FD and LIN from the command line.");
        w.WriteLine();
        w.WriteLine("Commands:");
        foreach (CliCommand c in Commands) w.WriteLine($"  {c.Name,-9} {c.Summary}");
        w.WriteLine();
        w.WriteLine("cantoolbox COMMAND --help shows a command's options.");
        w.WriteLine("Exit codes: 0 done, 1 a test or the script failed, 2 a mistake on the command line, 3 could not be done.");
    }

    private static void WriteHelp(CliCommand c, TextWriter w)
    {
        w.WriteLine(c.Summary + ".");
        w.WriteLine();
        w.WriteLine($"Usage: {Usage(c)}");
        if (c.Options.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("Options:");
            int width = c.Options.Max(o => Left(o).Length);
            foreach (CliOption o in c.Options) w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {Left(o).PadRight(width)}  {o.Description}"));
        }

        if (c.Example is not null)
        {
            w.WriteLine();
            w.WriteLine("Example:");
            w.WriteLine("  " + c.Example);
        }
    }

    private static string Left(CliOption o) => o.Value is null ? $"--{o.Name}" : $"--{o.Name} {o.Value}";
}
