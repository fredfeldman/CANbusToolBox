using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CanToolBox.Integration.Server;

/// <summary>
/// The open channels as socketcand buses, so python-can (<c>interface="socketcand"</c>), SavvyCAN and Kayak can use
/// any adapter the tool box can. Bus <c>can0</c> is channel 1, <c>can1</c> channel 2 and so on (<c>ch2</c> or <c>2</c>
/// work too). Raw mode only: <c>&lt; open can0 &gt;</c>, <c>&lt; rawmode &gt;</c>, then frames both ways. Classic CAN.
/// Listens on 127.0.0.1 only; sending needs the Transmit permission.
/// </summary>
public sealed class SocketcandServer : IAsyncDisposable
{
    public const int DefaultPort = 29536;

    private readonly IToolBoxHost _host;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private readonly List<Task> _sessions = [];
    private int _clients;

    private SocketcandServer(IToolBoxHost host, TcpListener listener)
    {
        _host = host;
        _listener = listener;
        _accept = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Clients => Volatile.Read(ref _clients);

    /// <param name="port">0 picks a free one.</param>
    public static SocketcandServer Start(IToolBoxHost host, int port = DefaultPort)
    {
        ArgumentNullException.ThrowIfNull(host);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return new SocketcandServer(host, listener);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _accept.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopping the listener ends the loop this way.
        }

        Task[] sessions;
        lock (_sessions) sessions = [.. _sessions];
        await Task.WhenAll(sessions).ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <summary>The channel a bus name means: can0 → 1, ch2 → 2, 3 → 3; null when it is no bus name.</summary>
    public static int? ChannelOf(string bus)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (bus.StartsWith("can", StringComparison.OrdinalIgnoreCase) && int.TryParse(bus.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int can)) return can + 1;
        if (bus.StartsWith("ch", StringComparison.OrdinalIgnoreCase) && int.TryParse(bus.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out int ch) && ch > 0) return ch;
        return int.TryParse(bus, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : null;
    }

    /// <summary>A frame as socketcand writes it: <c>&lt; frame 123 12.345678 1122 &gt;</c>.</summary>
    public static string FormatFrame(FrameDto frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return string.Create(CultureInfo.InvariantCulture, $"< frame {frame.Id} {frame.TNs / 1_000_000_000}.{frame.TNs / 1000 % 1_000_000:000000} {frame.Data} >");
    }

    /// <summary>
    /// A <c>send</c> element (<c>send 123 2 11 22</c>) as send box text (<c>123#1122</c>); IDs written with more than 3
    /// digits are 29-bit. Null when it is malformed.
    /// </summary>
    public static string? SendText(string[] t)
    {
        ArgumentNullException.ThrowIfNull(t);
        if (t.Length < 3 || !uint.TryParse(t[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id)) return null;
        if (!int.TryParse(t[2], NumberStyles.None, CultureInfo.InvariantCulture, out int dlc) || dlc > 8 || t.Length - 3 != dlc) return null;
        bool extended = t[1].Length > 3 || id > 0x7FF;
        var sb = new StringBuilder(extended ? (id & 0x1FFF_FFFF).ToString("X8", CultureInfo.InvariantCulture) : id.ToString("X3", CultureInfo.InvariantCulture)).Append('#');
        foreach (string b in t.Skip(3))
        {
            if (!byte.TryParse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte v)) return null;
            sb.Append(v.ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            Task session = Task.Run(() => ServeAsync(client));
            lock (_sessions)
            {
                _sessions.RemoveAll(s => s.IsCompleted);
                _sessions.Add(session);
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Interlocked.Increment(ref _clients);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        CancellationToken ct = cts.Token;
        IToolBoxSubscription<FrameDto>? frames = null;
        Task? forward = null;
        var writeLock = new SemaphoreSlim(1, 1);
        var sentByMe = new Queue<string>();
        try
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();

            async Task Write(string text)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(text);
                await writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                }
                finally
                {
                    writeLock.Release();
                }
            }

            await Write("< hi >").ConfigureAwait(false);
            int? channel = null;
            bool raw = false;
            var reader = new ElementReader(stream);
            while (!ct.IsCancellationRequested)
            {
                string? element = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (element is null) break;
                string[] t = element.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (t.Length == 0) continue;
                switch (t[0])
                {
                    case "echo":
                        await Write("< echo >").ConfigureAwait(false);
                        break;

                    case "open" when channel is null && t.Length == 2:
                        int? n = ChannelOf(t[1]);
                        IReadOnlyList<ChannelDto> open = await _host.ListChannelsAsync(ct).ConfigureAwait(false);
                        if (n is null || open.All(c => c.Channel != n))
                        {
                            await Write($"< error could not open bus {t[1]}: open channels are {string.Join(", ", open.Select(c => $"can{c.Channel - 1}"))} >").ConfigureAwait(false);
                            break;
                        }

                        channel = n;
                        await Write("< ok >").ConfigureAwait(false);
                        break;

                    case "rawmode" when channel is { } ch && !raw:
                        raw = true;
                        frames = await _host.SubscribeFramesAsync($"ch{ch}", cancellationToken: ct).ConfigureAwait(false);
                        await Write("< ok >").ConfigureAwait(false);
                        forward = ForwardAsync(frames, Write, sentByMe, ct);
                        break;

                    case "send" when raw && channel is { } ch:
                        string? text = SendText(t);
                        if (text is null)
                        {
                            await Write("< error malformed send >").ConfigureAwait(false);
                            break;
                        }

                        try
                        {
                            lock (sentByMe)
                            {
                                sentByMe.Enqueue(text);
                                while (sentByMe.Count > 64) sentByMe.Dequeue();
                            }

                            await _host.SendFramesAsync(ch, [text], ct).ConfigureAwait(false);
                        }
                        catch (ToolBoxException ex)
                        {
                            await Write($"< error {ex.Message.Replace('<', '(').Replace('>', ')')} >").ConfigureAwait(false);
                        }

                        break;

                    case "bcmmode" or "controlmode" or "isotpmode" or "add" or "update" or "delete" or "filter" or "subscribe" or "unsubscribe":
                        await Write("< error only rawmode is supported >").ConfigureAwait(false);
                        break;

                    default:
                        await Write($"< error unknown command {t[0]} >").ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away, or the server is stopping.
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (frames is not null) await frames.DisposeAsync().ConfigureAwait(false);
            if (forward is not null)
            {
                try
                {
                    await forward.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // Ended with the connection.
                }
            }

            client.Dispose();
            writeLock.Dispose();
            Interlocked.Decrement(ref _clients);
        }
    }

    /// <summary>Received frames and other senders' frames to the client; its own sends are not echoed back.</summary>
    private static async Task ForwardAsync(IToolBoxSubscription<FrameDto> frames, Func<string, Task> write, Queue<string> sentByMe, CancellationToken ct)
    {
        await foreach (FrameDto f in frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (f.Err || f.Fmt != "classic" || f.Rtr) continue;
            if (f.Dir != "rx")
            {
                lock (sentByMe)
                {
                    if (sentByMe.Count > 0 && sentByMe.Peek() == f.Text)
                    {
                        sentByMe.Dequeue();
                        continue;
                    }
                }
            }

            await write(FormatFrame(f)).ConfigureAwait(false);
        }
    }

    /// <summary>Reads <c>&lt; … &gt;</c> elements and returns what is between the brackets, trimmed.</summary>
    private sealed class ElementReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private readonly StringBuilder _element = new();
        private int _count;
        private int _pos;
        private bool _inside;

        public async Task<string?> ReadAsync(CancellationToken ct)
        {
            while (true)
            {
                if (_pos == _count)
                {
                    _count = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    _pos = 0;
                    if (_count == 0) return null;
                }

                char c = (char)_buffer[_pos++];
                if (c == '<')
                {
                    _inside = true;
                    _element.Clear();
                }
                else if (c == '>' && _inside)
                {
                    _inside = false;
                    return _element.ToString().Trim();
                }
                else if (_inside)
                {
                    if (_element.Length > 1024) throw new IOException("An element is too long.");
                    _element.Append(c);
                }
            }
        }
    }
}
