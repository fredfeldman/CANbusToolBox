using System.Diagnostics;
using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>Sends one frame; usually <see cref="IBusChannel.SendAsync"/>.</summary>
public delegate ValueTask FrameSender(CanFrame frame, CancellationToken cancellationToken);

/// <summary>Settings of one ISO-TP connection (ISO 15765-2, normal addressing).</summary>
public sealed record IsoTpOptions
{
    /// <summary>The ID we send on, such as 0x7E0 for a tester talking to an engine ECU.</summary>
    public required uint TxId { get; init; }

    /// <summary>The ID we listen on, such as 0x7E8.</summary>
    public required uint RxId { get; init; }

    public bool Extended { get; init; }

    /// <summary>Send CAN FD frames, up to <see cref="FrameLength"/> bytes each.</summary>
    public bool Fd { get; init; }

    /// <summary>Bytes per frame (CAN_DL): 8 for Classic CAN; 8–64 for FD.</summary>
    public int FrameLength { get; init; } = 8;

    public bool BitRateSwitch { get; init; } = true;

    /// <summary>Byte to fill frames up to their full length; null sends Classic frames only as long as needed.</summary>
    public byte? Padding { get; init; } = 0xCC;

    /// <summary>Block size we ask for in our flow control: 0 lets the sender send everything at once.</summary>
    public byte BlockSize { get; init; }

    /// <summary>Separation time we ask for between consecutive frames, as the STmin byte (0–127 ms, 0xF1–0xF9 = 100–900 µs).</summary>
    public byte SeparationTime { get; init; }

    /// <summary>How long to wait for a flow control or the next consecutive frame (N_Bs, N_Cr).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Largest message we accept; longer first frames are refused with an overflow flow control.</summary>
    public int MaxLength { get; init; } = 4095;

    /// <summary>Flow controls with WAIT accepted in a row before giving up.</summary>
    public int MaxWaitFrames { get; init; } = 10;

    public int EffectiveFrameLength => Fd ? Math.Clamp(Dlc.RoundUpFdLength(FrameLength), 8, 64) : 8;
}

/// <summary>An ISO-TP transfer that did not complete.</summary>
public sealed class IsoTpException(string message) : Exception(message);

/// <summary>
/// One ISO-TP connection: splits messages up to 4 GB into frames and puts received frames back
/// together, with flow control, block size and separation time. Feed it every frame through
/// <see cref="OnFrame"/>; it reacts to frames on <see cref="IsoTpOptions.RxId"/> only.
/// </summary>
public sealed class IsoTpChannel : IFrameSink, IDisposable
{
    private const byte FlowContinue = 0;
    private const byte FlowWait = 1;
    private const byte FlowOverflow = 2;

    private readonly FrameSender _send;
    private readonly object _lock = new();
    private readonly Channel<byte[]> _received = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<(byte Status, byte BlockSize, byte SeparationTime)> _flowControls = Channel.CreateUnbounded<(byte, byte, byte)>();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Reassembly state, under _lock.
    private byte[]? _buffer;
    private int _filled;
    private int _expectedSequence;
    private int _framesInBlock;
    private double _lastFrameSeconds;

    public IsoTpChannel(IsoTpOptions options, FrameSender send)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        _send = send;
    }

    public IsoTpOptions Options { get; }

    /// <summary>Messages longer than <see cref="IsoTpOptions.MaxLength"/>, transfers that broke off, and the like.</summary>
    public event EventHandler<string>? Problem;

    /// <summary>Sends a message, waiting for flow control as needed. Only one send runs at a time.</summary>
    public async Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendCoreAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>The next complete message received, or a <see cref="TimeoutException"/>.</summary>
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
            throw new TimeoutException($"No answer on {Id(Options.RxId)} within {timeout.TotalMilliseconds:0} ms.");
        }
    }

    /// <summary>Drops messages received but not read yet, before a new request.</summary>
    public void DiscardReceived()
    {
        while (_received.Reader.TryRead(out _))
        {
        }
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Direction != FrameDirection.Rx || frame.IsError || frame.IsRemote || frame.Format == FrameFormat.Xl) return;
        if (frame.Id != Options.RxId || frame.IsExtended != Options.Extended || frame.Length == 0) return;
        ReadOnlySpan<byte> d = frame.Data.Span;
        switch (d[0] >> 4)
        {
            case 0:
                OnSingleFrame(d);
                break;
            case 1:
                OnFirstFrame(d);
                break;
            case 2:
                OnConsecutiveFrame(d);
                break;
            case 3:
                if (d.Length >= 3) _flowControls.Writer.TryWrite(((byte)(d[0] & 0x0F), d[1], d[2]));
                break;
        }
    }

    public void Dispose()
    {
        _received.Writer.TryComplete();
        _flowControls.Writer.TryComplete();
        _sendLock.Dispose();
    }

    /// <summary>The separation time an STmin byte asks for.</summary>
    public static TimeSpan SeparationTime(byte stMin) => stMin switch
    {
        <= 0x7F => TimeSpan.FromMilliseconds(stMin),
        >= 0xF1 and <= 0xF9 => TimeSpan.FromTicks((stMin - 0xF0) * 1000), // 100–900 µs
        _ => TimeSpan.FromMilliseconds(127), // reserved values: use the longest
    };

    private int FrameLength => Options.EffectiveFrameLength;

    private void OnSingleFrame(ReadOnlySpan<byte> d)
    {
        int length = d[0] & 0x0F;
        int offset = 1;
        if (length == 0 && d.Length > 8)
        {
            if (d.Length < 2) return;
            length = d[1];
            offset = 2;
        }

        if (length == 0 || offset + length > d.Length) return;
        lock (_lock) _buffer = null; // a single frame ends any transfer in progress
        _received.Writer.TryWrite(d.Slice(offset, length).ToArray());
    }

    private void OnFirstFrame(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8) return;
        long length = ((d[0] & 0x0F) << 8) | d[1];
        int offset = 2;
        if (length == 0)
        {
            length = ((long)d[2] << 24) | ((long)d[3] << 16) | ((long)d[4] << 8) | d[5];
            offset = 6;
        }

        if (length > Options.MaxLength)
        {
            Report($"A {length:N0}-byte message on {Id(Options.RxId)} is longer than the {Options.MaxLength:N0} bytes allowed; refused.");
            SendFlowControl(FlowOverflow);
            return;
        }

        lock (_lock)
        {
            _buffer = new byte[length];
            int take = (int)Math.Min(length, d.Length - offset);
            d.Slice(offset, take).CopyTo(_buffer);
            _filled = take;
            _expectedSequence = 1;
            _framesInBlock = 0;
            _lastFrameSeconds = _clock.Elapsed.TotalSeconds;
        }

        SendFlowControl(FlowContinue);
    }

    private void OnConsecutiveFrame(ReadOnlySpan<byte> d)
    {
        byte[]? complete = null;
        bool askForMore = false;
        lock (_lock)
        {
            if (_buffer is null) return;
            double now = _clock.Elapsed.TotalSeconds;
            if (now - _lastFrameSeconds > Options.Timeout.TotalSeconds)
            {
                Report($"Consecutive frame on {Id(Options.RxId)} came after the {Options.Timeout.TotalMilliseconds:0} ms timeout; the message was dropped.");
                _buffer = null;
                return;
            }

            int sequence = d[0] & 0x0F;
            if (sequence != _expectedSequence)
            {
                Report($"Consecutive frame {sequence} on {Id(Options.RxId)} where {_expectedSequence} was due; the message was dropped.");
                _buffer = null;
                return;
            }

            _lastFrameSeconds = now;
            _expectedSequence = (_expectedSequence + 1) & 0x0F;
            int take = Math.Min(_buffer.Length - _filled, d.Length - 1);
            d.Slice(1, take).CopyTo(_buffer.AsSpan(_filled));
            _filled += take;
            if (_filled >= _buffer.Length)
            {
                complete = _buffer;
                _buffer = null;
            }
            else if (Options.BlockSize > 0 && ++_framesInBlock >= Options.BlockSize)
            {
                _framesInBlock = 0;
                askForMore = true;
            }
        }

        if (complete is not null) _received.Writer.TryWrite(complete);
        if (askForMore) SendFlowControl(FlowContinue);
    }

    private void SendFlowControl(byte status)
    {
        byte[] data = [(byte)(0x30 | status), Options.BlockSize, Options.SeparationTime];
        CanFrame frame = BuildFrame(data);

        // Called from the receive path: do not wait for the adapter here.
        _ = SendFrameLoggedAsync(frame);
    }

    private async Task SendFrameLoggedAsync(CanFrame frame)
    {
        try
        {
            await _send(frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report($"Could not send flow control on {Id(Options.TxId)}: {ex.Message}");
        }
    }

    private async Task SendCoreAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        int length = message.Length;
        if (length == 0) throw new ArgumentException("An ISO-TP message needs at least one byte.", nameof(message));
        int frameLength = FrameLength;

        // Single frame: 7 bytes in Classic CAN, up to CAN_DL - 2 with the FD escape.
        if (length <= 7 || (frameLength > 8 && length <= frameLength - 2))
        {
            byte[] sf = length <= 7 ? [(byte)length, .. message.Span] : [0, (byte)length, .. message.Span];
            await _send(BuildFrame(sf), ct).ConfigureAwait(false);
            return;
        }

        while (_flowControls.Reader.TryRead(out _))
        {
        }

        byte[] ff;
        if (length <= 4095)
        {
            ff = new byte[frameLength];
            ff[0] = (byte)(0x10 | (length >> 8));
            ff[1] = (byte)length;
            message.Span[..(frameLength - 2)].CopyTo(ff.AsSpan(2));
        }
        else
        {
            ff = new byte[frameLength];
            ff[0] = 0x10;
            ff[1] = 0;
            ff[2] = (byte)(length >> 24);
            ff[3] = (byte)(length >> 16);
            ff[4] = (byte)(length >> 8);
            ff[5] = (byte)length;
            message.Span[..(frameLength - 6)].CopyTo(ff.AsSpan(6));
        }

        int sent = ff.Length - (length <= 4095 ? 2 : 6);
        await _send(BuildFrame(ff), ct).ConfigureAwait(false);

        int sequence = 1;
        while (sent < length)
        {
            (byte blockSize, TimeSpan separation) = await WaitForFlowControlAsync(ct).ConfigureAwait(false);
            var pace = Stopwatch.StartNew();
            for (int inBlock = 0; sent < length && (blockSize == 0 || inBlock < blockSize); inBlock++)
            {
                if (inBlock > 0 && separation > TimeSpan.Zero) await WaitAsync(pace, separation * inBlock, ct).ConfigureAwait(false);
                int take = Math.Min(frameLength - 1, length - sent);
                byte[] cf = new byte[take + 1];
                cf[0] = (byte)(0x20 | (sequence & 0x0F));
                message.Span.Slice(sent, take).CopyTo(cf.AsSpan(1));
                await _send(BuildFrame(cf), ct).ConfigureAwait(false);
                sent += take;
                sequence++;
            }
        }
    }

    private async Task<(byte BlockSize, TimeSpan Separation)> WaitForFlowControlAsync(CancellationToken ct)
    {
        for (int waits = 0; ; waits++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Options.Timeout);
            (byte Status, byte BlockSize, byte SeparationTime) fc;
            try
            {
                fc = await _flowControls.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IsoTpException($"No flow control on {Id(Options.RxId)} within {Options.Timeout.TotalMilliseconds:0} ms.");
            }

            switch (fc.Status)
            {
                case FlowContinue:
                    return (fc.BlockSize, SeparationTime(fc.SeparationTime));
                case FlowWait when waits < Options.MaxWaitFrames:
                    continue;
                case FlowWait:
                    throw new IsoTpException($"The receiver asked to wait more than {Options.MaxWaitFrames} times.");
                case FlowOverflow:
                    throw new IsoTpException("The receiver refused the message as too long (flow control overflow).");
                default:
                    throw new IsoTpException($"Flow control with unknown status {fc.Status}.");
            }
        }
    }

    /// <summary>Waits until <paramref name="since"/> reaches <paramref name="due"/>, more finely than Task.Delay.</summary>
    private static async Task WaitAsync(Stopwatch since, TimeSpan due, CancellationToken ct)
    {
        TimeSpan remaining = due - since.Elapsed;
        if (remaining <= TimeSpan.Zero) return;
        if (remaining > TimeSpan.FromMilliseconds(20)) await Task.Delay(remaining - TimeSpan.FromMilliseconds(16), ct).ConfigureAwait(false);
        using var never = new ManualResetEvent(false);
        TimerResolution.WaitUntil(since, due.TotalSeconds, never);
    }

    private CanFrame BuildFrame(byte[] data)
    {
        if (Options.Fd)
        {
            int target = Options.Padding is null ? Dlc.RoundUpFdLength(data.Length) : Math.Max(Dlc.RoundUpFdLength(data.Length), Math.Min(8, FrameLength));
            byte[] padded = Pad(data, target, Options.Padding ?? 0xCC);
            return CanFrame.Fd(Options.TxId, padded, Options.Extended, Options.BitRateSwitch);
        }

        return CanFrame.Classic(Options.TxId, Options.Padding is byte p ? Pad(data, 8, p) : data, Options.Extended);
    }

    private static byte[] Pad(byte[] data, int length, byte value)
    {
        if (data.Length >= length) return data;
        byte[] padded = new byte[length];
        data.CopyTo(padded, 0);
        padded.AsSpan(data.Length).Fill(value);
        return padded;
    }

    private void Report(string problem) => Problem?.Invoke(this, problem);

    private string Id(uint id) => Options.Extended ? id.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) : id.ToString("X3", System.Globalization.CultureInfo.InvariantCulture);
}
