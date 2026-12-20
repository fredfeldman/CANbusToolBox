using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;

namespace CanToolBox.Integration;

/// <summary>An open channel as the integration API sees it.</summary>
/// <param name="Spec">The device text that opened it (<c>adapter:id</c>).</param>
public sealed record BackendChannel(int Number, string Spec, IBusChannel Bus);

/// <summary>
/// What a <see cref="HeadlessHost"/> works on: the adapters, the open channels, the dispatcher, the trace and the
/// databases. Without a window the host has its own (<see cref="HeadlessBackend"/>); in the app they are the app's,
/// so the API and the window show the same channels, frames and signals.
/// </summary>
public abstract class ToolBoxBackend : IAsyncDisposable
{
    public abstract IReadOnlyList<IBusAdapter> Adapters { get; }

    public abstract FrameDispatcher Dispatcher { get; }

    public abstract TraceBuffer Trace { get; }

    public abstract MessageStatistics Statistics { get; }

    public abstract BusHealthMonitor Health { get; }

    public abstract DbcSet Databases { get; }

    /// <summary>Names for data identifiers, trouble codes and routines; null to use the host's own.</summary>
    public virtual DiagnosticDatabase? DiagnosticNames => null;

    /// <summary>
    /// True when the host must feed <see cref="Trace"/>, <see cref="Statistics"/> and <see cref="Health"/> itself;
    /// false when the backend's own sinks already do (the app). Live frames then carry no trace sequence number.
    /// </summary>
    public abstract bool HostFeedsTrace { get; }

    /// <summary>Bus load over the last whole second by channel, 0–1.</summary>
    public abstract IReadOnlyDictionary<int, double> Load { get; }

    public abstract IReadOnlyList<BackendChannel> Channels { get; }

    /// <summary>Opens <paramref name="found"/> as a new channel; the backend picks its number and sets <see cref="BusConfig.Channel"/>.</summary>
    public abstract Task<BackendChannel> OpenAsync(FoundDevice found, BusConfig config, CancellationToken cancellationToken);

    public abstract Task CloseAsync(BackendChannel channel);

    /// <summary>Loads a database file (or <c>j1939</c>) and adds it to <see cref="Databases"/>. Throws what the readers throw for a bad file.</summary>
    public virtual async Task<DbcDatabase> LoadDatabaseAsync(string path, CancellationToken cancellationToken)
    {
        DbcDatabase db = await Task.Run(() => DatabaseFile.Load(path), cancellationToken).ConfigureAwait(false);
        Databases.Add(db);
        return db;
    }

    /// <summary>Unloads every database.</summary>
    public virtual Task ClearDatabasesAsync()
    {
        Databases.Clear();
        return Task.CompletedTask;
    }

    /// <summary>True when a client may open the device <paramref name="spec"/> beyond the host's allow list (the app: a device the user opened).</summary>
    public virtual bool AllowsDevice(string spec) => false;

    public abstract ValueTask DisposeAsync();
}

/// <summary>The host's own adapters, channels, dispatcher, trace and databases, for <c>cantoolbox serve</c> and tests.</summary>
public sealed class HeadlessBackend : ToolBoxBackend
{
    private readonly bool _ownsAdapters;
    private readonly object _lock = new();
    private readonly SortedDictionary<int, (BackendChannel Channel, EventHandler<BusStatus> OnStatus)> _channels = [];
    private readonly BusLoadMeter _load = new();
    private readonly Timer _tick;
    private IReadOnlyDictionary<int, double> _lastLoad = new Dictionary<int, double>();
    private volatile bool _disposed;

    /// <param name="adapters">The adapters to use; all of them when null, and then the backend disposes them.</param>
    public HeadlessBackend(IReadOnlyList<IBusAdapter>? adapters = null, int traceCapacity = 1_000_000)
    {
        _ownsAdapters = adapters is null;
        Adapters = adapters ?? DeviceCatalog.CreateAll();
        Trace = new TraceBuffer(Math.Max(1000, traceCapacity));
        Dispatcher.AddSink(_load);
        _tick = new Timer(_ => Tick(), null, 1000, 1000);
    }

    public override IReadOnlyList<IBusAdapter> Adapters { get; }

    public override FrameDispatcher Dispatcher { get; } = new();

    public override TraceBuffer Trace { get; }

    public override MessageStatistics Statistics { get; } = new();

    public override BusHealthMonitor Health { get; } = new();

    public override DbcSet Databases { get; } = new();

    public override bool HostFeedsTrace => true;

    public override IReadOnlyDictionary<int, double> Load => _lastLoad;

    public override IReadOnlyList<BackendChannel> Channels
    {
        get
        {
            lock (_lock) return _channels.Values.Select(c => c.Channel).ToList();
        }
    }

    public override async Task<BackendChannel> OpenAsync(FoundDevice found, BusConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(config);
        int number = 1;
        lock (_lock)
        {
            while (_channels.ContainsKey(number)) number++;
        }

        config = config with { Channel = number };
        IBusChannel bus = await found.Adapter.OpenAsync(found.Device, config, cancellationToken).ConfigureAwait(false);
        var channel = new BackendChannel(number, DeviceCatalog.Spec(found.Device), bus);
        int data = config.FdEnabled ? config.DataBitrate : config.NominalBitrate;
        Health.SetBitrates(number, config.NominalBitrate, data);
        _load.SetBitrates(number, config.NominalBitrate, data);
        Health.UpdateStatus(number, bus.Status);
        EventHandler<BusStatus> onStatus = (_, status) => Health.UpdateStatus(number, status);
        bus.StatusChanged += onStatus;
        lock (_lock) _channels.Add(number, (channel, onStatus));
        Dispatcher.Attach(bus);
        return channel;
    }

    public override async Task CloseAsync(BackendChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        EventHandler<BusStatus>? onStatus;
        lock (_lock)
        {
            if (!_channels.Remove(channel.Number, out var entry)) return;
            onStatus = entry.OnStatus;
        }

        channel.Bus.StatusChanged -= onStatus;
        await Dispatcher.DetachAsync(channel.Bus).ConfigureAwait(false);
        try
        {
            await channel.Bus.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Closing a device that went away.
        }

        Health.EndChannel(channel.Number);
        _load.RemoveChannel(channel.Number);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _tick.DisposeAsync().ConfigureAwait(false);
        foreach (BackendChannel c in Channels) await CloseAsync(c).ConfigureAwait(false);
        await Dispatcher.DisposeAsync().ConfigureAwait(false);
        if (_ownsAdapters) await DeviceCatalog.DisposeAllAsync(Adapters).ConfigureAwait(false);
    }

    private void Tick()
    {
        if (_disposed) return;
        long now = HostClock.NowNs;
        _lastLoad = _load.TakeLoad(now);
        Health.Tick(now);
    }
}
