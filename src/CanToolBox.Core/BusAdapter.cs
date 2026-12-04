using System.Threading.Channels;

namespace CanToolBox.Core;

/// <summary>What a device can do, so the UI can hide options it does not support.</summary>
public sealed record AdapterCapabilities
{
    public bool SupportsFd { get; init; }
    public bool SupportsXl { get; init; }

    /// <summary>The channel is a LIN bus: it carries <see cref="FrameFormat.Lin"/> frames only, and the nominal bitrate is the LIN baud rate.</summary>
    public bool IsLin { get; init; }
    public bool HardwareTimestamps { get; init; }
    public bool ListenOnly { get; init; }
    public bool SwitchableTermination { get; init; }

    /// <summary>The only nominal bitrates the device accepts; null means any bitrate it can time.</summary>
    public IReadOnlyList<int>? FixedNominalBitrates { get; init; }

    /// <summary>The only data-phase bitrates the device accepts; null means any bitrate it can time.</summary>
    public IReadOnlyList<int>? FixedDataBitrates { get; init; }
}

/// <summary>One channel that an adapter found and can open.</summary>
/// <param name="AdapterId">The <see cref="IBusAdapter.Id"/> of the adapter that found it.</param>
/// <param name="DeviceId">Adapter-specific address, such as a COM port or a hardware handle.</param>
/// <param name="DisplayName">Name to show in the UI.</param>
public sealed record DeviceInfo(string AdapterId, string DeviceId, string DisplayName, AdapterCapabilities Capabilities)
{
    /// <summary>Adapter-specific facts found while enumerating (USB IDs, firmware dialect, serial number…).</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    public override string ToString() => DisplayName;
}

/// <summary>
/// One family of CAN interfaces (SLCAN, PCAN, Kvaser, …). The app talks to hardware only through this.
/// </summary>
public interface IBusAdapter
{
    /// <summary>Short stable ID, such as "slcan" or "pcan".</summary>
    string Id { get; }

    string DisplayName { get; }

    /// <summary>False when the vendor driver or library is missing; the adapter is then hidden or greyed out.</summary>
    bool IsAvailable { get; }

    /// <summary>Why <see cref="IsAvailable"/> is false, to show the user.</summary>
    string? UnavailableReason { get; }

    ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default);

    ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default);
}

public enum BusState
{
    Unknown,
    ErrorActive,
    ErrorWarning,
    ErrorPassive,
    BusOff,
    Stopped,
}

/// <param name="TransmitErrorCounter">The controller's TEC, when the adapter reports it.</param>
/// <param name="ReceiveErrorCounter">The controller's REC, when the adapter reports it.</param>
/// <param name="DroppedFrames">Frames lost because the tool could not keep up.</param>
/// <param name="AdapterErrors">Errors the adapter reported that are not bus errors, such as refused commands.</param>
public readonly record struct BusStatus(
    BusState State,
    int? TransmitErrorCounter,
    int? ReceiveErrorCounter,
    long DroppedFrames,
    long AdapterErrors);

/// <summary>An open channel on one bus.</summary>
public interface IBusChannel : IAsyncDisposable
{
    DeviceInfo Device { get; }

    BusConfig Config { get; }

    /// <summary>Every frame the channel sees, including <see cref="FrameDirection.TxEcho"/> when echo is on. Read it from one place only.</summary>
    ChannelReader<CanFrame> Received { get; }

    BusStatus Status { get; }

    event EventHandler<BusStatus>? StatusChanged;

    /// <summary>Queues a frame for transmission. Throws when the channel cannot send it (listen-only, wrong format, closed).</summary>
    ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default);
}
