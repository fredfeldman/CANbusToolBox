using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Cli;

/// <summary>Diagnostics over IP: doip-discover, doip and doip-gateway.</summary>
internal static class DoIpCommands
{
    public static async Task<int> DiscoverAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        IPAddress? address = c.Args.Get("address") is { } a ? ParseIp(a, "address") : null;
        var options = new DoIpDiscoveryOptions
        {
            Address = address,
            Port = Port(c.Args) ?? DoIp.Port,
            Listen = c.Args.Duration("listen") ?? TimeSpan.FromSeconds(2),
            Vin = c.Args.Get("vin"),
        };
        if (options.Vin is { Length: not 17 } vin) throw new UsageException($"--vin: a VIN has 17 characters; '{vin}' has {vin.Length}.");

        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Asking {(address is null ? "every network and this PC" : address.ToString())} on UDP {options.Port} for {(options.Vin is null ? "vehicle identification" : "VIN " + options.Vin)}, {options.Listen.TotalSeconds:0.#} s."));
        IReadOnlyList<DoIpEntity> found;
        try
        {
            found = await DoIpDiscovery.DiscoverAsync(options, c.Token);
        }
        catch (SocketException ex)
        {
            throw new CliException("Discovery failed: " + ex.Message);
        }

        if (found.Count == 0)
        {
            c.Out.WriteLine("No DoIP entity answered.");
            return Cli.Failed;
        }

        foreach (DoIpEntity e in found)
        {
            c.Out.WriteLine($"{e.EndPoint}  logical address {DoIp.Address(e.LogicalAddress)}  VIN {e.Vin}");
            c.Out.WriteLine($"  EID {e.EidText}  GID {e.GidText}  further action: {e.FurtherActionText}  DoIP version 0x{e.Version:X2}");
            try
            {
                DoIpEntityStatus status = await DoIpDiscovery.GetEntityStatusAsync(e.EndPoint, TimeSpan.FromSeconds(1), c.Token);
                c.Out.WriteLine($"  status: {status}");
                byte power = await DoIpDiscovery.GetPowerModeAsync(e.EndPoint, TimeSpan.FromSeconds(1), c.Token);
                c.Out.WriteLine($"  power mode: {DoIp.PowerModeName(power)}");
            }
            catch (Exception ex) when (ex is TimeoutException or DoIpException or SocketException)
            {
                c.Out.WriteLine($"  {ex.Message}");
            }
        }

        return Cli.Ok;
    }

    public static async Task<int> RequestAsync(CliContext c)
    {
        (string host, int port) = ParseHost(c.Args.Value(0, "DoIP entity's address"));
        if (Port(c.Args) is int given) port = given;
        List<byte[]> requests = [];
        foreach (string text in c.Args.Values.Skip(1))
        {
            byte[] request;
            try
            {
                request = UdsClient.ParseHex(text);
            }
            catch (FormatException ex)
            {
                throw new UsageException(ex.Message);
            }

            if (request.Length == 0) throw new UsageException("A request needs at least one byte, such as \"22 F1 90\".");
            requests.Add(request);
        }

        var options = new DoIpConnectionOptions
        {
            Host = host,
            Port = port,
            TesterAddress = Address(c.Args, "tester") ?? DoIp.DefaultTesterAddress,
            ActivationType = c.Args.Get("activation") is { } act ? ParseHexByte(act, "activation") : (byte)0,
        };
        if (!DoIp.IsTesterAddress(options.TesterAddress)) throw new UsageException("--tester: tester addresses run from 0E00 to 0FFF.");
        TimeSpan timeout = c.Args.Duration("timeout") ?? TimeSpan.FromSeconds(2);
        bool verbose = c.Args.Has("verbose");

        DoIpConnection connection;
        try
        {
            connection = await DoIpConnection.ConnectAsync(options, c.Token);
        }
        catch (DoIpException ex)
        {
            throw new CliException(ex.Message);
        }

        await using (connection)
        {
            if (verbose) connection.Traffic += (_, t) => c.Out.WriteLine($"  {(t.Sent ? "→" : "←")} DoIP {t.Message}");
            ushort target = Address(c.Args, "target") ?? connection.Activation.EntityAddress;
            c.Out.WriteLine($"Connected to {host}:{port}: routing {connection.Activation}.");
            if (requests.Count == 0) return Cli.Ok;

            using DoIpChannel transport = connection.OpenChannel(target);
            var uds = new UdsClient(transport) { ResponseTimeout = timeout };
            int failed = 0;
            foreach (byte[] request in requests)
            {
                c.Out.WriteLine($"→ {DoIp.Address(target)}  {UdsClient.Hex(request)}   {Uds.ServiceName(request[0])}");
                var clock = Stopwatch.StartNew();
                try
                {
                    byte[] answer = await uds.RequestAsync(request, cancellationToken: c.Token);
                    string text = request[0] == 0x22 && answer.Length > 3 && UdsClient.AsText(answer.AsSpan(3)) is { } s ? $"   \"{s}\"" : string.Empty;
                    c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"← {UdsClient.Hex(answer)}{text}   ({clock.Elapsed.TotalMilliseconds:0} ms)"));
                }
                catch (UdsNegativeResponseException ex)
                {
                    c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"← 7F {request[0]:X2} {ex.Code:X2}   negative: {Uds.NegativeResponseName(ex.Code)}   ({clock.Elapsed.TotalMilliseconds:0} ms)"));
                    failed++;
                }
                catch (Exception ex) when (ex is TimeoutException or UdsTransportException)
                {
                    c.Out.WriteLine("! " + ex.Message);
                    failed++;
                    if (!connection.IsOpen) break;
                }
            }

            return failed == 0 ? Cli.Ok : Cli.Failed;
        }
    }

    public static async Task<int> GatewayAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        IPAddress address = c.Args.Get("address") is { } a ? ParseIp(a, "address") : IPAddress.Loopback;
        int port = Port(c.Args) ?? DoIp.Port;
        TimeSpan? duration = c.Args.Duration("duration");
        bool verbose = c.Args.Has("verbose");
        IReadOnlyList<string> routeTexts = c.Args.All("route");
        bool demo = !c.Args.Has("device");
        if (demo && routeTexts.Count > 0) throw new UsageException("--route is for a gateway in front of a real bus: give --device too.");
        if (!demo && routeTexts.Count == 0) throw new UsageException("Say which ECUs the gateway reaches: --route 1001=7E0:7E8 (logical address = request ID : response ID).");
        if (demo && (c.Args.Has("vin") || c.Args.Has("logical-address"))) throw new UsageException("--vin and --logical-address are for a gateway with --device; the demo has its own.");
        List<DoIpRoute> routes = [.. routeTexts.Select(ParseRoute)];

        DemoDoIpGateway? demoGateway = null;
        IBusChannel? bus = null;
        DoIpGateway gateway;
        try
        {
            if (demo)
            {
                demoGateway = DemoDoIpGateway.Start(address, port, port);
                gateway = demoGateway.Gateway;
            }
            else
            {
                bus = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
                gateway = new DoIpGateway(
                    new DoIpGatewayOptions
                    {
                        Address = address,
                        TcpPort = port,
                        UdpPort = port,
                        Vin = c.Args.Get("vin") ?? string.Empty,
                        LogicalAddress = Address(c.Args, "logical-address") ?? 0x1000,
                        Name = "CANbus Tool Box DoIP gateway",
                        Routes = routes,
                    },
                    bus);
                gateway.Start();
            }
        }
        catch (SocketException ex)
        {
            if (bus is not null) await bus.DisposeAsync();
            throw new CliException($"Cannot listen on {address}:{port}: {ex.Message} (another DoIP program?). Try --port 0 for a free port.");
        }
        catch (ArgumentException ex)
        {
            if (bus is not null) await bus.DisposeAsync();
            throw new UsageException(ex.Message);
        }

        try
        {
            if (verbose) gateway.Log += (_, text) => c.Out.WriteLine("  " + text);
            c.Out.WriteLine($"DoIP gateway {DoIp.Address(gateway.Options.LogicalAddress)} on {gateway.TcpEndPoint} (TCP) and {gateway.UdpEndPoint} (UDP), VIN {gateway.Options.Vin}.");
            foreach (DoIpRoute r in gateway.Options.Routes)
            {
                c.Out.WriteLine($"  {DoIp.Address(r.LogicalAddress)}  {r.Name}: CAN {r.IsoTp.TxId:X3} → {r.IsoTp.RxId:X3}{(r.IsoTp.Addressing == IsoTpAddressing.Normal ? string.Empty : $", {r.IsoTp.Addressing.ToString().ToLowerInvariant()} addressing")}");
            }

            c.Out.WriteLine(duration is { } d ? $"Running for {d.TotalSeconds:0.#} s; Ctrl+C stops." : "Ctrl+C stops.");
            try
            {
                await Task.Delay(duration ?? Timeout.InfiniteTimeSpan, c.Token);
            }
            catch (OperationCanceledException) when (c.Token.IsCancellationRequested)
            {
                // Ctrl+C: stop cleanly.
            }

            c.Out.WriteLine("Gateway stopped.");
            return Cli.Ok;
        }
        finally
        {
            if (demoGateway is not null) await demoGateway.DisposeAsync();
            else await gateway.DisposeAsync();
            if (bus is not null) await bus.DisposeAsync();
        }
    }

    /// <summary>"1001=7E0:7E8": a logical address and the request and response CAN IDs, normal addressing.</summary>
    internal static DoIpRoute ParseRoute(string text)
    {
        string[] parts = text.Split('=', 2);
        string[] ids = parts.Length == 2 ? parts[1].Split(':') : [];
        if (parts.Length != 2 || ids.Length != 2) throw new UsageException($"--route '{text}': write LOGICAL=REQUEST:RESPONSE in hex, such as 1001=7E0:7E8.");
        ushort logical;
        try
        {
            logical = DoIp.ParseAddress(parts[0], "logical address");
        }
        catch (FormatException ex)
        {
            throw new UsageException("--route: " + ex.Message);
        }

        uint Id(string s) => uint.TryParse(s.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id) && id <= 0x1FFFFFFF
            ? id
            : throw new UsageException($"--route '{text}': '{s}' is not a hex CAN ID.");
        uint tx = Id(ids[0]);
        uint rx = Id(ids[1]);
        return new DoIpRoute(logical, $"ECU {DoIp.Address(logical)}", new IsoTpOptions { TxId = tx, RxId = rx, Extended = tx > 0x7FF || rx > 0x7FF });
    }

    private static (string Host, int Port) ParseHost(string text)
    {
        try
        {
            return DoIp.ParseHost(text);
        }
        catch (FormatException ex)
        {
            throw new UsageException(ex.Message);
        }
    }

    private static IPAddress ParseIp(string text, string option) =>
        IPAddress.TryParse(text, out IPAddress? ip) ? ip : throw new UsageException($"--{option}: '{text}' is not an IP address.");

    private static int? Port(CliArgs args) => args.Number("port", 0, 65535) is double p ? (int)p : null;

    private static ushort? Address(CliArgs args, string option)
    {
        if (args.Get(option) is not { } text) return null;
        try
        {
            return DoIp.ParseAddress(text, option.Replace('-', ' '));
        }
        catch (FormatException ex)
        {
            throw new UsageException($"--{option}: {ex.Message}");
        }
    }

    private static byte ParseHexByte(string text, string option)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b) ? b : throw new UsageException($"--{option}: '{text}' is not a hex byte such as 00 or E0.");
    }
}
