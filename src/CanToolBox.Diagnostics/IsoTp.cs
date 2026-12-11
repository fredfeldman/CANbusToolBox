using System.Diagnostics;
using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>Sends one frame; usually <see cref="IBusChannel.SendAsync"/>.</summary>
public delegate ValueTask FrameSender(CanFrame frame, CancellationToken cancellationToken);

/// <summary>How an ISO-TP frame says who it is for (ISO 15765-2 clause 10.3).</summary>
public enum IsoTpAddressing
{
    /// <summary>The CAN ID alone; every data byte is ISO-TP.</summary>
    Normal,

    /// <summary>The first data byte is the target address (N_TA): ours going out, the receiver's own coming in.</summary>
    Extended,

    /// <summary>The first data byte is the address extension (N_AE), the same both ways.</summary>
    Mixed,
}

/// <summary>Settings of one ISO-TP connection (ISO 15765-2: normal, extended or mixed addressing).</summary>
public sealed record IsoTpOptions
{
    /// <summary>The ID we send on, such as 0x7E0 for a tester talking to an engine ECU.</summary>
    public required uint TxId { get; init; }

    /// <summary>The ID we listen on, such as 0x7E8.</summary>
    public required uint RxId { get; init; }

    public bool Extended { get; init; }

    public IsoTpAddressing Addressing { get; init; }

    /// <summary>
    /// Extended addressing: the address we write first in every frame we send (the receiver's N_TA).
    /// Mixed addressing: the address extension (N_AE), written in frames we send and expected in frames we get.
    /// </summary>
    public byte TargetAddress { get; init; }

    /// <summary>Extended addressing: our own address, which frames for us carry first (their N_TA).</summary>
    public byte SourceAddress { get; init; }

    /// <summary>Bytes the addressing takes from each frame: 1 for extended and mixed.</summary>
    public int AddressBytes => Addressing == IsoTpAddressing.Normal ? 0 : 1;

    /// <summary>The first byte we send, or null in normal addressing.</summary>
    public byte? TxAddressByte => Addressing == IsoTpAddressing.Normal ? null : TargetAddress;

    /// <summary>The first byte frames for us must carry, or null in normal addressing.</summary>
    public byte? RxAddressByte => Addressing switch
    {
        IsoTpAddressing.Extended => SourceAddress,
        IsoTpAddressing.Mixed => TargetAddress,
        _ => null,
    };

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
public sealed class IsoTpException(string message) : UdsTransportException(message);

/// <summary>
/// One ISO-TP connection: splits messages up to 4 GB into frames and puts received frames back
/// together, with flow control, block size and separation time. Feed it every frame through
/// <see cref="OnFrame"/>; it reacts to frames on <see cref="IsoTpOptions.RxId"/> only.
/// </summary>
public sealed class IsoTpChannel : IFrameSink, IUdsTransport, IDisposable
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

    // Completed and replaced whenever a frame starts, continues or completes a reception.
    private TaskCompletionSource _activity = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    /// <summary>
    /// The next complete message, where <paramref name="timeout"/> covers only the wait for it to start (its
    /// single frame or first frame), as UDS P2 does. Once a first frame has come, the transfer may take as long
    /// as its consecutive frames keep coming within <see cref="IsoTpOptions.Timeout"/> (N_Cr) of each other;
    /// a transfer that stops is an <see cref="IsoTpException"/>.
    /// </summary>
    public async Task<byte[]> ReceiveStartedWithinAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            // Take the signal before looking, so a frame that comes in between still wakes us.
            Task activity = Volatile.Read(ref _activity).Task;
            if (_received.Reader.TryRead(out byte[]? message)) return message;

            TimeSpan wait;
            lock (_lock)
            {
                if (_buffer is not null)
                {
                    wait = Options.Timeout - TimeSpan.FromSeconds(_clock.Elapsed.TotalSeconds - _lastFrameSeconds);
                    if (wait <= TimeSpan.Zero)
                    {
                        _buffer = null;
                        throw new IsoTpException($"The message on {Id(Options.RxId)} broke off: no consecutive frame within {Options.Timeout.TotalMilliseconds:0} ms.");
                    }
                }
                else
                {
                    wait = timeout - clock.Elapsed;
                    if (wait <= TimeSpan.Zero) throw new TimeoutException($"No answer on {Id(Options.RxId)} within {timeout.TotalMilliseconds:0} ms.");
                }
            }

            try
            {
                await activity.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Look again: the loop decides which timeout ran out.
            }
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
        if (frame.Direction != FrameDirection.Rx || !frame.IsCanData) return;
        if (frame.Id != Options.RxId || frame.IsExtended != Options.Extended || frame.Length <= Options.AddressBytes) return;
        ReadOnlySpan<byte> d = frame.Data.Span;
        if (Options.RxAddressByte is byte address)
        {
            if (d[0] != address) return; // for another node on the same ID
            d = d[1..];
        }

        switch (d[0] >> 4)
        {
            case 0:
                OnSingleFrame(d, frame.Length > 8);
                break;
            case 1:
                if (frame.Length < 8) return; // a first frame fills its CAN frame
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

    /// <param name="d">The frame's data after any address byte.</param>
    /// <param name="large">The CAN frame is longer than 8 bytes, so the length may be in the escape form.</param>
    private void OnSingleFrame(ReadOnlySpan<byte> d, bool large)
    {
        int length = d[0] & 0x0F;
        int offset = 1;
        if (length == 0 && large)
        {
            if (d.Length < 2) return;
            length = d[1];
            offset = 2;
        }

        if (length == 0 || offset + length > d.Length) return;
        lock (_lock) _buffer = null; // a single frame ends any transfer in progress
        _received.Writer.TryWrite(d.Slice(offset, length).ToArray());
        SignalActivity();
    }

    private void OnFirstFrame(ReadOnlySpan<byte> d)
    {
        if (d.Length < 6) return;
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

        SignalActivity();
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
        SignalActivity();
        if (askForMore) SendFlowControl(FlowContinue);
    }

    private void SignalActivity() =>
        Interlocked.Exchange(ref _activity, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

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

        // The PCI and data go after the address byte, so every frame holds one byte less with it.
        int frameLength = FrameLength - Options.AddressBytes;

        if (TrySingleFrame(message.Span, out byte[]? sf))
        {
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

            // Task.Delay wakes on the system timer, 15.6 ms by default: ask for 1 ms while pacing a block.
            using TimerResolution? resolution = separation >= PreciseWaitLimit ? TimerResolution.Raise() : null;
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

    /// <summary>Separations shorter than this are waited for precisely on the thread; longer ones with Task.Delay.</summary>
    private static readonly TimeSpan PreciseWaitLimit = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// Waits until <paramref name="since"/> reaches <paramref name="due"/>. Waits of 2 ms and more use Task.Delay,
    /// which holds no thread; shorter ones (such as the 100–900 µs STmin values) are timed precisely on this
    /// thread, briefly. Both end at once on cancellation.
    /// </summary>
    private static async Task WaitAsync(Stopwatch since, TimeSpan due, CancellationToken ct)
    {
        TimeSpan remaining = due - since.Elapsed;
        if (remaining <= TimeSpan.Zero) return;
        if (remaining >= PreciseWaitLimit)
        {
            await Task.Delay(remaining, ct).ConfigureAwait(false);
            return;
        }

        if (!TimerResolution.WaitUntil(since, due.TotalSeconds, ct.WaitHandle)) ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The CAN frame of a single-frame message, with the address byte and padding the options ask for;
    /// for messages sent without waiting for an answer, such as a functional TesterPresent.
    /// </summary>
    public CanFrame SingleFrame(ReadOnlySpan<byte> message)
    {
        if (message.IsEmpty) throw new ArgumentException("An ISO-TP message needs at least one byte.", nameof(message));
        if (!TrySingleFrame(message, out byte[]? sf)) throw new ArgumentException($"{message.Length} bytes do not fit in a single frame.", nameof(message));
        return BuildFrame(sf);
    }

    /// <summary>The PCI and data of a single frame (without the address byte), or false when the message needs more frames.</summary>
    private bool TrySingleFrame(ReadOnlySpan<byte> message, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? sf)
    {
        int room = FrameLength - Options.AddressBytes;
        int length = message.Length;

        // 7 bytes (6 with an address byte) in the classic form; with CAN FD, up to the frame less the escape's 2 bytes.
        if (length <= 7 - Options.AddressBytes)
        {
            sf = [(byte)length, .. message];
            return true;
        }

        if (FrameLength > 8 && length <= room - 2)
        {
            sf = [0, (byte)length, .. message];
            return true;
        }

        sf = null;
        return false;
    }

    /// <summary>A CAN frame of PCI and data, with the address byte in front when the addressing has one.</summary>
    private CanFrame BuildFrame(byte[] data)
    {
        if (Options.TxAddressByte is byte address) data = [address, .. data];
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
