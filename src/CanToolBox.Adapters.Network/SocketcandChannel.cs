using System.Globalization;
using System.Net.Sockets;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Network;

/// <summary>
/// One SocketCAN interface through a socketcand server, in raw mode. The protocol is ASCII elements in
/// angle brackets: the server greets with <c>&lt; hi &gt;</c>, the client opens the bus with
/// <c>&lt; open can0 &gt;</c> and switches to <c>&lt; rawmode &gt;</c>; frames then arrive as
/// <c>&lt; frame 123 1712345678.123456 11223344 &gt;</c> and go out as <c>&lt; send 123 4 11 22 33 44 &gt;</c>.
/// Classic CAN only; socketcand cannot send remote frames.
/// </summary>
public sealed class SocketcandChannel : BusChannelBase
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly ElementReader _reader;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _receiveLoop;

    private SocketcandChannel(DeviceInfo device, BusConfig config, TcpClient tcp)
        : base(device, config)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = new ElementReader(_stream);
    }

    public NetworkEndpoint Endpoint { get; private init; } = null!;

    internal static async Task<SocketcandChannel> OpenAsync(DeviceInfo device, BusConfig config, NetworkEndpoint endpoint, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        SocketcandChannel? channel = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);
            try
            {
                await tcp.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
                EnableKeepAlive(tcp.Client);
                channel = new SocketcandChannel(device, config, tcp) { Endpoint = endpoint };
                await channel.HandshakeAsync(endpoint.Bus, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"socketcand at {endpoint.Host}:{endpoint.Port} did not answer within {HandshakeTimeout.TotalSeconds:0} s.");
            }

            channel.UpdateStatus(s => s with { State = BusState.ErrorActive });
            channel._receiveLoop = Task.Run(channel.ReceiveLoopAsync);
            return channel;
        }
        catch
        {
            if (channel is not null) await channel.DisposeAsync().ConfigureAwait(false);
            else tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A quiet bus sends nothing, so a pulled cable or a crashed server would go unnoticed for hours. TCP
    /// keepalive probes after 5 s of silence, every second, and gives up after 3 misses; the read then fails
    /// and the channel shows as stopped. Each option is best effort, as not every platform has all of them.
    /// </summary>
    internal static void EnableKeepAlive(Socket socket)
    {
        TrySet(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, 1);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);

        void TrySet(SocketOptionLevel level, SocketOptionName name, int value)
        {
            try
            {
                socket.SetSocketOption(level, name, value);
            }
            catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
            {
            }
        }
    }

    private async Task HandshakeAsync(string bus, CancellationToken ct)
    {
        await ExpectAsync("hi", "greeting", ct).ConfigureAwait(false);
        await WriteAsync($"< open {bus} >", ct).ConfigureAwait(false);
        await ExpectAsync("ok", $"open {bus}", ct).ConfigureAwait(false);
        await WriteAsync("< rawmode >", ct).ConfigureAwait(false);
        await ExpectAsync("ok", "rawmode", ct).ConfigureAwait(false);
    }

    private async Task ExpectAsync(string word, string step, CancellationToken ct)
    {
        string? element = await _reader.ReadAsync(ct).ConfigureAwait(false)
            ?? throw new IOException($"socketcand closed the connection during {step}.");
        string[] t = Tokens(element);
        if (t.Length > 0 && t[0] == word) return;
        if (t.Length > 0 && t[0] == "error") throw new IOException($"socketcand refused {step}: {string.Join(' ', t.Skip(1))}");
        throw new IOException($"socketcand answered '< {element} >' to {step}.");
    }

    protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Format != FrameFormat.Classic) throw new NotSupportedException("socketcand carries Classic CAN frames only.");
        if (frame.IsRemote) throw new NotSupportedException("socketcand cannot send remote frames.");
        await WriteAsync(FormatSend(frame), cancellationToken).ConfigureAwait(false);
        if (Config.ReceiveOwnMessages)
        {
            Publish(frame with { Direction = FrameDirection.TxEcho, TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
        }
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop.Cancel();
        _tcp.Dispose(); // ends the read in the receive loop
        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
            {
                // Closing the socket ends the loop this way.
            }
        }

        _stop.Dispose();

        // A send still running releases the lock when its write fails on the closed socket; dispose it only after that.
        if (SendsDrained || await WaitForSendsAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
        {
            _sendLock.Dispose();
        }
    }

    internal static string FormatSend(CanFrame frame)
    {
        var sb = new StringBuilder("< send ");
        sb.Append(frame.IdText).Append(' ').Append(frame.Length.ToString(CultureInfo.InvariantCulture));
        foreach (byte b in frame.Data.Span) sb.Append(' ').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return sb.Append(" >").ToString();
    }

    /// <summary>Reads a <c>frame</c> element; the ID is extended when written with more than 3 digits. Data may be split by spaces or not.</summary>
    internal static CanFrame? ParseFrame(string element)
    {
        string[] t = Tokens(element);
        if (t.Length < 3 || t[0] != "frame") return null;
        if (!uint.TryParse(t[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id)) return null;
        bool extended = t[1].Length > 3 || id > CanFrame.MaxStandardId;
        try
        {
            byte[] data = Convert.FromHexString(string.Concat(t.Skip(3)));
            if (data.Length > CanFrame.MaxClassicLength) return null;
            return CanFrame.Classic(id & (extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId), data, extended);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string[] Tokens(string element) => element.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private async Task WriteAsync(string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        CancellationToken ct = _stop.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? element = await _reader.ReadAsync(ct).ConfigureAwait(false);
                if (element is null) break;
                try
                {
                    Handle(element);
                }
                catch (Exception)
                {
                    // A failing status subscriber must not end the receive loop.
                    CountAdapterError();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            // Connection closed, or lost (keepalive gave up).
        }

        // The link is gone: show it, so the user does not wait for frames that cannot come.
        if (!IsDisposed) UpdateStatus(s => s with { State = BusState.Stopped });
    }

    private void Handle(string element)
    {
        if (ParseFrame(element) is CanFrame frame)
        {
            Publish(frame with { TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
        }
        else if (element.StartsWith("error", StringComparison.Ordinal))
        {
            CountAdapterError();
        }
    }

    /// <summary>Splits the byte stream into the text between <c>&lt;</c> and <c>&gt;</c>.</summary>
    internal sealed class ElementReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private readonly StringBuilder _current = new();
        private int _count;
        private int _pos;
        private bool _inside;

        public async Task<string?> ReadAsync(CancellationToken ct)
        {
            while (true)
            {
                while (_pos < _count)
                {
                    char c = (char)_buffer[_pos++];
                    if (!_inside)
                    {
                        if (c == '<')
                        {
                            _inside = true;
                            _current.Clear();
                        }
                    }
                    else if (c == '>')
                    {
                        _inside = false;
                        return _current.ToString().Trim();
                    }
                    else if (_current.Length < 4096)
                    {
                        _current.Append(c);
                    }
                }

                _count = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                _pos = 0;
                if (_count == 0) return null;
            }
        }
    }
}
