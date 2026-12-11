using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;

namespace CanToolBox.Diagnostics;

/// <summary>How to reach a DoIP entity and present ourselves to it.</summary>
public sealed record DoIpConnectionOptions
{
    /// <summary>A host name or IP address.</summary>
    public required string Host { get; init; }

    public int Port { get; init; } = DoIp.Port;

    /// <summary>Our logical address, 0x0E00 to 0x0FFF for external test equipment.</summary>
    public ushort TesterAddress { get; init; } = DoIp.DefaultTesterAddress;

    /// <summary>0x00 default, 0x01 WWH-OBD, 0xE0 central security.</summary>
    public byte ActivationType { get; init; }

    /// <summary>Four OEM-specific bytes sent with the routing activation request, when the vehicle wants them.</summary>
    public byte[]? OemData { get; init; }

    public byte Version { get; init; } = DoIp.Version2012;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for the routing activation response (A_DoIP_Ctrl).</summary>
    public TimeSpan ControlTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait for a diagnostic message's acknowledge (A_DoIP_Diagnostic_Message).</summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest payload taken from the entity.</summary>
    public uint MaxPayload { get; init; } = 1024 * 1024;
}

/// <summary>A DoIP message that went out (<see cref="Sent"/>) or came in on a connection.</summary>
public sealed record DoIpTraffic(bool Sent, DoIpMessage Message);

/// <summary>
/// One TCP connection to a DoIP entity with its routing activated. Answers the entity's alive checks, waits for each
/// diagnostic message's acknowledge, and hands diagnostic messages to the <see cref="DoIpChannel"/> of their source.
/// </summary>
public sealed class DoIpConnection : IAsyncDisposable, IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _diagnosticLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private readonly List<DoIpChannel> _channels = [];
    private TaskCompletionSource<DoIpMessage>? _activation;
    private TaskCompletionSource<DoIpMessage>? _ack;
    private ushort _ackTarget;
    private Task _reader = Task.CompletedTask;
    private DoIpException? _closed;

    private DoIpConnection(TcpClient tcp, DoIpConnectionOptions options)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        Options = options;
        RemoteEndPoint = tcp.Client.RemoteEndPoint as IPEndPoint;
    }

    public DoIpConnectionOptions Options { get; }

    public IPEndPoint? RemoteEndPoint { get; }

    /// <summary>The routing activation response; the entity's own logical address is in it.</summary>
    public DoIpRoutingActivation Activation { get; private set; } = new(0, 0, 0);

    public bool IsOpen => Volatile.Read(ref _closed) is null;

    /// <summary>Every DoIP message sent and received, on the connection's own threads.</summary>
    public event EventHandler<DoIpTraffic>? Traffic;

    /// <summary>The connection ended; the text says why.</summary>
    public event EventHandler<string>? Closed;

    /// <summary>Connects and activates routing. Throws <see cref="DoIpException"/> when either fails.</summary>
    public static async Task<DoIpConnection> ConnectAsync(DoIpConnectionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        string where = $"{options.Host}:{options.Port}";
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            try
            {
                await tcp.ConnectAsync(options.Host, options.Port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DoIpException($"No connection to {where} within {options.ConnectTimeout.TotalSeconds:0.#} s.");
            }
            catch (SocketException ex)
            {
                throw new DoIpException($"Could not connect to {where}: {ex.Message}", ex);
            }
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        var connection = new DoIpConnection(tcp, options);
        try
        {
            await connection.ActivateAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A transport to one target (an ECU behind the entity, or the entity itself) for <see cref="UdsClient"/>.</summary>
    public DoIpChannel OpenChannel(ushort targetAddress)
    {
        var channel = new DoIpChannel(this, targetAddress);
        lock (_lock)
        {
            if (_closed is { } reason) throw reason;
            _channels.Add(channel);
        }

        return channel;
    }

    /// <summary>A UDS client for one target on this connection.</summary>
    public UdsClient OpenUds(ushort targetAddress) => new(OpenChannel(targetAddress));

    internal void Remove(DoIpChannel channel)
    {
        lock (_lock) _channels.Remove(channel);
    }

    /// <summary>Sends a diagnostic message and waits for its acknowledge; a negative one is a <see cref="DoIpException"/>.</summary>
    internal async Task SendDiagnosticAsync(ushort target, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.IsEmpty) throw new ArgumentException("A diagnostic message holds at least one byte.", nameof(data));
        await _diagnosticLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ack = new TaskCompletionSource<DoIpMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (_closed is { } reason) throw reason;
                _ack = ack;
                _ackTarget = target;
            }

            await WriteAsync(DoIpMessage.Diagnostic(Options.TesterAddress, target, data.Span, Options.Version), cancellationToken).ConfigureAwait(false);
            DoIpMessage answer;
            try
            {
                answer = await ack.Task.WaitAsync(Options.AckTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new DoIpException($"No acknowledge from {DoIp.Address(target)} within {Options.AckTimeout.TotalMilliseconds:0} ms.");
            }

            if (answer.PayloadType == DoIp.DiagnosticNack)
            {
                byte code = answer.Payload.Length >= 5 ? answer.Payload[4] : (byte)0xFF;
                throw new DoIpException($"{DoIp.Address(target)} refused the message: {DoIp.DiagnosticNackName(code)}.");
            }
        }
        finally
        {
            lock (_lock) _ack = null;
            _diagnosticLock.Release();
        }
    }

    private async Task ActivateAsync(CancellationToken cancellationToken)
    {
        _activation = new TaskCompletionSource<DoIpMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reader = Task.Run(ReadLoopAsync, CancellationToken.None);
        await WriteAsync(DoIpMessage.RoutingActivation(Options.TesterAddress, Options.ActivationType, Options.OemData, Options.Version), cancellationToken).ConfigureAwait(false);
        DoIpMessage message;
        try
        {
            message = await _activation.Task.WaitAsync(Options.ControlTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new DoIpException($"No routing activation response within {Options.ControlTimeout.TotalMilliseconds:0} ms.");
        }

        DoIpRoutingActivation activation = DoIpRoutingActivation.Parse(message) ?? throw new DoIpException("The routing activation response is too short.");
        if (!activation.IsActivated) throw new DoIpException($"Routing activation {DoIp.RoutingResponseName(activation.Code)}.");
        Activation = activation;
    }

    private async Task WriteAsync(DoIpMessage message, CancellationToken cancellationToken)
    {
        byte[] bytes = message.ToBytes();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_closed is { } reason) throw reason;
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new DoIpException("The DoIP connection broke: " + ex.Message, ex);
        }
        finally
        {
            _writeLock.Release();
        }

        Traffic?.Invoke(this, new DoIpTraffic(true, message));
    }

    private async Task ReadLoopAsync()
    {
        DoIpException reason;
        try
        {
            while (true)
            {
                DoIpMessage? message = await DoIpMessage.ReadAsync(_stream, Options.MaxPayload, _cts.Token).ConfigureAwait(false);
                if (message is null)
                {
                    reason = new DoIpException("The DoIP entity closed the connection.");
                    break;
                }

                Traffic?.Invoke(this, new DoIpTraffic(false, message));
                Handle(message);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            reason = new DoIpException("The DoIP connection is closed.");
        }
        catch (DoIpException ex)
        {
            reason = ex;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            reason = _cts.IsCancellationRequested ? new DoIpException("The DoIP connection is closed.") : new DoIpException("The DoIP connection broke: " + ex.Message, ex);
        }

        Close(reason);
    }

    private void Handle(DoIpMessage message)
    {
        switch (message.PayloadType)
        {
            case DoIp.RoutingActivationResponse:
                _activation?.TrySetResult(message);
                break;
            case DoIp.AliveCheckRequest:
                _ = AnswerAliveCheckAsync();
                break;
            case DoIp.DiagnosticMessage when message.Payload.Length > 4 && message.TargetAddress == Options.TesterAddress:
                byte[] data = message.UserData.ToArray();
                DoIpChannel[] targets;
                lock (_lock) targets = [.. _channels.Where(c => c.TargetAddress == message.SourceAddress)];
                foreach (DoIpChannel c in targets) c.Deliver(data);
                break;
            case DoIp.DiagnosticAck or DoIp.DiagnosticNack:
                lock (_lock)
                {
                    // The acknowledge comes from the target the message went to.
                    if (_ack is not null && message.SourceAddress == _ackTarget) _ack.TrySetResult(message);
                }

                break;
            case DoIp.GenericNack:
                var refused = new DoIpException($"The DoIP entity refused a message: {(message.Payload.Length > 0 ? DoIp.GenericNackName(message.Payload[0]) : "no reason given")}.");
                _activation?.TrySetException(refused);
                lock (_lock) _ack?.TrySetException(refused);
                break;
        }
    }

    private async Task AnswerAliveCheckAsync()
    {
        try
        {
            await WriteAsync(DoIpMessage.AliveCheckAnswer(Options.TesterAddress, Options.Version), _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DoIpException or OperationCanceledException)
        {
            // The connection is going away; its reader reports why.
        }
    }

    private void Close(DoIpException reason)
    {
        DoIpChannel[] channels;
        lock (_lock)
        {
            if (_closed is not null) return;
            _closed = reason;
            channels = [.. _channels];
            _ack?.TrySetException(reason);
        }

        _activation?.TrySetException(reason);
        foreach (DoIpChannel c in channels) c.Close(reason);
        _tcp.Dispose();
        Closed?.Invoke(this, reason.Message);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _tcp.Dispose();
        try
        {
            await _reader.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Close(new DoIpException("The DoIP connection is closed."));
        _cts.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>Diagnostic messages to and from one target on a <see cref="DoIpConnection"/>: UDS's transport over DoIP.</summary>
public sealed class DoIpChannel : IUdsTransport, IDisposable
{
    private readonly Channel<byte[]> _received = Channel.CreateUnbounded<byte[]>();

    internal DoIpChannel(DoIpConnection connection, ushort targetAddress)
    {
        Connection = connection;
        TargetAddress = targetAddress;
    }

    public DoIpConnection Connection { get; }

    public ushort TargetAddress { get; }

    /// <summary>Sends one request and waits for the entity to acknowledge it.</summary>
    public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
        Connection.SendDiagnosticAsync(TargetAddress, message, cancellationToken);

    /// <summary>The next message from the target. DoIP delivers whole messages, so this is <see cref="ReceiveAsync"/>.</summary>
    public Task<byte[]> ReceiveStartedWithinAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => ReceiveAsync(timeout, cancellationToken);

    public async Task<byte[]> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await _received.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No answer from {DoIp.Address(TargetAddress)} within {timeout.TotalMilliseconds:0} ms.");
        }
        catch (ChannelClosedException ex)
        {
            throw ex.InnerException as DoIpException ?? new DoIpException("The DoIP connection is closed.");
        }
    }

    public void DiscardReceived()
    {
        while (_received.Reader.TryRead(out _))
        {
        }
    }

    internal void Deliver(byte[] data) => _received.Writer.TryWrite(data);

    internal void Close(DoIpException reason) => _received.Writer.TryComplete(reason);

    public void Dispose()
    {
        Connection.Remove(this);
        _received.Writer.TryComplete();
    }
}

/// <summary>What to look for with <see cref="DoIpDiscovery.DiscoverAsync"/>.</summary>
public sealed record DoIpDiscoveryOptions
{
    /// <summary>One address to ask; null to broadcast on every IPv4 network and ask this PC too.</summary>
    public IPAddress? Address { get; init; }

    public int Port { get; init; } = DoIp.Port;

    /// <summary>How long to collect answers (A_DoIP_Ctrl is 2 s).</summary>
    public TimeSpan Listen { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Ask only for this VIN (vehicle identification request with VIN).</summary>
    public string? Vin { get; init; }

    /// <summary>Ask only for this EID (vehicle identification request with EID), 6 bytes.</summary>
    public byte[]? Eid { get; init; }
}

/// <summary>Vehicle identification, entity status and power mode over UDP.</summary>
public static class DoIpDiscovery
{
    /// <summary>Asks for vehicle identification and collects every answer for <see cref="DoIpDiscoveryOptions.Listen"/>.</summary>
    public static async Task<IReadOnlyList<DoIpEntity>> DiscoverAsync(DoIpDiscoveryOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new DoIpDiscoveryOptions();
        DoIpMessage request = options switch
        {
            { Vin: { } vin } when vin.Length == 17 => new DoIpMessage(DoIp.VehicleIdRequestByVin, System.Text.Encoding.ASCII.GetBytes(vin), DoIp.AnyVersion),
            { Vin: { } vin } => throw new ArgumentException($"A VIN has 17 characters; '{vin}' has {vin.Length}."),
            { Eid: { Length: 6 } eid } => new DoIpMessage(DoIp.VehicleIdRequestByEid, eid, DoIp.AnyVersion),
            { Eid: not null } => throw new ArgumentException("An EID has 6 bytes."),
            _ => new DoIpMessage(DoIp.VehicleIdRequest, [], DoIp.AnyVersion),
        };
        byte[] bytes = request.ToBytes();

        var sockets = new List<Socket>();
        try
        {
            foreach ((IPAddress local, IPEndPoint to) in Destinations(options))
            {
                Socket socket = UdpSocket(local);
                sockets.Add(socket);
                try
                {
                    await socket.SendToAsync(bytes, SocketFlags.None, to, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // A network without a route or that refuses broadcasts: the others may still answer.
                }
            }

            using var listen = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            listen.CancelAfter(options.Listen);
            List<DoIpEntity>[] found = await Task.WhenAll(sockets.Select(s => CollectAsync(s, listen.Token))).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return [.. found.SelectMany(f => f).DistinctBy(e => (e.EndPoint.Address, e.LogicalAddress, e.Vin)).OrderBy(e => e.EndPoint.Address.ToString()).ThenBy(e => e.LogicalAddress)];
        }
        finally
        {
            foreach (Socket s in sockets) s.Dispose();
        }
    }

    /// <summary>Entity status request (0x4001): gateway or node, connections, largest message.</summary>
    public static async Task<DoIpEntityStatus> GetEntityStatusAsync(IPEndPoint entity, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        DoIpMessage answer = await AskAsync(entity, DoIp.EntityStatusRequest, DoIp.EntityStatusResponse, timeout, cancellationToken).ConfigureAwait(false);
        return DoIpEntityStatus.Parse(answer) ?? throw new DoIpException("The entity status response is too short.");
    }

    /// <summary>Diagnostic power mode request (0x4003): 0 not ready, 1 ready, 2 not supported.</summary>
    public static async Task<byte> GetPowerModeAsync(IPEndPoint entity, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        DoIpMessage answer = await AskAsync(entity, DoIp.PowerModeRequest, DoIp.PowerModeResponse, timeout, cancellationToken).ConfigureAwait(false);
        return answer.Payload.Length >= 1 ? answer.Payload[0] : throw new DoIpException("The power mode response is empty.");
    }

    private static async Task<DoIpMessage> AskAsync(IPEndPoint entity, ushort type, ushort answerType, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);
        TimeSpan wait = timeout ?? TimeSpan.FromSeconds(2);
        using Socket socket = UdpSocket(entity.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any);
        await socket.SendToAsync(new DoIpMessage(type, []).ToBytes(), SocketFlags.None, entity, cancellationToken).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(wait);
        byte[] buffer = new byte[2048];
        try
        {
            while (true)
            {
                SocketReceiveFromResult r = await ReceiveAsync(socket, buffer, cts.Token).ConfigureAwait(false);
                DoIpMessage? m = Parse(buffer.AsSpan(0, r.ReceivedBytes));
                if (m?.PayloadType == answerType) return m;
                if (m?.PayloadType == DoIp.GenericNack) throw new DoIpException($"{entity} refused the {DoIp.PayloadTypeName(type).ToLowerInvariant()}: {(m.Payload.Length > 0 ? DoIp.GenericNackName(m.Payload[0]) : "no reason given")}.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No {DoIp.PayloadTypeName(answerType).ToLowerInvariant()} from {entity} within {wait.TotalMilliseconds:0} ms.");
        }
    }

    private static async Task<List<DoIpEntity>> CollectAsync(Socket socket, CancellationToken ct)
    {
        var found = new List<DoIpEntity>();
        byte[] buffer = new byte[2048];
        try
        {
            while (true)
            {
                SocketReceiveFromResult r = await ReceiveAsync(socket, buffer, ct).ConfigureAwait(false);
                if (Parse(buffer.AsSpan(0, r.ReceivedBytes)) is { } m && DoIpEntity.Parse((IPEndPoint)r.RemoteEndPoint, m) is { } entity) found.Add(entity);
            }
        }
        catch (OperationCanceledException)
        {
            return found;
        }
        catch (SocketException)
        {
            return found;
        }
    }

    private static async Task<SocketReceiveFromResult> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken ct)
    {
        EndPoint any = socket.AddressFamily == AddressFamily.InterNetworkV6 ? new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            try
            {
                return await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // An ICMP "port unreachable" from a host with nothing on the port; keep listening.
            }
        }
    }

    private static DoIpMessage? Parse(ReadOnlySpan<byte> datagram)
    {
        try
        {
            return DoIpMessage.FromDatagram(datagram);
        }
        catch (DoIpHeaderException)
        {
            return null;
        }
    }

    /// <summary>A UDP socket bound to <paramref name="local"/>, with broadcasts on and ICMP resets off (Windows).</summary>
    internal static Socket UdpSocket(IPAddress local, int port = 0)
    {
        var socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (local.AddressFamily == AddressFamily.InterNetwork) socket.EnableBroadcast = true;
            if (OperatingSystem.IsWindows())
            {
                const int SioUdpConnReset = -1744830452;
                socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            }

            socket.Bind(new IPEndPoint(local, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Where to send the request: the one address asked for, or each network's broadcast address and this PC.</summary>
    private static List<(IPAddress Local, IPEndPoint To)> Destinations(DoIpDiscoveryOptions options)
    {
        if (options.Address is { } address)
        {
            IPAddress local = address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
            return [(local, new IPEndPoint(address, options.Port))];
        }

        var list = new List<(IPAddress, IPEndPoint)> { (IPAddress.Loopback, new IPEndPoint(IPAddress.Loopback, options.Port)) };
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || !nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
            foreach (UnicastIPAddressInformation u in nic.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask is null) continue;
                byte[] ip = u.Address.GetAddressBytes();
                byte[] mask = u.IPv4Mask.GetAddressBytes();
                byte[] broadcast = [.. ip.Select((b, i) => (byte)(b | ~mask[i]))];
                list.Add((u.Address, new IPEndPoint(new IPAddress(broadcast), options.Port)));
            }
        }

        return list;
    }
}
