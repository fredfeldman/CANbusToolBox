using System.Threading.Channels;

namespace CanToolBox.Core;

/// <summary>
/// Shared plumbing for adapters: the receive queue, overrun counting, status changes,
/// and checking a frame against the channel's configuration before it is sent.
/// </summary>
/// <remarks>
/// Dropped frames are counted without a lock and reported through <see cref="StatusChanged"/> at most
/// once every <see cref="DropReportInterval"/>, from a timer thread, so an overloaded producer never
/// raises events for them itself. <see cref="Status"/> always shows the current count. A subscriber that
/// throws does not reach the thread that changed the status: the exception goes to <see cref="StatusHandlerFailed"/>.
/// </remarks>
public abstract class BusChannelBase : IBusChannel
{
    /// <summary>How many frames may wait for the app before new ones are dropped and counted.</summary>
    public const int DefaultQueueCapacity = 200_000;

    /// <summary>The shortest time between two status changes raised for dropped frames alone.</summary>
    public static readonly TimeSpan DropReportInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How long closing waits for sends that already started before the hardware is released.</summary>
    protected static readonly TimeSpan SendDrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Channel<CanFrame> _received;
    private readonly object _statusLock = new();
    private readonly Timer _dropTimer;
    private BusStatus _status = new(BusState.Unknown, null, null, 0, 0);
    private long _dropped;
    private long _lastDropReportMs = long.MinValue / 2;
    private long _lastReportedDrops;
    private int _dropReportPending;
    private int _sendsInFlight;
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
        _dropTimer = new Timer(static state => ((BusChannelBase)state!).ReportDrops(), this, Timeout.Infinite, Timeout.Infinite);
    }

    public DeviceInfo Device { get; }

    public BusConfig Config { get; }

    public ChannelReader<CanFrame> Received => _received.Reader;

    public BusStatus Status
    {
        get
        {
            lock (_statusLock) return _status with { DroppedFrames = Interlocked.Read(ref _dropped) };
        }
    }

    public event EventHandler<BusStatus>? StatusChanged;

    /// <summary>Raised when a <see cref="StatusChanged"/> subscriber throws. The channel keeps running.</summary>
    public event EventHandler<Exception>? StatusHandlerFailed;

    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// False when closing gave up waiting for a send that had already started. <see cref="CloseCoreAsync"/>
    /// must then not free anything that send may still be using.
    /// </summary>
    protected bool SendsDrained { get; private set; } = true;

    /// <summary>
    /// When true (the default), <see cref="Publish"/> stamps frames with <see cref="BusConfig.Channel"/>.
    /// Sources that carry several channels, such as a log playback, keep their own numbers.
    /// </summary>
    protected virtual bool StampChannel => true;

    /// <summary>True when every frame this channel publishes carries <see cref="BusConfig.Channel"/>.</summary>
    public bool CarriesOneChannel => StampChannel;

    public async ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);

        // Counted before the disposed check: closing sets the flag first and then waits for the count to
        // reach zero, so a send either sees the flag and fails, or is waited for.
        Interlocked.Increment(ref _sendsInFlight);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            CheckCanSend(frame);
            await SendCoreAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _sendsInFlight);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            SendsDrained = await WaitForSendsAsync(SendDrainTimeout).ConfigureAwait(false);
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _received.Writer.TryComplete();
            await _dropTimer.DisposeAsync().ConfigureAwait(false);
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
            CountDroppedFrames();
        }
    }

    /// <summary>
    /// Counts frames lost before they reached the tool (queue full, or an overrun the device reported).
    /// Lock-free and safe from any thread; the status change is raised later, from a timer thread.
    /// </summary>
    protected void CountDroppedFrames(long count = 1)
    {
        Interlocked.Add(ref _dropped, count);
        if (Interlocked.CompareExchange(ref _dropReportPending, 1, 0) != 0) return; // a report is already due

        long since = Environment.TickCount64 - Interlocked.Read(ref _lastDropReportMs);
        long due = Math.Max(0, (long)DropReportInterval.TotalMilliseconds - since);
        try
        {
            _dropTimer.Change(due, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Closing: the final status carries the count.
        }
    }

    /// <summary>Counts one error the adapter reported that is not a bus error, such as a refused command or a failed read.</summary>
    protected void CountAdapterError() => UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });

    protected void UpdateStatus(Func<BusStatus, BusStatus> change)
    {
        BusStatus before, after;
        lock (_statusLock)
        {
            before = _status with { DroppedFrames = Interlocked.Read(ref _dropped) };
            after = change(before);
            if (after.DroppedFrames != before.DroppedFrames)
            {
                // The change set the count itself; keep the lock-free counter in step.
                Interlocked.Add(ref _dropped, after.DroppedFrames - before.DroppedFrames);
            }

            _status = after;
        }

        if (after != before)
        {
            RaiseStatusChanged(after);
        }
    }

    /// <summary>Waits until no send is running, or until <paramref name="timeout"/>.</summary>
    /// <returns>False when a send was still running at the timeout.</returns>
    protected async Task<bool> WaitForSendsAsync(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Volatile.Read(ref _sendsInFlight) > 0)
        {
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(5).ConfigureAwait(false);
        }

        return true;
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

    /// <summary>
    /// Stops the hardware and releases it. Called once, after new sends are refused and the ones already
    /// running have finished or the wait for them timed out (see <see cref="SendsDrained"/>).
    /// </summary>
    protected abstract ValueTask CloseCoreAsync();

    private void ReportDrops()
    {
        Interlocked.Exchange(ref _lastDropReportMs, Environment.TickCount64);
        Volatile.Write(ref _dropReportPending, 0);
        BusStatus now = Status;
        if (Interlocked.Exchange(ref _lastReportedDrops, now.DroppedFrames) != now.DroppedFrames)
        {
            RaiseStatusChanged(now);
        }
    }

    /// <summary>Calls each subscriber on its own, so one that throws neither stops the others nor reaches the caller.</summary>
    private void RaiseStatusChanged(BusStatus status)
    {
        EventHandler<BusStatus>? handlers = StatusChanged;
        if (handlers is null) return;
        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<BusStatus>)d)(this, status);
            }
            catch (Exception ex)
            {
                try
                {
                    StatusHandlerFailed?.Invoke(this, ex);
                }
                catch (Exception)
                {
                    // A failing failure handler: nothing more can be done here.
                }
            }
        }
    }
}

/// <summary>Helpers for any <see cref="IBusChannel"/>.</summary>
public static class BusChannelExtensions
{
    /// <summary>
    /// The channel number this channel's frames carry, for <see cref="FrameDispatcher.AddSink(IFrameSink, int?)"/>;
    /// null when it passes on several (a log playback keeps the numbers recorded in the file).
    /// </summary>
    public static int? FrameChannel(this IBusChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel is BusChannelBase { CarriesOneChannel: false } ? null : channel.Config.Channel;
    }
}
