using System.Diagnostics;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Slcan;

/// <summary>An SLCAN device has refused a command or not answered it.</summary>
public sealed class SlcanException(string message) : IOException(message);

/// <summary>
/// An open SLCAN channel. It works over any <see cref="Stream"/> (in practice a serial port's
/// base stream), so tests can drive it with a fake device.
/// </summary>
/// <remarks>
/// SLCAN reports no hardware timestamps that survive the 60-second wrap reliably and no
/// transmit-complete event, so frames get host timestamps and a sent frame is echoed as soon
/// as its line has been written to the device.
/// </remarks>
public sealed class SlcanChannel : BusChannelBase
{
    private const int PollTimeoutMs = 100;

    private readonly Stream _stream;
    private readonly Action? _releaseTransport;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SlcanReplyReader _replyReader = new();
    private readonly Queue<SlcanReply> _pending = new();
    private readonly List<SlcanReply> _replyScratch = [];
    private readonly byte[] _readBuffer = new byte[4096];
    private readonly TimeSpan _commandTimeout;
    private Thread? _readerThread;
    private volatile bool _stopping;

    private SlcanChannel(Stream stream, DeviceInfo device, BusConfig config, SlcanDialect dialect, Action? releaseTransport, TimeSpan commandTimeout)
        : base(device, config)
    {
        _stream = stream;
        Dialect = dialect;
        _releaseTransport = releaseTransport;
        _commandTimeout = commandTimeout;
    }

    /// <summary>The device's answer to <c>V</c> (hardware and firmware version), if it gave one.</summary>
    public string? FirmwareVersion { get; private set; }

    /// <summary>The firmware command set this channel talks.</summary>
    public SlcanDialect Dialect { get; }

    /// <summary>Sets up the device on <paramref name="stream"/> and starts receiving.</summary>
    /// <param name="releaseTransport">Called after the channel closes, for example to close the serial port.</param>
    /// <param name="dialect">The firmware's command set; <see cref="SlcanDialect.Lawicel"/> when null.</param>
    /// <exception cref="ArgumentException">The configuration asks for something this firmware cannot do.</exception>
    /// <exception cref="SlcanException">The device refused a set-up command or did not answer.</exception>
    public static SlcanChannel Open(Stream stream, DeviceInfo device, BusConfig config, SlcanDialect? dialect = null, Action? releaseTransport = null, TimeSpan? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(config);
        dialect ??= SlcanDialect.Lawicel;
        if (config.XlEnabled) throw new ArgumentException("SLCAN cannot carry CAN XL.", nameof(config));
        if (config.NominalSegments is not null || config.DataSegments is not null)
            throw new ArgumentException("SLCAN only takes fixed bitrates, not raw bit-timing segments.", nameof(config));

        // Check every setting before talking to the device, so a bad config never half-opens it.
        string nominal = dialect.SetNominalBitrateCommand(config.NominalBitrate);
        string? data = config.FdEnabled ? dialect.SetDataBitrateCommand(config.DataBitrate) : null;

        if (stream.CanTimeout) stream.ReadTimeout = PollTimeoutMs;

        var channel = new SlcanChannel(stream, device, config, dialect, releaseTransport, commandTimeout ?? TimeSpan.FromMilliseconds(1000));
        channel.Handshake(nominal, data);
        channel._readerThread = new Thread(channel.ReadLoop)
        {
            IsBackground = true,
            Name = $"SLCAN reader {device.DeviceId}",
            Priority = ThreadPriority.AboveNormal,
        };
        channel._readerThread.Start();
        channel.UpdateStatus(s => s with { State = BusState.ErrorActive });
        return channel;
    }

    protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        byte[] line = Encoding.ASCII.GetBytes(SlcanProtocol.EncodeFrame(frame) + SlcanProtocol.Ok);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        if (Config.ReceiveOwnMessages)
        {
            Publish(frame with { Direction = FrameDirection.TxEcho, TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
        }
    }

    protected override async ValueTask CloseCoreAsync()
    {
        try
        {
            // A send stuck on a jammed port must not hang closing: wait a bounded time, and skip the
            // close command if the port is still busy.
            if (await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            {
                try
                {
                    WriteLine("C"); // close the CAN channel on the device; best effort
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
                {
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        finally
        {
            _stopping = true;
            if (_readerThread is { } thread && thread != Thread.CurrentThread)
            {
                await Task.Run(() => thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            }

            _releaseTransport?.Invoke(); // also makes a stuck write fail

            // A send still running releases the write lock when it ends; dispose it only once none is left.
            if (SendsDrained || await WaitForSendsAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
            {
                _writeLock.Dispose();
            }
        }
    }

    private void Handshake(string nominalCommand, string? dataCommand)
    {
        // Clear anything half-typed on the device, then forget whatever it said.
        WriteRaw(new string(SlcanProtocol.Ok, 3));
        DrainFor(TimeSpan.FromMilliseconds(100));

        // Close in case the channel was left open. A Lawicel device that was already closed answers with an error; ignore it.
        WriteLine("C");
        if (Dialect.AnswersCommands) TryAwaitResult(out _);

        // V is the one command every dialect answers. For firmwares that answer nothing else,
        // this reply is the only proof that an SLCAN device is listening at all.
        WriteLine("V");
        if (TryAwaitReply(r => IsVersionReply(r) || r.Kind == SlcanReplyKind.Error, out SlcanReply version))
        {
            if (version.Kind != SlcanReplyKind.Error) FirmwareVersion = version.Text;
        }
        else if (!Dialect.AnswersCommands)
        {
            throw new SlcanException($"No answer to 'V' within {_commandTimeout.TotalMilliseconds:0} ms. Is this a {Dialect.DisplayName} device?");
        }

        Command(nominalCommand, $"The device refused nominal bitrate {Config.NominalBitrate} bit/s ({nominalCommand}).");
        if (dataCommand is not null)
        {
            Command(dataCommand, $"The device refused CAN FD data bitrate {Config.DataBitrate} bit/s ({dataCommand}). Its firmware may not support CAN FD.");
        }

        if (Dialect.ListenOnly == ListenOnlyStyle.ModeM1)
        {
            Command(Config.ListenOnly ? "M1" : "M0", "The device refused the mode command (M).");
            Command("O", "The device refused to open the channel (O).");
        }
        else
        {
            Command(Config.ListenOnly ? "L" : "O", Config.ListenOnly ? "The device refused listen-only mode (L)." : "The device refused to open the channel (O).");
        }
    }

    /// <summary>
    /// The answer to V: any line that is not a frame. CANable 2.0 answers "&lt;git version&gt; &lt;repository&gt;",
    /// which can start with a frame letter such as 'b' or 'd', so a line that does not decode as a frame counts too.
    /// </summary>
    private static bool IsVersionReply(SlcanReply reply) =>
        reply.Kind == SlcanReplyKind.Other
        || (reply.Kind == SlcanReplyKind.Frame && !SlcanProtocol.TryDecodeFrame(reply.Text, out _, out _));

    private void Command(string command, string errorMessage)
    {
        WriteLine(command);
        if (!Dialect.AnswersCommands)
        {
            return; // the firmware never answers; the settings were checked against its code tables before opening
        }

        if (!TryAwaitResult(out bool ok))
        {
            throw new SlcanException($"No answer to '{command}' within {_commandTimeout.TotalMilliseconds:0} ms. Is this an SLCAN device, and is it set to the right serial speed?");
        }

        if (!ok) throw new SlcanException(errorMessage);
    }

    /// <summary>Waits for an OK or error reply. Frames that arrive meanwhile are kept for the reader thread.</summary>
    private bool TryAwaitResult(out bool ok)
    {
        bool found = TryAwaitReply(r => r.Kind is SlcanReplyKind.Ok or SlcanReplyKind.Error, out SlcanReply reply);
        ok = found && reply.Kind == SlcanReplyKind.Ok;
        return found;
    }

    private bool TryAwaitReply(Func<SlcanReply, bool> match, out SlcanReply reply)
    {
        var deadline = Stopwatch.StartNew();
        var skipped = new List<SlcanReply>();
        try
        {
            while (true)
            {
                while (_pending.Count > 0)
                {
                    SlcanReply candidate = _pending.Dequeue();
                    if (match(candidate))
                    {
                        reply = candidate;
                        return true;
                    }

                    if (candidate.Kind == SlcanReplyKind.Frame) skipped.Add(candidate);
                }

                if (deadline.Elapsed >= _commandTimeout)
                {
                    reply = default;
                    return false;
                }

                ReadOnce();
            }
        }
        finally
        {
            // Put frames back in front of anything still pending, in their original order.
            foreach (SlcanReply rest in _pending) skipped.Add(rest);
            _pending.Clear();
            foreach (SlcanReply r in skipped) _pending.Enqueue(r);
        }
    }

    private void DrainFor(TimeSpan duration)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < duration) ReadOnce();
        _pending.Clear();
    }

    /// <summary>Reads what is available (or waits up to the poll timeout) and queues the replies.</summary>
    private void ReadOnce()
    {
        int n;
        try
        {
            n = _stream.Read(_readBuffer, 0, _readBuffer.Length);
        }
        catch (TimeoutException)
        {
            return;
        }

        if (n == 0)
        {
            throw new IOException("The device closed the connection.");
        }

        _replyScratch.Clear();
        _replyReader.Feed(_readBuffer.AsSpan(0, n), _replyScratch);
        foreach (SlcanReply r in _replyScratch) _pending.Enqueue(r);
    }

    private void ReadLoop()
    {
        try
        {
            while (!_stopping)
            {
                while (_pending.Count > 0)
                {
                    SlcanReply reply = _pending.Dequeue();
                    try
                    {
                        Handle(reply);
                    }
                    catch (Exception)
                    {
                        // One bad line (or a failing subscriber) must not end the reader, and with it the process.
                        CountAdapterError();
                    }
                }

                ReadOnce();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (!_stopping)
            {
                // Unplugged or the port failed: report it; the app decides whether to close.
                UpdateStatus(s => s with { State = BusState.Stopped, AdapterErrors = s.AdapterErrors + 1 });
            }
        }
        catch (Exception)
        {
            // Anything else from the port: stop reading, but never take the process down from this thread.
            if (!_stopping) UpdateStatus(s => s with { State = BusState.Stopped, AdapterErrors = s.AdapterErrors + 1 });
        }
    }

    private void Handle(SlcanReply reply)
    {
        switch (reply.Kind)
        {
            case SlcanReplyKind.Frame:
                if (SlcanProtocol.TryDecodeFrame(reply.Text, out CanFrame? frame, out _))
                {
                    Publish(frame! with { TimestampNs = HostClock.NowNs, Direction = FrameDirection.Rx });
                }
                else
                {
                    UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                }

                break;
            case SlcanReplyKind.Error:
                // Usually a refused transmit (buffer full, or the bus is in trouble).
                UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                break;
        }
    }

    private void WriteLine(string command) => WriteRaw(command + SlcanProtocol.Ok);

    private void WriteRaw(string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        _stream.Write(bytes, 0, bytes.Length);
        _stream.Flush();
    }
}
