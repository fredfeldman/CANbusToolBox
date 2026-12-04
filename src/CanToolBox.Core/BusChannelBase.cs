using System.Threading.Channels;

namespace CanToolBox.Core;

/// <summary>
/// Shared plumbing for adapters: the receive queue, overrun counting, status changes,
/// and checking a frame against the channel's configuration before it is sent.
/// </summary>
public abstract class BusChannelBase : IBusChannel
{
    /// <summary>How many frames may wait for the app before new ones are dropped and counted.</summary>
    public const int DefaultQueueCapacity = 200_000;

    private readonly Channel<CanFrame> _received;
    private readonly object _statusLock = new();
    private BusStatus _status = new(BusState.Unknown, null, null, 0, 0);
    private int _disposed;

    protected BusChannelBase(DeviceInfo device, BusConfig config, int queueCapacity = DefaultQueueCapacity)
    {
        Device = device;
        Config = config;
        _received = Channel.CreateBounded<CanFrame>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite then fails instead of blocking, and we count the drop
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public DeviceInfo Device { get; }

    public BusConfig Config { get; }

    public ChannelReader<CanFrame> Received => _received.Reader;

    public BusStatus Status
    {
        get
        {
            lock (_statusLock) return _status;
        }
    }

    public event EventHandler<BusStatus>? StatusChanged;

    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// When true (the default), <see cref="Publish"/> stamps frames with <see cref="BusConfig.Channel"/>.
    /// Sources that carry several channels, such as a log playback, keep their own numbers.
    /// </summary>
    protected virtual bool StampChannel => true;

    public async ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        CheckCanSend(frame);
        await SendCoreAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _received.Writer.TryComplete();
            UpdateStatus(s => s with { State = BusState.Stopped });
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Puts a received frame in the queue, stamping the logical channel. Safe from any thread.</summary>
    protected void Publish(CanFrame frame)
    {
        if (StampChannel && frame.Channel != Config.Channel)
        {
            frame = frame with { Channel = Config.Channel };
        }

        if (!_received.Writer.TryWrite(frame) && !IsDisposed)
        {
            UpdateStatus(s => s with { DroppedFrames = s.DroppedFrames + 1 });
        }
    }

    protected void UpdateStatus(Func<BusStatus, BusStatus> change)
    {
        BusStatus before, after;
        lock (_statusLock)
        {
            before = _status;
            after = change(before);
            _status = after;
        }

        if (after != before)
        {
            StatusChanged?.Invoke(this, after);
        }
    }

    /// <summary>Throws when this channel's configuration does not allow sending <paramref name="frame"/>.</summary>
    protected virtual void CheckCanSend(CanFrame frame)
    {
        if (Config.ListenOnly)
            throw new InvalidOperationException("The channel is listen-only.");
        if (frame.IsError)
            throw new InvalidOperationException("Error frames cannot be sent.");
        if (frame.IsLin != Device.Capabilities.IsLin)
            throw new InvalidOperationException(frame.IsLin ? "LIN frames need a LIN channel." : "A LIN channel carries LIN frames only.");
        if (frame.Format == FrameFormat.Fd && !Config.FdEnabled)
            throw new InvalidOperationException("CAN FD is not enabled on this channel.");
        if (frame.Format == FrameFormat.Xl && !Config.XlEnabled)
            throw new InvalidOperationException("CAN XL is not enabled on this channel.");
    }

    protected abstract ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken);

    /// <summary>Stops the hardware and releases it. Called once.</summary>
    protected abstract ValueTask CloseCoreAsync();
}
