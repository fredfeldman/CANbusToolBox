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
    /// a real controller would signal an error, so the frame is dropped and counted as an adapter error.
    /// </summary>
    internal void Deliver(CanFrame frame)
    {
        if (IsDisposed) return;
        bool understood = frame.Format switch
        {
            FrameFormat.Fd => Config.FdEnabled,
            FrameFormat.Xl => Config.XlEnabled,
            _ => true,
        };

        if (understood)
        {
            Publish(frame);
        }
        else
        {
            UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
        }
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
