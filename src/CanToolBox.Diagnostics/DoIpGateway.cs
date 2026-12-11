using System.Net;
using System.Net.Sockets;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>An ECU behind a <see cref="DoIpGateway"/>: its logical address and how to reach it on CAN.</summary>
public sealed record DoIpRoute(ushort LogicalAddress, string Name, IsoTpOptions IsoTp);

/// <summary>How a <see cref="DoIpGateway"/> presents itself and what it routes.</summary>
public sealed record DoIpGatewayOptions
{
    /// <summary>The local address to listen on; loopback keeps the gateway on this PC.</summary>
    public IPAddress Address { get; init; } = IPAddress.Loopback;

    /// <summary>TCP_DATA; 0 picks a free port.</summary>
    public int TcpPort { get; init; } = DoIp.Port;

    /// <summary>UDP_DISCOVERY; 0 picks a free port, null answers no discovery.</summary>
    public int? UdpPort { get; init; } = DoIp.Port;

    public string Vin { get; init; } = string.Empty;

    /// <summary>The gateway's own logical address.</summary>
    public ushort LogicalAddress { get; init; } = 0x1000;

    /// <summary>The entity identification, usually a MAC address; 6 bytes.</summary>
    public byte[] Eid { get; init; } = [0x02, 0x00, 0x00, 0x00, 0x13, 0x40];

    /// <summary>The group identification; the EID when null.</summary>
    public byte[]? Gid { get; init; }

    public string Name { get; init; } = "DoIP gateway";

    public byte Version { get; init; } = DoIp.Version2012;

    /// <summary>Connections with routing activated at once.</summary>
    public int MaxConnections { get; init; } = 4;

    /// <summary>How long a new connection may wait before activating routing (T_TCP_Initial_Inactivity).</summary>
    public TimeSpan InitialInactivity { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long an active connection may stay silent (T_TCP_General_Inactivity).</summary>
    public TimeSpan GeneralInactivity { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a tester has to answer an alive check.</summary>
    public TimeSpan AliveCheckTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest UDS message passed on; a classic ISO-TP message holds 4095 bytes.</summary>
    public int MaxDiagnosticData { get; init; } = 4095;

    public IReadOnlyList<DoIpRoute> Routes { get; init; } = [];
}

/// <summary>
/// A DoIP entity (ISO 13400-2) in front of a CAN bus: answers vehicle identification, entity status and power mode
/// over UDP, activates routing for testers over TCP (one connection per tester address, alive checks when full),
/// acknowledges diagnostic messages and passes them over ISO-TP to the ECU of their target address, and the ECU's
/// answers back. Its own logical address answers TesterPresent, DiagnosticSessionControl and a few DIDs.
/// </summary>
public sealed class DoIpGateway : IAsyncDisposable
{
    private readonly IBusChannel? _bus;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private readonly List<Session> _sessions = [];
    private readonly Dictionary<ushort, RouteState> _routes = [];
    private readonly List<Task> _loops = [];
    private readonly SemaphoreSlim _activationLock = new(1, 1);
    private TcpListener? _listener;
    private Socket? _udp;
    private byte _ownSession = 1;
    private int _disposed;

    public DoIpGateway(DoIpGatewayOptions options, IBusChannel? bus)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Eid.Length != 6 || options.Gid is { Length: not 6 }) throw new ArgumentException("EID and GID are 6 bytes each.", nameof(options));
        if (options.Routes.Count > 0 && bus is null) throw new ArgumentException("Routes need a CAN channel to reach their ECUs.", nameof(bus));
        Options = options;
        _bus = bus;
        foreach (DoIpRoute route in options.Routes)
        {
            if (route.LogicalAddress == options.LogicalAddress || DoIp.IsTesterAddress(route.LogicalAddress) || _routes.ContainsKey(route.LogicalAddress))
            {
                throw new ArgumentException($"Route address {DoIp.Address(route.LogicalAddress)} is taken or is a tester address.", nameof(options));
            }

            _routes[route.LogicalAddress] = new RouteState(route, new IsoTpChannel(route.IsoTp, (f, ct) => bus!.SendAsync(f, ct)));
        }
    }

    public DoIpGatewayOptions Options { get; }

    public IPEndPoint TcpEndPoint => (IPEndPoint)(_listener ?? throw new InvalidOperationException("Start the gateway first.")).LocalEndpoint;

    public IPEndPoint? UdpEndPoint => _udp?.LocalEndPoint as IPEndPoint;

    /// <summary>Connections with routing activated.</summary>
    public int ActiveConnections
    {
        get
        {
            lock (_lock) return _sessions.Count(s => s.Tester is not null);
        }
    }

    /// <summary>What happens: connections, refusals, messages without a receiver. On the gateway's threads.</summary>
    public event EventHandler<string>? Log;

    /// <summary>Opens the ports; a <see cref="SocketException"/> when one is taken.</summary>
    public void Start()
    {
        if (_listener is not null) throw new InvalidOperationException("The gateway runs already.");
        var listener = new TcpListener(Options.Address, Options.TcpPort);
        listener.Start();
        try
        {
            if (Options.UdpPort is { } udpPort) _udp = DoIpDiscovery.UdpSocket(Options.Address, udpPort);
        }
        catch
        {
            listener.Stop();
            throw;
        }

        _listener = listener;
        CancellationToken ct = _cts.Token;
        _loops.Add(Task.Run(() => AcceptLoopAsync(ct), CancellationToken.None));
        if (_udp is not null) _loops.Add(Task.Run(() => UdpLoopAsync(ct), CancellationToken.None));
        if (_bus is not null && _routes.Count > 0)
        {
            _loops.Add(Task.Run(() => BusLoopAsync(ct), CancellationToken.None));
            foreach (RouteState r in _routes.Values) _loops.Add(Task.Run(() => RouteLoopAsync(r, ct), CancellationToken.None));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        _udp?.Dispose();
        Session[] sessions;
        lock (_lock) sessions = [.. _sessions];
        foreach (Session s in sessions) s.Dispose();
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
        }

        foreach (RouteState r in _routes.Values) r.IsoTp.Dispose();
        _cts.Dispose();
    }

    private void Say(string text) => Log?.Invoke(this, text);

    // ---- TCP ---------------------------------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            client.NoDelay = true;
            var session = new Session(client, CancellationTokenSource.CreateLinkedTokenSource(ct));
            lock (_lock)
            {
                // Room for every active tester and one newcomer, which an alive check may make room for.
                if (_sessions.Count > Options.MaxConnections)
                {
                    session.Dispose();
                    continue;
                }

                _sessions.Add(session);
            }

            session.Loop = Task.Run(() => ServeAsync(session), CancellationToken.None);
        }
    }

    private async Task ServeAsync(Session s)
    {
        uint maxPayload = (uint)(4 + Options.MaxDiagnosticData);
        try
        {
            while (!s.Cancel.IsCancellationRequested)
            {
                TimeSpan idle = s.Tester is null ? Options.InitialInactivity : Options.GeneralInactivity;
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(s.Cancel.Token);
                timer.CancelAfter(idle);
                DoIpMessage? message;
                try
                {
                    message = await DoIpMessage.ReadAsync(s.Stream, maxPayload, timer.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!s.Cancel.IsCancellationRequested)
                {
                    Say($"{s.Remote}: closed after {idle.TotalSeconds:0.#} s without {(s.Tester is null ? "a routing activation" : "a message")}.");
                    break;
                }
                catch (DoIpHeaderException ex)
                {
                    await s.SendAsync(DoIpMessage.Nack(ex.NackCode, Options.Version)).ConfigureAwait(false);
                    Say($"{s.Remote}: {ex.Message}");
                    if (ex.MustClose) break;
                    continue;
                }

                if (message is null || !await HandleAsync(s, message).ConfigureAwait(false)) break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or DoIpException)
        {
        }
        finally
        {
            lock (_lock) _sessions.Remove(s);
            s.Dispose();
            if (s.Tester is { } t) Say($"Tester {DoIp.Address(t)} disconnected.");
        }
    }

    /// <summary>Answers one message; false closes the connection.</summary>
    private async Task<bool> HandleAsync(Session s, DoIpMessage m)
    {
        if (m.Version is not (DoIp.Version2012 or DoIp.Version2019))
        {
            await s.SendAsync(DoIpMessage.Nack(DoIp.NackIncorrectPattern, Options.Version)).ConfigureAwait(false);
            return false;
        }

        byte[] p = m.Payload;
        switch (m.PayloadType)
        {
            case DoIp.RoutingActivationRequest:
                if (p.Length is not (7 or 11)) return await RefuseLengthAsync(s).ConfigureAwait(false);
                ushort tester = m.SourceAddress;
                byte code = await ActivateAsync(s, tester, p[2]).ConfigureAwait(false);
                await s.SendAsync(new DoIpRoutingActivation(tester, Options.LogicalAddress, code).ToMessage(Options.Version)).ConfigureAwait(false);
                Say($"{s.Remote}: routing for tester {DoIp.Address(tester)} {DoIp.RoutingResponseName(code)}.");
                return code == DoIp.RoutingActivated;

            case DoIp.AliveCheckResponse:
                if (p.Length != 2) return await RefuseLengthAsync(s).ConfigureAwait(false);
                s.Alive?.TrySetResult();
                return true;

            case DoIp.DiagnosticMessage:
                if (p.Length < 5) return await RefuseLengthAsync(s).ConfigureAwait(false);
                return await DiagnosticAsync(s, m.SourceAddress, m.TargetAddress, p[4..]).ConfigureAwait(false);

            default:
                await s.SendAsync(DoIpMessage.Nack(DoIp.NackUnknownPayloadType, Options.Version)).ConfigureAwait(false);
                return true;
        }
    }

    private async Task<bool> RefuseLengthAsync(Session s)
    {
        await s.SendAsync(DoIpMessage.Nack(DoIp.NackInvalidPayloadLength, Options.Version)).ConfigureAwait(false);
        return false;
    }

    private async Task<byte> ActivateAsync(Session s, ushort tester, byte type)
    {
        if (!DoIp.IsTesterAddress(tester)) return DoIp.RoutingUnknownSource;
        if (type is not (0x00 or 0x01)) return DoIp.RoutingUnsupportedType;
        if (s.Tester is { } active) return active == tester ? DoIp.RoutingActivated : DoIp.RoutingSourceDiffers;

        await _activationLock.WaitAsync(s.Cancel.Token).ConfigureAwait(false);
        try
        {
            Session? same;
            Session[] others;
            lock (_lock)
            {
                same = _sessions.FirstOrDefault(o => o != s && o.Tester == tester);
                others = [.. _sessions.Where(o => o != s && o.Tester is not null)];
            }

            // The same tester on another connection: keep it if it still answers.
            if (same is not null)
            {
                if (await IsAliveAsync(same).ConfigureAwait(false)) return DoIp.RoutingSourceOnOtherSocket;
                same.Dispose();
                others = [.. others.Where(o => o != same)];
            }

            if (others.Length >= Options.MaxConnections)
            {
                bool[] alive = await Task.WhenAll(others.Select(IsAliveAsync)).ConfigureAwait(false);
                int still = 0;
                for (int i = 0; i < others.Length; i++)
                {
                    if (alive[i]) still++;
                    else others[i].Dispose();
                }

                if (still >= Options.MaxConnections) return DoIp.RoutingNoFreeSocket;
            }

            s.Tester = tester;
            return DoIp.RoutingActivated;
        }
        finally
        {
            _activationLock.Release();
        }
    }

    private async Task<bool> IsAliveAsync(Session s)
    {
        var alive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Alive = alive;
        try
        {
            await s.SendAsync(new DoIpMessage(DoIp.AliveCheckRequest, [], Options.Version)).ConfigureAwait(false);
            await alive.Task.WaitAsync(Options.AliveCheckTimeout).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or SocketException or ObjectDisposedException)
        {
            Say($"{s.Remote}: no answer to the alive check; closing it.");
            return false;
        }
    }

    private async Task<bool> DiagnosticAsync(Session s, ushort source, ushort target, byte[] data)
    {
        if (s.Tester != source)
        {
            await s.SendAsync(DoIpMessage.DiagnosticAcknowledge(target, source, DoIp.DiagInvalidSource, Options.Version)).ConfigureAwait(false);
            return false;
        }

        RouteState? route = null;
        if (target != Options.LogicalAddress && !_routes.TryGetValue(target, out route))
        {
            await s.SendAsync(DoIpMessage.DiagnosticAcknowledge(target, source, DoIp.DiagUnknownTarget, Options.Version)).ConfigureAwait(false);
            return true;
        }

        await s.SendAsync(DoIpMessage.DiagnosticAcknowledge(target, source, null, Options.Version)).ConfigureAwait(false);
        if (route is null)
        {
            if (AnswerOwn(data) is { } answer) await s.SendAsync(DoIpMessage.Diagnostic(Options.LogicalAddress, source, answer, Options.Version)).ConfigureAwait(false);
            return true;
        }

        route.ReplyTo = (s, source);
        await route.SendLock.WaitAsync(s.Cancel.Token).ConfigureAwait(false);
        try
        {
            await route.IsoTp.SendAsync(data, s.Cancel.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UdsTransportException or TimeoutException or InvalidOperationException)
        {
            Say($"{route.Route.Name}: the request did not get through on CAN: {ex.Message}");
        }
        finally
        {
            route.SendLock.Release();
        }

        return true;
    }

    /// <summary>The gateway's own few services.</summary>
    private byte[]? AnswerOwn(byte[] r)
    {
        byte sid = r[0];
        bool suppress = r.Length >= 2 && (r[1] & 0x80) != 0;
        byte sub = r.Length >= 2 ? (byte)(r[1] & 0x7F) : (byte)0;
        byte[] Negative(byte code) => [Uds.NegativeResponse, sid, code];
        switch (sid)
        {
            case 0x3E when r.Length == 2:
                return sub != 0 ? Negative(0x12) : suppress ? null : [0x7E, 0x00];
            case 0x10 when r.Length == 2:
                if (sub is not (1 or 3)) return Negative(0x12);
                _ownSession = sub;
                return suppress ? null : [0x50, sub, 0x00, 0x32, 0x01, 0xF4];
            case 0x22 when r.Length == 3:
                ushort did = (ushort)((r[1] << 8) | r[2]);
                byte[]? value = did switch
                {
                    0xF186 => [_ownSession],
                    0xF190 => Encoding.ASCII.GetBytes(Options.Vin),
                    0xF197 => Encoding.ASCII.GetBytes(Options.Name),
                    _ => null,
                };
                return value is null ? Negative(0x31) : [0x62, r[1], r[2], .. value];
            case 0x3E or 0x10 or 0x22:
                return Negative(0x13);
            default:
                return Negative(0x11);
        }
    }

    // ---- CAN side ----------------------------------------------------------------------------

    private async Task BusLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (CanFrame frame in _bus!.Received.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (frame.Direction != FrameDirection.Rx || frame.IsError) continue;
                foreach (RouteState r in _routes.Values) r.IsoTp.OnFrame(frame);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RouteLoopAsync(RouteState route, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] answer;
            try
            {
                answer = await route.IsoTp.ReceiveAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                continue;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (route.ReplyTo is not { } to || to.Session.Cancel.IsCancellationRequested)
            {
                Say($"{route.Route.Name}: an answer with no tester to take it ({Short(answer)}).");
                continue;
            }

            try
            {
                await to.Session.SendAsync(DoIpMessage.Diagnostic(route.Route.LogicalAddress, to.Tester, answer, Options.Version)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The tester went away; its connection's loop cleans up.
            }
        }
    }

    private static string Short(byte[] bytes) => bytes.Length <= 16 ? UdsClient.Hex(bytes) : UdsClient.Hex(bytes.AsSpan(0, 16)) + " …";

    // ---- UDP ---------------------------------------------------------------------------------

    private async Task UdpLoopAsync(CancellationToken ct)
    {
        byte[] buffer = new byte[2048];
        EndPoint any = new IPEndPoint(Options.Address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await _udp!.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            DoIpMessage? answer;
            try
            {
                answer = DoIpMessage.FromDatagram(buffer.AsSpan(0, r.ReceivedBytes)) is { } request ? AnswerUdp(request) : null;
            }
            catch (DoIpHeaderException ex)
            {
                answer = DoIpMessage.Nack(ex.NackCode, Options.Version);
            }

            if (answer is null) continue;
            try
            {
                await _udp!.SendToAsync(answer.ToBytes(), SocketFlags.None, r.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private DoIpMessage? AnswerUdp(DoIpMessage m)
    {
        if (m.Version is not (DoIp.Version2012 or DoIp.Version2019 or DoIp.AnyVersion)) return DoIpMessage.Nack(DoIp.NackIncorrectPattern, Options.Version);
        byte[] p = m.Payload;
        DoIpMessage Announcement() => new(DoIp.VehicleAnnouncement, DoIpEntity.Payload(Options.Vin, Options.LogicalAddress, Options.Eid, Options.Gid ?? Options.Eid), Options.Version);
        DoIpMessage BadLength() => DoIpMessage.Nack(DoIp.NackInvalidPayloadLength, Options.Version);
        return m.PayloadType switch
        {
            DoIp.VehicleIdRequest => p.Length == 0 ? Announcement() : BadLength(),
            DoIp.VehicleIdRequestByEid when p.Length != 6 => BadLength(),
            DoIp.VehicleIdRequestByEid => p.AsSpan().SequenceEqual(Options.Eid) ? Announcement() : null,
            DoIp.VehicleIdRequestByVin when p.Length != 17 => BadLength(),
            DoIp.VehicleIdRequestByVin => Encoding.ASCII.GetString(p) == Options.Vin.PadRight(17, '\0')[..17] ? Announcement() : null,
            DoIp.EntityStatusRequest => p.Length == 0 ? new DoIpEntityStatus(_routes.Count > 0, Options.MaxConnections, ActiveConnections, (uint)(4 + Options.MaxDiagnosticData)).ToMessage(Options.Version) : BadLength(),
            DoIp.PowerModeRequest => p.Length == 0 ? new DoIpMessage(DoIp.PowerModeResponse, [0x01], Options.Version) : BadLength(),
            _ => DoIpMessage.Nack(DoIp.NackUnknownPayloadType, Options.Version),
        };
    }

    // ---- state -------------------------------------------------------------------------------

    private sealed class RouteState(DoIpRoute route, IsoTpChannel isoTp)
    {
        public DoIpRoute Route { get; } = route;

        public IsoTpChannel IsoTp { get; } = isoTp;

        public SemaphoreSlim SendLock { get; } = new(1, 1);

        /// <summary>Who gets the ECU's answers: the connection and tester that last sent to it.</summary>
        public (Session Session, ushort Tester)? ReplyTo { get; set; }
    }

    private sealed class Session(TcpClient client, CancellationTokenSource cancel) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public NetworkStream Stream { get; } = client.GetStream();

        public CancellationTokenSource Cancel { get; } = cancel;

        public string Remote { get; } = client.Client.RemoteEndPoint?.ToString() ?? "?";

        public ushort? Tester { get; set; }

        public TaskCompletionSource? Alive { get; set; }

        public Task Loop { get; set; } = Task.CompletedTask;

        public async Task SendAsync(DoIpMessage message)
        {
            byte[] bytes = message.ToBytes();
            await _writeLock.WaitAsync(Cancel.Token).ConfigureAwait(false);
            try
            {
                await Stream.WriteAsync(bytes, Cancel.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try
            {
                Cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            client.Dispose();
        }
    }
}
