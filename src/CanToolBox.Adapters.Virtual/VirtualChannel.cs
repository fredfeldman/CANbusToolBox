using CanToolBox.Core;

namespace CanToolBox.Adapters.Virtual;

/// <summary>One member of a <see cref="VirtualBus"/>.</summary>
public sealed class VirtualChannel : BusChannelBase
{
    private readonly VirtualBus _bus;
    private readonly IAsyncDisposable? _companion;

    /// <param name="companion">Something that lives as long as this channel, such as a traffic generator; disposed on close.</param>
    public VirtualChannel(VirtualBus bus, DeviceInfo device, BusConfig config, IAsyncDisposable? companion = null, int queueCapacity = DefaultQueueCapacity)
        : base(device, config, queueCapacity)
    {
        _bus = bus;
        _companion = companion;
        _bus.Join(this);
        UpdateStatus(s => s with { State = BusState.ErrorActive, TransmitErrorCounter = 0, ReceiveErrorCounter = 0 });
    }

    public VirtualBus Bus => _bus;

    /// <summary>
    /// Called by the bus. A node that has CAN FD or CAN XL switched off cannot receive those frames;
    /// a real controller would signal an error, so the frame is dropped and false is returned; the bus then
    /// calls <see cref="CountRefused"/> outside its lock. LIN frames reach LIN nodes only, and CAN frames CAN nodes only.
    /// </summary>
    internal bool Deliver(CanFrame frame)
    {
        if (IsDisposed) return true;
        bool lin = Device.Capabilities.IsLin;
        bool understood = frame.Format switch
        {
            FrameFormat.Lin => lin,
            _ when lin => false,
            FrameFormat.Fd => Config.FdEnabled,
            FrameFormat.Xl => Config.XlEnabled,
            _ => true,
        };

        if (understood) Publish(frame);
        return understood;
    }

    /// <summary>True when receiving a frame (good or bad) changes this node's receive error counter.</summary>
    internal bool CountsReceiveErrors(bool error) =>
        !IsDisposed && !Config.ListenOnly && !Device.Capabilities.IsLin && (error || Status.ReceiveErrorCounter > 0);

    /// <summary>
    /// Keeps the receive error counter as ISO 11898-1 does: +1 for an error, −1 for a good frame (back to at most
    /// 127 from error-passive); warning from 96, error-passive from 128. A listen-only node keeps its counters still.
    /// </summary>
    /// <remarks>Called by the bus outside its lock, so the status event is not raised while the lock is held.</remarks>
    internal void CountReceiveError(bool error)
    {
        if (IsDisposed || Config.ListenOnly) return;
        UpdateStatus(s =>
        {
            int rec = s.ReceiveErrorCounter ?? 0;
            int next = error ? Math.Min(rec + 1, 255) : rec > 127 ? 120 : Math.Max(rec - 1, 0);
            int worst = Math.Max(s.TransmitErrorCounter ?? 0, next);
            BusState state = worst >= 128 ? BusState.ErrorPassive : worst >= 96 ? BusState.ErrorWarning : BusState.ErrorActive;
            return s with { ReceiveErrorCounter = next, State = state };
        });
    }

    /// <summary>Counts a frame this node could not understand as an adapter error.</summary>
    internal void CountRefused()
    {
        if (!IsDisposed) CountAdapterError();
    }

    /// <summary>Puts a frame on the bus without the send checks: simulated nodes use it to report bus errors (such as a LIN slave not answering).</summary>
    internal void Inject(CanFrame frame)
    {
        if (!IsDisposed) _bus.Transmit(this, frame with { Channel = Config.Channel });
    }

    protected override ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _bus.Transmit(this, frame with { Channel = Config.Channel });
        return ValueTask.CompletedTask;
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _bus.Leave(this);
        if (_companion is not null)
        {
            await _companion.DisposeAsync().ConfigureAwait(false);
        }
    }
}
