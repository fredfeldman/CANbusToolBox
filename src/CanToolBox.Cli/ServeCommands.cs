using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;
using CanToolBox.Integration;
using CanToolBox.Integration.Server;

namespace CanToolBox.Cli;

/// <summary>serve: the integration API (HTTP, WebSocket, MCP, socketcand); mcp: the MCP server on stdin and stdout.</summary>
internal static class ServeCommands
{
    private static readonly CliOption Permission = new("permission", "LEVEL", "What clients may do: observe (read only), transmit (also send frames and diagnostic requests; default) or control (also open channels, record, run scripts, write calibration)");
    private static readonly CliOption Allow = new("allow", "DEVICE", "A device clients may open, such as pcan:usb1, or a prefix ending in * such as virtual:*; give it again for more (default: virtual:* and the --device)", Repeatable: true);

    public static IReadOnlyList<CliOption> ServeOptions { get; } =
    [
        .. Devices.BusOptions,
        Permission,
        Allow,
        new("port", "N", "The HTTP port on 127.0.0.1 and [::1] (default 47800; 0 picks a free one)"),
        new("token-file", "FILE", "Where the access token is kept (default %APPDATA%\\CANbusToolBox\\api-token; made when missing)"),
        new("no-mcp", null, "Do not serve MCP at /mcp"),
        new("socketcand-port", "N", "Also serve the channels as socketcand buses on this port (29536 is usual)"),
        new("duration", "TIME", "Stop after this long (otherwise Ctrl+C)"),
    ];

    public static IReadOnlyList<CliOption> McpOptions { get; } = [.. Devices.BusOptions, Permission, Allow];

    public static async Task<int> ServeAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        int port = (int)(c.Args.Number("port", 0, 65535) ?? ToolBoxServerOptions.DefaultPort);
        int? socketcand = c.Args.Number("socketcand-port", 0, 65535) is double s ? (int)s : null;
        TimeSpan? duration = c.Args.Duration("duration");
        string tokenFile = c.Args.Get("token-file") ?? ApiToken.DefaultPath;
        string token;
        try
        {
            token = ApiToken.LoadOrCreate(tokenFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Cannot read or write the token file {tokenFile}: {ex.Message}");
        }

        await using HeadlessHost host = await StartHostAsync(c, "http");
        host.Activity += (_, a) => c.Out.WriteLine(Line(a));
        ToolBoxServer server;
        try
        {
            server = await ToolBoxServer.StartAsync(host, new ToolBoxServerOptions { Port = port, Token = token, Mcp = !c.Args.Has("no-mcp"), SocketcandPort = socketcand }, c.Token);
        }
        catch (IOException ex)
        {
            throw new CliException($"Cannot listen on port {port}: {ex.Message}");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new CliException($"Cannot listen: {ex.Message}");
        }

        await using (server)
        {
            c.Out.WriteLine($"Serving the CANbus Tool Box API at {server.Address}api/v1 (permission {host.Permission}); the token is in {Path.GetFullPath(tokenFile)}.");
            if (!c.Args.Has("no-mcp")) c.Out.WriteLine($"MCP: {server.Address}mcp (send the token as Authorization: Bearer).");
            if (server.SocketcandPort is { } sp) c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"socketcand: 127.0.0.1:{sp}, bus can0 is channel 1."));
            c.Out.WriteLine("Ctrl+C stops.");
            try
            {
                await Task.Delay(duration ?? Timeout.InfiniteTimeSpan, c.Token);
            }
            catch (OperationCanceledException) when (c.Token.IsCancellationRequested)
            {
                // Ctrl+C.
            }
        }

        c.Out.WriteLine("Stopped.");
        return Cli.Ok;
    }

    /// <summary>MCP on stdin and stdout: only JSON-RPC goes to stdout; what clients do goes to stderr.</summary>
    public static async Task<int> McpAsync(CliContext c, Stream input, Stream output)
    {
        c.Args.NoMoreValuesThan(0);
        await using HeadlessHost host = await StartHostAsync(c, "mcp");
        host.Activity += (_, a) => c.Error.WriteLine(Line(a));
        try
        {
            await McpStdio.RunAsync(host, input, output, c.Token);
        }
        catch (OperationCanceledException) when (c.Token.IsCancellationRequested)
        {
            // Ctrl+C or the client went away.
        }

        return Cli.Ok;
    }

    private static async Task<HeadlessHost> StartHostAsync(CliContext c, string client)
    {
        ToolBoxPermission permission = (c.Args.Get("permission") ?? "transmit").ToLowerInvariant() switch
        {
            "observe" => ToolBoxPermission.Observe,
            "transmit" => ToolBoxPermission.Transmit,
            "control" => ToolBoxPermission.Control,
            string other => throw new UsageException($"--permission: '{other}' is not observe, transmit or control."),
        };
        IReadOnlyList<string> allowed = c.Args.All("allow") is { Count: > 0 } a ? a : ["virtual:*"];
        DbcSet dbc = c.LoadDbc();
        DiagnosticDatabase names = c.LoadNames();
        var host = new HeadlessHost(new HeadlessHostOptions { Permission = permission, AllowedDevices = allowed, ClientName = client, DiagnosticNames = names }, c.Adapters);
        try
        {
            foreach (DbcDatabase db in dbc.Databases) host.Databases.Add(db);
            if (c.Args.Get("device") is { } device)
            {
                // Found the way the other commands find it, then opened by the host as its first channel.
                (_, DeviceInfo info, _) = await Devices.FindAsync(device, c.Args, c.Adapters, c.Token);
                bool log = !DeviceCatalog.IsUrl(device) && DeviceCatalog.IsLog(device);
                var request = new OpenChannelRequest(
                    log || DeviceCatalog.IsUrl(device) ? device : DeviceCatalog.Spec(info),
                    c.Args.Bitrate("bitrate"),
                    c.Args.Has("fd"),
                    c.Args.Bitrate("data-bitrate"),
                    c.Args.Has("listen-only"),
                    log ? c.Args.Number("playback-speed", 0, 1000) : null);
                try
                {
                    await host.OpenAsOwnerAsync(request, c.Token);
                }
                catch (ToolBoxException ex)
                {
                    throw new CliException(ex.Message);
                }
            }

            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static string Line(ActivityDto a) =>
        $"{a.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {a.Client} {a.Operation}{(a.Detail.Length > 0 ? ": " + a.Detail : string.Empty)}{(a.Ok ? string.Empty : " (failed)")}";
}
