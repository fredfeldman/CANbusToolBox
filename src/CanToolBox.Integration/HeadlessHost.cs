using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;
using CanToolBox.Logging;
using CanToolBox.Scripting;

namespace CanToolBox.Integration;

/// <summary>How a <see cref="HeadlessHost"/> behaves.</summary>
public sealed record HeadlessHostOptions
{
    public ToolBoxPermission Permission { get; init; } = ToolBoxPermission.Observe;

    /// <summary>
    /// The devices a client may open: <c>adapter:id</c>, a URL or a log file exactly, or a prefix ending in <c>*</c>
    /// (<c>virtual:*</c>, <c>pcan:*</c>, <c>*</c> for any). Only virtual devices by default, so a client never probes a
    /// serial port that is not a CAN adapter.
    /// </summary>
    public IReadOnlyList<string> AllowedDevices { get; init; } = ["virtual:*"];

    /// <summary>Frames the trace keeps.</summary>
    public int TraceCapacity { get; init; } = 1_000_000;

    /// <summary>Frames clients may send a second, all channels together; 0 for no limit.</summary>
    public int MaxFramesPerSecond { get; init; } = 1000;

    /// <summary>Diagnostic and calibration requests a second; 0 for no limit.</summary>
    public int MaxRequestsPerSecond { get; init; } = 50;

    /// <summary>Names for data identifiers, trouble codes and routines, when the backend has none of its own.</summary>
    public DiagnosticDatabase DiagnosticNames { get; init; } = DiagnosticDatabase.Empty;

    /// <summary>Who the activity log names.</summary>
    public string ClientName { get; init; } = "client";
}

/// <summary>
/// The tool box without a window: adapters, channels, a dispatcher, the trace, the per-ID view, signal values, bus
/// health, a recorder, scripts, diagnostics and XCP. It serves <c>cantoolbox serve</c> and <c>cantoolbox mcp</c>.
/// Thread-safe.
/// </summary>
public sealed class HeadlessHost : IToolBoxHost
{
    /// <summary>UDS services the API never sends: flashing, memory writes, DTC clearing, ECU reset, DID writes.</summary>
    private static readonly HashSet<byte> RefusedServices = [0x11, 0x14, 0x2E, 0x34, 0x35, 0x36, 0x37, 0x38, 0x3D];

    /// <summary>UDS services that change the ECU's state, which need <see cref="ToolBoxPermission.Control"/>.</summary>
    private static readonly HashSet<byte> ControlServices = [0x10, 0x27, 0x28, 0x29, 0x2C, 0x2F, 0x31, 0x83, 0x84, 0x85, 0x86, 0x87];

    private readonly HeadlessHostOptions _options;
    private readonly ToolBoxBackend _backend;
    private readonly HashSet<string> _ownerDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<SignalKey, SignalValueDto> _signals = new();
    private readonly SortedDictionary<int, XcpEntry> _xcp = [];
    private readonly SortedDictionary<int, ScriptEntry> _scripts = [];
    private readonly RateLimit _frameLimit;
    private readonly RateLimit _requestLimit;
    private readonly Sink _sink;
    private FrameSubscriber[] _frameSubscribers = [];
    private SignalSubscriber[] _signalSubscribers = [];
    private RecordingEntry? _recording;
    private int _nextXcp = 1;
    private int _nextScript = 1;
    private bool _disposed;

    /// <param name="adapters">The adapters to use; all of them (<see cref="DeviceCatalog.CreateAll"/>) when null, and then the host disposes them.</param>
    public HeadlessHost(HeadlessHostOptions? options = null, IReadOnlyList<IBusAdapter>? adapters = null)
        : this(options, new HeadlessBackend(adapters, (options ?? new HeadlessHostOptions()).TraceCapacity))
    {
    }

    /// <summary>A host on <paramref name="backend"/>'s channels, trace and databases; it disposes the backend.</summary>
    public HeadlessHost(HeadlessHostOptions? options, ToolBoxBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _options = options ?? new HeadlessHostOptions();
        _backend = backend;
        _frameLimit = new RateLimit(_options.MaxFramesPerSecond);
        _requestLimit = new RateLimit(_options.MaxRequestsPerSecond);
        _sink = new Sink(this);
        _dispatcher.AddSink(_sink);
        _dbc.Changed += (_, _) => _signals.Clear();
    }

    public ToolBoxPermission Permission => _options.Permission;

    private IReadOnlyList<IBusAdapter> _adapters => _backend.Adapters;

    private FrameDispatcher _dispatcher => _backend.Dispatcher;

    private TraceBuffer _trace => _backend.Trace;

    private MessageStatistics _stats => _backend.Statistics;

    private BusHealthMonitor _health => _backend.Health;

    private DbcSet _dbc => _backend.Databases;

    private DiagnosticDatabase _names => _backend.DiagnosticNames ?? _options.DiagnosticNames;

    /// <summary>The signal databases: callers that start the host (the CLI's <c>--dbc</c>) may add to it directly.</summary>
    public DbcSet Databases => _dbc;

    public event EventHandler<ActivityDto>? Activity;

    public static string Version =>
        typeof(HeadlessHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    // ---------------------------------------------------------------- status

    public async Task<ToolBoxStatusDto> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ChannelDto> channels = await ListChannelsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DatabaseDto> databases = await ListDatabasesAsync(cancellationToken).ConfigureAwait(false);
        int scripts, xcp;
        lock (_lock)
        {
            scripts = _scripts.Values.Count(s => s.Runner.IsRunning);
            xcp = _xcp.Count;
        }

        return new ToolBoxStatusDto(Version, Permission.ToString(), channels, databases, _trace.TotalCount, RecordingDto(), scripts, xcp);
    }

    // ---------------------------------------------------------------- devices and channels

    public async Task<DeviceListDto> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        var devices = new List<DeviceDto>();
        var unavailable = new List<UnavailableAdapterDto>();
        foreach (IBusAdapter adapter in _adapters)
        {
            if (!adapter.IsAvailable)
            {
                unavailable.Add(new UnavailableAdapterDto(adapter.Id, adapter.UnavailableReason ?? "not available"));
                continue;
            }

            if (adapter is LogPlaybackAdapter) continue;
            IReadOnlyList<DeviceInfo> found;
            try
            {
                found = await adapter.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unavailable.Add(new UnavailableAdapterDto(adapter.Id, $"cannot list devices ({ex.Message})"));
                continue;
            }

            foreach (DeviceInfo d in found)
            {
                string spec = DeviceCatalog.Spec(d);
                AdapterCapabilities c = d.Capabilities;
                devices.Add(new DeviceDto(spec, adapter.Id, d.DisplayName, c.SupportsFd, c.SupportsXl, c.IsLin, c.ListenOnly, IsAllowed(spec)));
            }
        }

        return new DeviceListDto(devices, unavailable);
    }

    public Task<IReadOnlyList<ChannelDto>> ListChannelsAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<ChannelDto>>(_backend.Channels.Select(ToDto).ToList());
    }

    public Task<ChannelDto> OpenChannelAsync(OpenChannelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(ToolBoxPermission.Control, "open a channel");
        return OpenCoreAsync(request, owner: false, cancellationToken);
    }

    /// <summary>
    /// Opens a channel for whoever started the host (<c>cantoolbox serve --device …</c>): no permission or allow-list
    /// check, and the device is allowed to clients from then on.
    /// </summary>
    public Task<ChannelDto> OpenAsOwnerAsync(OpenChannelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return OpenCoreAsync(request, owner: true, cancellationToken);
    }

    private async Task<ChannelDto> OpenCoreAsync(OpenChannelRequest request, bool owner, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Device)) throw Bad("Give the device to open.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            FoundDevice found = await DeviceCatalog.FindAsync(request.Device.Trim(), _adapters, request.PlaybackSpeed, cancellationToken).ConfigureAwait(false);
            string spec = DeviceCatalog.Spec(found.Device);
            if (owner)
            {
                lock (_ownerDevices) _ownerDevices.Add(spec);
            }
            else if (!IsAllowed(request.Device.Trim()) && !IsAllowed(spec) && !_backend.AllowsDevice(spec))
            {
                throw new ToolBoxException(ToolBoxErrorKind.Forbidden, $"{found.Device.DisplayName} ({spec}) is not on the list of devices clients may open.");
            }

            if (_backend.Channels.FirstOrDefault(c => c.Spec == spec && !found.Device.AdapterId.Equals("virtual", StringComparison.OrdinalIgnoreCase)) is { } open)
            {
                throw new ToolBoxException(ToolBoxErrorKind.Conflict, $"{found.Device.DisplayName} is already open as channel {open.Number}.");
            }

            BusConfig config = DeviceCatalog.Config(found.Device, 0, request.Bitrate, request.Fd, request.DataBitrate, request.ListenOnly, found.Options);
            BackendChannel channel;
            try
            {
                channel = await _backend.OpenAsync(found, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ToolBoxException)
            {
                Report("open channel", $"{spec}: {ex.Message}", ok: false);
                throw new ToolBoxException(ToolBoxErrorKind.Failed, $"Cannot open {found.Device.DisplayName}: {ex.Message}", ex);
            }

            BusConfig opened = channel.Bus.Config;
            Report("open channel", $"{channel.Number}: {spec} at {opened.NominalBitrate.ToString(CultureInfo.InvariantCulture)}{(opened.FdEnabled ? "/" + opened.DataBitrate.ToString(CultureInfo.InvariantCulture) : string.Empty)}");
            return ToDto(channel);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CloseChannelAsync(int channel, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Control, "close a channel");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BackendChannel open = Channel(channel);
            await CloseAsync(open).ConfigureAwait(false);
            Report("close channel", $"{channel}: {open.Spec}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- frames

    public async Task<int> SendFramesAsync(int channel, IReadOnlyList<string> frames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        Require(ToolBoxPermission.Transmit, "send frames");
        if (frames.Count == 0) throw Bad("Give at least one frame.");
        if (_options.MaxFramesPerSecond > 0 && frames.Count > _options.MaxFramesPerSecond)
        {
            throw Bad($"At most {_options.MaxFramesPerSecond} frames at a time.");
        }

        var parsed = new List<CanFrame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            if (!CandumpText.TryParse(frames[i], out CanFrame? frame, out string? error))
            {
                throw Bad(frames.Count == 1 ? $"'{frames[i]}': {error}" : $"Frame {i + 1} '{frames[i]}': {error}");
            }

            parsed.Add(frame);
        }

        BackendChannel open = SendableChannel(channel);
        if (!_frameLimit.TryTake(parsed.Count))
        {
            throw new ToolBoxException(ToolBoxErrorKind.TooManyRequests, $"More than {_options.MaxFramesPerSecond} frames a second.");
        }

        int sent = 0;
        try
        {
            foreach (CanFrame frame in parsed)
            {
                await Send(open, frame, cancellationToken).ConfigureAwait(false);
                sent++;
            }
        }
        finally
        {
            Report("send", $"{channel}: {sent} of {parsed.Count} frame(s){(parsed.Count == 1 ? ", " + CandumpText.Format(parsed[0]) : string.Empty)}", sent == parsed.Count);
        }

        return sent;
    }

    public Task<TracePageDto> GetFramesAsync(long since = 0, string? filter = null, int limit = 1000, CancellationToken cancellationToken = default)
    {
        FrameFilter f = Filter(filter);
        limit = Math.Clamp(limit, 1, 10_000);
        var result = new List<FrameDto>(Math.Min(limit, 1024));
        var chunk = new List<CanFrame>(4096);
        long from = Math.Max(0, since);
        long lost = 0;
        bool first = true;
        while (result.Count < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            chunk.Clear();
            int n = _trace.CopySince(from, chunk, out long next, out long chunkLost, 4096);
            if (first)
            {
                lost = chunkLost;
                first = false;
            }

            if (n == 0)
            {
                from = next;
                break;
            }

            long seq = next - n;
            int i = 0;
            for (; i < n && result.Count < limit; i++)
            {
                CanFrame frame = chunk[i];
                if (f.Matches(frame)) result.Add(FrameDto.From(frame, seq + i, _dbc.Find(frame)?.Name));
            }

            from = seq + i;
        }

        return Task.FromResult(new TracePageDto(result, from, lost));
    }

    public Task<IToolBoxSubscription<FrameDto>> SubscribeFramesAsync(string? filter = null, int capacity = 10_000, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        FrameFilter f = Filter(filter);
        FrameSubscriber? subscriber = null;
        var subscription = new Subscription<FrameDto>(capacity, s =>
        {
            lock (_lock) _frameSubscribers = _frameSubscribers.Where(x => !ReferenceEquals(x, subscriber)).ToArray();
        });
        subscriber = new FrameSubscriber(f, subscription);
        lock (_lock) _frameSubscribers = [.. _frameSubscribers, subscriber];
        return Task.FromResult<IToolBoxSubscription<FrameDto>>(subscription);
    }

    public Task<IReadOnlyList<MessageStatsDto>> GetMessageStatsAsync(int? channel = null, CancellationToken cancellationToken = default)
    {
        var list = new List<MessageStatsDto>();
        foreach (MessageStats s in _stats.Snapshot())
        {
            if (channel is { } ch && s.Key.Channel != ch) continue;
            CanFrame last = s.LastFrame;
            bool cycles = s.Count > 1 && s.AverageCycleNs > 0;
            list.Add(new MessageStatsDto(
                s.Key.Channel,
                last.IsError ? "ERR" : last.IdText,
                last.IsExtended,
                last.IsError ? null : _dbc.Find(last)?.Name,
                s.Count,
                cycles ? s.AverageCycleNs / 1e6 : null,
                cycles && s.MinCycleNs != long.MaxValue ? s.MinCycleNs / 1e6 : null,
                cycles ? s.MaxCycleNs / 1e6 : null,
                FrameDto.From(last, -1)));
        }

        return Task.FromResult<IReadOnlyList<MessageStatsDto>>(list.OrderBy(m => m.Ch).ThenBy(m => m.Ext).ThenBy(m => m.Id, StringComparer.Ordinal).ToList());
    }

    // ---------------------------------------------------------------- databases and signals

    public Task<IReadOnlyList<DatabaseDto>> ListDatabasesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DatabaseDto>>(_dbc.Databases.Select(ToDto).ToList());

    public async Task<DatabaseDto> LoadDatabaseAsync(string path, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Control, "load a database");
        if (string.IsNullOrWhiteSpace(path)) throw Bad("Give the file to load.");
        path = path.Trim();
        if (!J1939Database.IsName(path) && !File.Exists(path)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The file {path} does not exist.");
        DbcDatabase db;
        try
        {
            db = await _backend.LoadDatabaseAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidDataException or OverflowException or NotSupportedException)
        {
            Report("load database", $"{path}: {ex.Message}", ok: false);
            throw Bad($"Cannot load {path}: {ex.Message}");
        }

        Report("load database", path);
        return ToDto(db);
    }

    public async Task UnloadDatabasesAsync(CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Control, "unload the databases");
        await _backend.ClearDatabasesAsync().ConfigureAwait(false);
        Report("unload databases", string.Empty);
    }

    public Task<IReadOnlyList<MessageInfoDto>> ListMessagesAsync(string? search = null, CancellationToken cancellationToken = default)
    {
        var list = new List<MessageInfoDto>();
        foreach (DbcDatabase db in _dbc.Databases)
        {
            foreach (DbcMessage m in db.Messages)
            {
                if (!string.IsNullOrWhiteSpace(search)
                    && !m.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)
                    && !m.IdText.Equals(search.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(ToDto(db, m));
            }
        }

        return Task.FromResult<IReadOnlyList<MessageInfoDto>>(list);
    }

    public Task<DecodedFrameDto> DecodeAsync(string frame, int channel = 1, CancellationToken cancellationToken = default)
    {
        if (!CandumpText.TryParse(frame, out CanFrame? parsed, out string? error)) throw Bad($"'{frame}': {error}");
        CanFrame f = parsed with { Channel = channel };
        DbcMessage? m = _dbc.Find(f);
        IReadOnlyList<SignalValueDto> signals = m is null ? [] : Decode(m, f);
        return Task.FromResult(new DecodedFrameDto(FrameDto.From(f, -1, m?.Name), m?.Name, signals));
    }

    public Task<IReadOnlyList<SignalValueDto>> GetSignalsAsync(IReadOnlyList<string>? names = null, int? channel = null, CancellationToken cancellationToken = default)
    {
        SignalSelection selection = SignalSelection.Parse(names);
        List<SignalValueDto> list = _signals.Values
            .Where(v => (channel is null || v.Ch == channel) && selection.Matches(v.Message, v.Signal))
            .OrderBy(v => v.Ch).ThenBy(v => v.Message, StringComparer.Ordinal).ThenBy(v => v.Signal, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult<IReadOnlyList<SignalValueDto>>(list);
    }

    public Task<IToolBoxSubscription<SignalValueDto>> SubscribeSignalsAsync(IReadOnlyList<string>? names = null, int capacity = 10_000, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        SignalSelection selection = SignalSelection.Parse(names);
        SignalSubscriber? subscriber = null;
        var subscription = new Subscription<SignalValueDto>(capacity, s =>
        {
            lock (_lock) _signalSubscribers = _signalSubscribers.Where(x => !ReferenceEquals(x, subscriber)).ToArray();
        });
        subscriber = new SignalSubscriber(selection, subscription);
        lock (_lock) _signalSubscribers = [.. _signalSubscribers, subscriber];
        return Task.FromResult<IToolBoxSubscription<SignalValueDto>>(subscription);
    }

    public async Task<FrameDto> SendMessageAsync(int channel, string message, IReadOnlyDictionary<string, string> signals, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signals);
        Require(ToolBoxPermission.Transmit, "send a message");
        DbcMessage m = FindMessage(message);
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach ((string name, string text) in signals)
        {
            DbcSignal s = m.Signals.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"{m.Name} has no signal {name}. It has: {string.Join(", ", m.Signals.Select(x => x.Name))}.");
            values[s.Name] = SignalValue(s, text);
        }

        CanFrame frame = m.ToFrame(m.Encode(values));
        BackendChannel open = SendableChannel(channel);
        if (!_frameLimit.TryTake(1)) throw new ToolBoxException(ToolBoxErrorKind.TooManyRequests, $"More than {_options.MaxFramesPerSecond} frames a second.");
        try
        {
            await Send(open, frame, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolBoxException)
        {
            Report("send message", $"{channel}: {m.Name}", ok: false);
            throw;
        }

        Report("send message", $"{channel}: {m.Name} {CandumpText.Format(frame)}");
        return FrameDto.From(frame with { Channel = channel, Direction = FrameDirection.Tx, TimestampNs = HostClock.NowNs }, -1, m.Name);
    }

    // ---------------------------------------------------------------- recording

    public async Task<RecordingDto> StartRecordingAsync(RecordingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(ToolBoxPermission.Control, "record");
        if (string.IsNullOrWhiteSpace(request.Path)) throw Bad("Give the file to record to.");
        if (request.Channel is { } c) Channel(c);
        RecordingOptions options = Recording(request);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(request.Path));
        if (dir is not null && !Directory.Exists(dir)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The folder {dir} does not exist.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_recording is { Running: true }) throw new ToolBoxException(ToolBoxErrorKind.Conflict, $"Already recording to {_recording.Path}.");
            LogRecorder recorder;
            try
            {
                recorder = LogRecorder.Start(request.Path, options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                Report("start recording", $"{request.Path}: {ex.Message}", ok: false);
                throw Bad($"Cannot record to {request.Path}: {ex.Message}");
            }

            _recording = new RecordingEntry(request.Path, recorder) { Running = true };
            _dispatcher.AddSink(recorder, request.Channel);
            string how = options.Describe();
            Report("start recording", request.Path + (how.Length > 0 ? $" ({how})" : string.Empty));
            return RecordingDto()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RecordingDto?> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Control, "stop recording");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_recording is not { Running: true } r) return RecordingDto();
            await StopRecordingCoreAsync(r).ConfigureAwait(false);
            Report("stop recording", $"{r.Path}: {r.Recorder.Written.ToString("N0", CultureInfo.InvariantCulture)} frames");
            return RecordingDto();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<RecordingDto?> GetRecordingAsync(CancellationToken cancellationToken = default) => Task.FromResult(RecordingDto());

    // ---------------------------------------------------------------- health

    public Task<HealthDto> GetHealthAsync(int channel, CancellationToken cancellationToken = default)
    {
        ChannelHealth h = _health.Report(channel) ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"Channel {channel} has no health report: it is not open.");
        return Task.FromResult(new HealthDto(
            h.Channel,
            h.Frames,
            h.ErrorFrames,
            h.ErrorRate,
            h.ByType.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            h.State.ToString(),
            h.WorstState.ToString(),
            h.TransmitErrorCounter,
            h.ReceiveErrorCounter,
            h.PeakLoad,
            h.AverageLoad,
            h.BusOffCount,
            HealthReport.Summary(h)));
    }

    // ---------------------------------------------------------------- diagnostics

    public Task<DiagnosticNamesDto> GetDiagnosticNamesAsync(CancellationToken cancellationToken = default)
    {
        DiagnosticDatabase names = _names;
        return Task.FromResult(new DiagnosticNamesDto(
            names.EcuName,
            [.. names.Dids.Select(d => new DiagnosticDidDto(d.Id.ToString("X4", CultureInfo.InvariantCulture), d.Name, [.. d.Fields.Select(Field).Where(f => f.Length > 0)]))],
            [
                .. names.Dtcs.Select(d => new DiagnosticCodeDto(new UdsDtc(d.Key, 0).Name, d.Value)),
                .. names.BaseDtcs.Select(d => new DiagnosticCodeDto(Obd.FormatDtc(d.Key), d.Value)),
            ],
            [.. names.Routines.Select(r => new DiagnosticCodeDto(r.Key.ToString("X4", CultureInfo.InvariantCulture), r.Value))]));

        static string Field(DiagnosticField f) => f.Unit.Length == 0 ? f.Name : f.Name.Length == 0 ? f.Unit : $"{f.Name} ({f.Unit})";
    }

    public async Task<UdsResultDto> UdsRequestAsync(UdsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        byte[] bytes;
        try
        {
            bytes = UdsClient.ParseHex(request.Request ?? string.Empty);
        }
        catch (FormatException ex)
        {
            throw Bad($"The request is not hex bytes: {ex.Message}");
        }

        if (bytes.Length == 0) throw Bad("Give the request bytes, such as 22 F1 90.");
        byte service = bytes[0];
        if (RefusedServices.Contains(service))
        {
            throw new ToolBoxException(ToolBoxErrorKind.Forbidden, $"{Uds.ServiceName(service)} is not sent through the integration API. Use the app or a script.");
        }

        Require(ControlServices.Contains(service) ? ToolBoxPermission.Control : ToolBoxPermission.Transmit, Uds.ServiceName(service));
        BackendChannel open = SendableChannel(request.Channel);
        TakeRequest();
        var options = new IsoTpOptions
        {
            TxId = request.TxId,
            RxId = request.RxId,
            Extended = request.Extended,
            Fd = request.Fd,
            FrameLength = request.Fd ? 64 : 8,
        };

        string requestText = UdsClient.Hex(bytes);
        using var iso = new IsoTpChannel(options, (f, ct) => open.Bus.SendAsync(f with { Channel = open.Number }, ct));
        _dispatcher.AddSink(iso, open.Number);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var uds = new UdsClient(iso) { ResponseTimeout = TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 50, 60_000)) };
            byte[] response = await uds.RequestAsync(bytes, cancellationToken: cancellationToken).ConfigureAwait(false);
            Report("uds", $"{open.Number}: {requestText} → {UdsClient.Hex(response.AsSpan(0, Math.Min(response.Length, 16)))}");
            return new UdsResultDto(requestText, UdsClient.Hex(response), true, null, null, clock.Elapsed.TotalMilliseconds,
                [.. _names.DescribeAnswer(bytes, response).Select(v => new DiagnosticValueDto(v.Name, v.Text, v.Value is { } n && double.IsFinite(n) ? n : null, v.Unit))]);
        }
        catch (UdsNegativeResponseException ex)
        {
            Report("uds", $"{open.Number}: {requestText} → {ex.Message}", ok: false);
            return new UdsResultDto(requestText, null, false, ex.Message, ex.Code, clock.Elapsed.TotalMilliseconds, []);
        }
        catch (TimeoutException ex)
        {
            Report("uds", $"{open.Number}: {requestText} → no answer", ok: false);
            throw new ToolBoxException(ToolBoxErrorKind.Timeout, ex.Message, ex);
        }
        catch (Exception ex) when (ex is UdsTransportException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            Report("uds", $"{open.Number}: {requestText} → {ex.Message}", ok: false);
            throw new ToolBoxException(ToolBoxErrorKind.Failed, ex.Message, ex);
        }
        finally
        {
            _dispatcher.RemoveSink(iso);
        }
    }

    public async Task<IReadOnlyList<ObdValueDto>> ReadObdAsync(int channel, byte pid, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Transmit, "read an OBD-II PID");
        BackendChannel open = SendableChannel(channel);
        TakeRequest();
        using var obd = new ObdClient((f, ct) => open.Bus.SendAsync(f with { Channel = open.Number }, ct));
        _dispatcher.AddSink(obd, open.Number);
        try
        {
            IReadOnlyList<ObdValue> values = await obd.ReadPidAsync(pid, cancellationToken).ConfigureAwait(false);
            if (values.Count == 0) throw new ToolBoxException(ToolBoxErrorKind.Timeout, $"No ECU answered PID {pid:X2}.");
            Report("obd", $"{open.Number}: PID {pid:X2} from {values.Count} ECU(s)");
            return values.Select(v => new ObdValueDto(v.EcuId.ToString("X3", CultureInfo.InvariantCulture), v.Pid.ToString("X2", CultureInfo.InvariantCulture), v.Name, v.Text, v.Value)).ToList();
        }
        catch (TimeoutException ex)
        {
            throw new ToolBoxException(ToolBoxErrorKind.Timeout, ex.Message, ex);
        }
        catch (Exception ex) when (ex is UdsTransportException or InvalidOperationException or InvalidDataException)
        {
            throw new ToolBoxException(ToolBoxErrorKind.Failed, ex.Message, ex);
        }
        finally
        {
            _dispatcher.RemoveSink(obd);
        }
    }

    // ---------------------------------------------------------------- XCP and CCP

    public async Task<XcpSessionDto> OpenXcpAsync(XcpOpenRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(ToolBoxPermission.Transmit, "connect by XCP or CCP");
        if (string.IsNullOrWhiteSpace(request.A2l)) throw Bad("Give the A2L file.");
        if (!File.Exists(request.A2l)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The file {request.A2l} does not exist.");
        if ((request.CommandId is null) != (request.ResponseId is null)) throw Bad("Give both the command and the response ID, or neither.");
        BackendChannel open = SendableChannel(request.Channel);
        A2lFile a2l;
        try
        {
            a2l = await Task.Run(() => A2l.Load(request.A2l), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException)
        {
            throw Bad($"Cannot read {request.A2l}: {ex.Message}");
        }

        FrameSender send = (f, ct) => open.Bus.SendAsync(f with { Channel = open.Number }, ct);
        CalibrationOptions? overrides = request.CommandId is { } cro && request.ResponseId is { } dto
            ? new CalibrationOptions
            {
                CommandId = cro,
                ResponseId = dto,
                CommandExtended = cro > 0x7FF,
                ResponseExtended = dto > 0x7FF,
                StationAddress = request.Station ?? a2l.Ccp?.StationAddress ?? 0,
            }
            : null;
        ICalibrationClient client;
        try
        {
            client = CalibrationSession.CreateClient(a2l, send, request.Ccp ? true : null, overrides);
        }
        catch (CalibrationException ex)
        {
            throw Bad(ex.Message);
        }

        if (client is CalibrationClientBase b)
        {
            CalibrationOptions o = b.Options with { Timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 20, 10_000)) };
            if (request.Station is { } st) o = o with { StationAddress = st };
            client.Dispose();
            client = b is CcpClient ? new CcpClient(o, send) : new XcpClient(o, send);
        }

        _dispatcher.AddSink(client, open.Number);
        var session = new CalibrationSession(a2l, client);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CalibrationException or TimeoutException or OperationCanceledException)
        {
            _dispatcher.RemoveSink(client);
            client.Dispose();
            Report("xcp connect", $"{open.Number}: {Path.GetFileName(request.A2l)}: {ex.Message}", ok: false);
            if (ex is OperationCanceledException) throw;
            throw new ToolBoxException(ex is CalibrationException { ErrorCode: not null } ? ToolBoxErrorKind.Failed : ToolBoxErrorKind.Timeout, $"Cannot connect: {ex.Message}", ex);
        }

        XcpEntry entry;
        lock (_lock)
        {
            entry = new XcpEntry(_nextXcp++, open.Number, Path.GetFullPath(request.A2l), session);
            _xcp.Add(entry.Id, entry);
        }

        Report("xcp connect", $"{open.Number}: {client.Description}");
        return ToDto(entry);
    }

    public Task<IReadOnlyList<XcpSessionDto>> ListXcpAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<XcpSessionDto>>(_xcp.Values.Select(ToDto).ToList());
    }

    public async Task<XcpValueDto> ReadXcpAsync(int session, string name, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Transmit, "read by XCP");
        XcpEntry entry = Xcp(session);
        A2lObject o = XcpObject(entry, name);
        TakeRequest();
        try
        {
            A2lValue value = await entry.Session.ReadAsync(o.Name, cancellationToken).ConfigureAwait(false);
            return ToDto(value);
        }
        catch (CalibrationException ex)
        {
            throw new ToolBoxException(ex.ErrorCode is null ? ToolBoxErrorKind.Timeout : ToolBoxErrorKind.Failed, ex.Message, ex);
        }
    }

    public async Task<XcpValueDto> WriteXcpAsync(int session, string name, IReadOnlyList<string> values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        Require(ToolBoxPermission.Control, "write calibration");
        XcpEntry entry = Xcp(session);
        A2lObject o = XcpObject(entry, name);
        if (values.Count == 0) throw Bad("Give the value to write.");
        if (o is A2lMeasurement { Writable: false }) throw new ToolBoxException(ToolBoxErrorKind.Forbidden, $"{o.Name} is a measurement that cannot be written.");
        TakeRequest();
        var numbers = new List<double>(values.Count);
        bool allNumbers = true;
        foreach (string v in values)
        {
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) numbers.Add(d);
            else allNumbers = false;
        }

        if (!allNumbers && values.Count != 1) throw Bad("Give numbers, or one text for an ASCII characteristic or a value-table entry.");
        try
        {
            A2lValue written = allNumbers
                ? await entry.Session.WriteAsync(o.Name, numbers, cancellationToken).ConfigureAwait(false)
                : await entry.Session.WriteTextAsync(o.Name, values[0], cancellationToken).ConfigureAwait(false);
            Report("xcp write", $"{entry.Channel}: {o.Name} = {written.Text}");
            return ToDto(written);
        }
        catch (CalibrationException ex)
        {
            Report("xcp write", $"{entry.Channel}: {o.Name}: {ex.Message}", ok: false);
            throw new ToolBoxException(ex.ErrorCode is not null ? ToolBoxErrorKind.Failed : ex.Message.StartsWith("No answer", StringComparison.Ordinal) ? ToolBoxErrorKind.Timeout : ToolBoxErrorKind.BadRequest, ex.Message, ex);
        }
        catch (ArgumentException ex)
        {
            throw Bad(ex.Message);
        }
    }

    public async Task CloseXcpAsync(int session, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Transmit, "disconnect XCP");
        XcpEntry entry;
        lock (_lock)
        {
            if (!_xcp.Remove(session, out entry!)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"There is no XCP session {session}.");
        }

        await CloseXcpCoreAsync(entry).ConfigureAwait(false);
        Report("xcp disconnect", $"{entry.Channel}: session {session}");
    }

    // ---------------------------------------------------------------- scripts

    public async Task<ScriptDto> RunScriptAsync(ScriptRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(ToolBoxPermission.Control, "run a script");
        if ((request.Code is null) == (request.Path is null)) throw Bad("Give the script's code or its file, not both.");
        string code;
        string name;
        if (request.Path is { } path)
        {
            if (!File.Exists(path)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The script {path} does not exist.");
            code = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            name = request.Name ?? Path.GetFileName(path);
        }
        else
        {
            code = request.Code!;
            name = request.Name ?? "script";
        }

        BackendChannel? open = request.Channel is { } ch ? Channel(ch) : null;
        var host = new ScriptHost(open?.Bus, _dbc);
        var runner = new ScriptRunner(name, host);
        ScriptEntry entry;
        lock (_lock)
        {
            ThrowIfDisposed();
            entry = new ScriptEntry(_nextScript++, runner, host);
            _scripts.Add(entry.Id, entry);
        }

        runner.StateChanged += (_, _) =>
        {
            if (runner.State is ScriptRunState.Finished or ScriptRunState.Stopped or ScriptRunState.Failed) _dispatcher.RemoveSink(runner);
        };
        if (open is not null) _dispatcher.AddSink(runner, open.Number);
        Report("run script", $"{entry.Id}: {name}{(open is null ? string.Empty : $" on channel {open.Number}")}");
        await runner.StartAsync(code).ConfigureAwait(false);
        return ToDto(entry);
    }

    public Task<IReadOnlyList<ScriptDto>> ListScriptsAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<ScriptDto>>(_scripts.Values.Select(ToDto).ToList());
    }

    public Task<ScriptDto> GetScriptAsync(int id, CancellationToken cancellationToken = default) => Task.FromResult(ToDto(Script(id)));

    public Task<ScriptDto> StopScriptAsync(int id, CancellationToken cancellationToken = default)
    {
        Require(ToolBoxPermission.Control, "stop a script");
        ScriptEntry entry = Script(id);
        if (entry.Runner.IsRunning)
        {
            entry.Runner.Stop();
            Report("stop script", $"{id}: {entry.Runner.Name}");
        }

        return Task.FromResult(ToDto(entry));
    }

    // ---------------------------------------------------------------- closing

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
        }
        finally
        {
            _gate.Release();
        }

        ScriptEntry[] scripts;
        XcpEntry[] xcp;
        lock (_lock)
        {
            scripts = [.. _scripts.Values];
            xcp = [.. _xcp.Values];
            _xcp.Clear();
            foreach (FrameSubscriber s in _frameSubscribers) s.Subscription.Complete();
            foreach (SignalSubscriber s in _signalSubscribers) s.Subscription.Complete();
            _frameSubscribers = [];
            _signalSubscribers = [];
        }

        foreach (ScriptEntry s in scripts)
        {
            s.Runner.Stop();
            s.Runner.Dispose();
        }

        foreach (XcpEntry x in xcp) await CloseXcpCoreAsync(x).ConfigureAwait(false);
        if (_recording is { Running: true } r) await StopRecordingCoreAsync(r).ConfigureAwait(false);
        _dispatcher.RemoveSink(_sink);

        // Without a window this closes the channels; in the app they stay the app's.
        await _backend.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    // ---------------------------------------------------------------- helpers

    internal static ToolBoxException Bad(string message) => new(ToolBoxErrorKind.BadRequest, message);

    private void Require(ToolBoxPermission level, string what)
    {
        if (Permission < level)
        {
            throw new ToolBoxException(ToolBoxErrorKind.Forbidden, $"To {what} the integration API needs the {level} permission; it has {Permission}.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void TakeRequest()
    {
        if (!_requestLimit.TryTake(1)) throw new ToolBoxException(ToolBoxErrorKind.TooManyRequests, $"More than {_options.MaxRequestsPerSecond} requests a second.");
    }

    private bool IsAllowed(string spec)
    {
        lock (_ownerDevices)
        {
            if (_ownerDevices.Contains(spec)) return true;
        }

        foreach (string pattern in _options.AllowedDevices)
        {
            if (pattern == "*") return true;
            if (pattern.EndsWith('*'))
            {
                if (spec.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (spec.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void Report(string operation, string detail, bool ok = true) =>
        Activity?.Invoke(this, new ActivityDto(DateTimeOffset.Now, _options.ClientName, operation, detail, ok));

    private BackendChannel Channel(int number)
    {
        IReadOnlyList<BackendChannel> open = _backend.Channels;
        return open.FirstOrDefault(c => c.Number == number)
            ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, open.Count == 0 ? "No channel is open." : $"Channel {number} is not open. Open: {string.Join(", ", open.Select(c => c.Number))}.");
    }

    private BackendChannel SendableChannel(int number)
    {
        BackendChannel c = Channel(number);
        if (c.Bus.Config.ListenOnly) throw new ToolBoxException(ToolBoxErrorKind.Conflict, $"Channel {number} is listen-only and cannot send.");
        return c;
    }

    private static async Task Send(BackendChannel open, CanFrame frame, CancellationToken ct)
    {
        try
        {
            await open.Bus.SendAsync(frame with { Channel = open.Number, Direction = FrameDirection.Tx }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"Channel {open.Number} cannot send {CandumpText.Format(frame)}: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new ToolBoxException(ToolBoxErrorKind.Failed, $"Channel {open.Number}: {ex.Message}", ex);
        }
    }

    private async Task CloseAsync(BackendChannel open)
    {
        // What uses the channel goes first.
        XcpEntry[] xcp;
        ScriptEntry[] scripts;
        lock (_lock)
        {
            xcp = _xcp.Values.Where(x => x.Channel == open.Number).ToArray();
            foreach (XcpEntry x in xcp) _xcp.Remove(x.Id);
            scripts = _scripts.Values.Where(s => ReferenceEquals(s.Host.Channel, open.Bus) && s.Runner.IsRunning).ToArray();
        }

        foreach (XcpEntry x in xcp) await CloseXcpCoreAsync(x).ConfigureAwait(false);
        foreach (ScriptEntry s in scripts) s.Runner.Stop();
        await _backend.CloseAsync(open).ConfigureAwait(false);
    }

    private async Task CloseXcpCoreAsync(XcpEntry entry)
    {
        try
        {
            await entry.Session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
            // The ECU or the channel went away.
        }
        finally
        {
            _dispatcher.RemoveSink(entry.Session.Client);
            entry.Session.Client.Dispose();
        }
    }

    private async Task StopRecordingCoreAsync(RecordingEntry r)
    {
        _dispatcher.RemoveSink(r.Recorder);
        await r.Recorder.DisposeAsync().ConfigureAwait(false);
        r.Running = false;
    }

    private static FrameFilter Filter(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return FrameFilter.All;
        return FrameFilter.TryParse(text, out FrameFilter? filter, out string? error) ? filter : throw Bad($"Filter '{text}': {error}");
    }

    private RecordingOptions Recording(RecordingRequest r)
    {
        FrameTrigger? Trigger(string? text, string what)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return FrameTrigger.TryParse(text, _dbc, out FrameTrigger? t, out string? error) ? t : throw Bad($"The {what} trigger '{text}': {error}");
        }

        FrameTrigger? start = Trigger(r.Start, "start");
        FrameTrigger? stop = Trigger(r.Stop, "stop");
        if (r.PreSeconds is < 0 or > 3600 || r.PostSeconds is < 0 or > 3600) throw Bad("Pre and post times are 0 to 3600 seconds.");
        if (r.PreSeconds > 0 && start is null) throw Bad("A pre-trigger time needs a start trigger.");
        if (r.PostSeconds > 0 && stop is null) throw Bad("A post-trigger time needs a stop trigger.");
        if (r.Rearm && (start is null || stop is null)) throw Bad("Rearming needs a start and a stop trigger.");
        if (r.SplitMegabytes is { } mb && mb < RecordingOptions.MinSplitMegabytes) throw Bad($"Split at {RecordingOptions.MinSplitMegabytes} MB or more.");
        if (r.SplitMinutes is { } min && min * 60 < RecordingOptions.MinSplitSeconds) throw Bad($"Split after {RecordingOptions.MinSplitSeconds} seconds or more.");
        return new RecordingOptions
        {
            Filter = Filter(r.Filter),
            Start = start,
            Stop = stop,
            PreTrigger = TimeSpan.FromSeconds(r.PreSeconds),
            PostTrigger = TimeSpan.FromSeconds(r.PostSeconds),
            Rearm = r.Rearm,
            SplitBytes = r.SplitMegabytes is double m ? (long)(m * 1_048_576) : null,
            SplitAfter = r.SplitMinutes is double t ? TimeSpan.FromMinutes(t) : null,
        };
    }

    private RecordingDto? RecordingDto()
    {
        if (_recording is not { } r) return null;
        LogRecorder rec = r.Recorder;
        return new RecordingDto(r.Running, r.Path, rec.State.ToString(), rec.Written, rec.Skipped, rec.Dropped, rec.Files, rec.Error?.Message);
    }

    private DbcMessage FindMessage(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Bad("Give the message's name.");
        if (_dbc.IsEmpty) throw new ToolBoxException(ToolBoxErrorKind.Conflict, "No database is loaded.");
        return _dbc.Messages.FirstOrDefault(m => m.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The databases have no message {name}.");
    }

    private static double SignalValue(DbcSignal s, string text)
    {
        text = (text ?? string.Empty).Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return v;
        foreach ((long raw, string description) in s.ValueDescriptions)
        {
            if (description.Equals(text, StringComparison.OrdinalIgnoreCase)) return s.ToPhysical(unchecked((ulong)raw));
        }

        throw Bad(s.ValueDescriptions.Count == 0
            ? $"{s.Name} takes a number, not '{text}'."
            : $"{s.Name} takes a number or one of: {string.Join(", ", s.ValueDescriptions.Values)}.");
    }

    private static List<SignalValueDto> Decode(DbcMessage m, CanFrame f)
    {
        var list = new List<SignalValueDto>(m.Signals.Count);
        foreach (DecodedSignal d in m.Decode(f.Data.Span))
        {
            string text = d.Signal.FormatValue(d.Value);
            if (d.Description is { } desc) text += $" ({desc})";
            list.Add(new SignalValueDto(f.Channel, m.Name, d.Signal.Name, d.Value, text, d.Signal.Unit, f.TimestampNs / 1e9, f.TimestampNs));
        }

        return list;
    }

    private XcpEntry Xcp(int id)
    {
        lock (_lock)
        {
            return _xcp.TryGetValue(id, out XcpEntry? x) ? x : throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"There is no XCP session {id}.");
        }
    }

    private static A2lObject XcpObject(XcpEntry entry, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Bad("Give the measurement or characteristic.");
        return entry.Session.A2l.Find(name.Trim())
            ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The A2L has no measurement or characteristic called {name}.");
    }

    private ScriptEntry Script(int id)
    {
        lock (_lock)
        {
            return _scripts.TryGetValue(id, out ScriptEntry? s) ? s : throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"There is no script {id}.");
        }
    }

    private ChannelDto ToDto(BackendChannel c)
    {
        BusConfig config = c.Bus.Config;
        BusStatus status = c.Bus.Status;
        return new ChannelDto(
            c.Number,
            c.Spec,
            c.Bus.Device.DisplayName,
            config.NominalBitrate,
            config.FdEnabled,
            config.FdEnabled ? config.DataBitrate : null,
            config.ListenOnly,
            c.Bus.Device.Capabilities.IsLin,
            status.State.ToString(),
            status.TransmitErrorCounter,
            status.ReceiveErrorCounter,
            _backend.Load.TryGetValue(c.Number, out double load) ? load : null);
    }

    private static DatabaseDto ToDto(DbcDatabase db) => new(
        db.FileName ?? "(unnamed)",
        db.Format.ToString(),
        db.Messages.Count,
        db.Messages.Sum(m => m.Signals.Count),
        string.Equals(db.TextAttribute("ProtocolType"), "J1939", StringComparison.OrdinalIgnoreCase) || db.Messages.Any(m => m.IsJ1939),
        db.Warnings);

    private static MessageInfoDto ToDto(DbcDatabase db, DbcMessage m) => new(
        m.Name,
        m.IdText,
        m.IsExtended,
        m.Size,
        m.IsFd,
        m.IsJ1939,
        m.Transmitter.Length > 0 ? m.Transmitter : null,
        m.CycleTimeMs,
        m.Comment,
        db.FileName ?? "(unnamed)",
        m.Signals.Select(s => new SignalInfoDto(s.Name, s.StartBit, s.Length, s.ByteOrder == SignalByteOrder.BigEndian, s.IsSigned, s.Factor, s.Offset, s.Minimum, s.Maximum, s.Unit, s.Comment, s.ValueDescriptions)).ToList());

    private static XcpSessionDto ToDto(XcpEntry x) => new(
        x.Id,
        x.Channel,
        x.Session.Client.Protocol,
        x.A2l,
        x.Session.Client.Description,
        x.Session.A2l.Measurements.Select(m => m.Name).ToList(),
        x.Session.A2l.Characteristics.Select(c => c.Name).ToList());

    private static XcpValueDto ToDto(A2lValue v) => new(v.Object.Name, v.Values, v.Text, v.Object.Unit);

    private static ScriptDto ToDto(ScriptEntry s) => new(
        s.Id,
        s.Runner.Name,
        s.Runner.State.ToString().ToLowerInvariant(),
        s.Host.Lines(),
        s.Runner.TestResults.Count(t => t.Outcome == TestOutcome.Passed),
        s.Runner.TestResults.Count(t => t.Outcome == TestOutcome.Failed));

    /// <summary>The host's one sink in the dispatcher: trace, statistics, load, health, signal values and the subscribers.</summary>
    private sealed class Sink(HeadlessHost host) : IFrameSink
    {
        private readonly object _traceLock = new();

        public void OnFrame(CanFrame frame)
        {
            long seq = -1;
            if (host._backend.HostFeedsTrace)
            {
                lock (_traceLock)
                {
                    seq = host._trace.TotalCount;
                    host._trace.Add(frame);
                }

                host._stats.OnFrame(frame);
                host._health.OnFrame(frame);
            }

            DbcMessage? m = frame.IsError || host._dbc.IsEmpty ? null : host._dbc.Find(frame);
            FrameSubscriber[] frames = host._frameSubscribers;
            if (frames.Length > 0)
            {
                FrameDto? dto = null;
                foreach (FrameSubscriber s in frames)
                {
                    if (s.Filter.Matches(frame)) s.Subscription.Post(dto ??= FrameDto.From(frame, seq, m?.Name));
                }
            }

            if (m is null) return;
            SignalSubscriber[] signals = host._signalSubscribers;
            foreach (SignalValueDto v in Decode(m, frame))
            {
                host._signals[new SignalKey(v.Ch, v.Message, v.Signal)] = v;
                foreach (SignalSubscriber s in signals)
                {
                    if (s.Selection.Matches(v.Message, v.Signal)) s.Subscription.Post(v);
                }
            }
        }
    }

    private sealed record FrameSubscriber(FrameFilter Filter, Subscription<FrameDto> Subscription);

    private sealed record SignalSubscriber(SignalSelection Selection, Subscription<SignalValueDto> Subscription);

    private readonly record struct SignalKey(int Channel, string Message, string Signal);

    private sealed record XcpEntry(int Id, int Channel, string A2l, CalibrationSession Session);

    private sealed record ScriptEntry(int Id, ScriptRunner Runner, ScriptHost Host);

    private sealed class RecordingEntry(string path, LogRecorder recorder)
    {
        public string Path { get; } = path;

        public LogRecorder Recorder { get; } = recorder;

        public bool Running { get; set; }
    }

    /// <summary>A script's bus and databases, and its newest 1000 output lines.</summary>
    private sealed class ScriptHost(IBusChannel? channel, DbcSet dbc) : IScriptHost
    {
        private const int MaxLines = 1000;
        private readonly Queue<string> _lines = new();

        public IBusChannel? Channel { get; } = channel;

        public DbcSet Dbc { get; } = dbc;

        public void Write(ScriptOutput output)
        {
            ArgumentNullException.ThrowIfNull(output);
            string line = output.Kind switch
            {
                ScriptOutputKind.Error => "! " + output.Text,
                ScriptOutputKind.Info => "· " + output.Text,
                _ => output.Text,
            };
            lock (_lines)
            {
                _lines.Enqueue(line);
                while (_lines.Count > MaxLines) _lines.Dequeue();
            }
        }

        public IReadOnlyList<string> Lines()
        {
            lock (_lines) return [.. _lines];
        }
    }
}

/// <summary>Which signals a client asked for: <c>Message.Signal</c> or <c>Signal</c>, case ignored; all when empty.</summary>
internal sealed class SignalSelection
{
    private readonly HashSet<string> _full = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _signal = new(StringComparer.OrdinalIgnoreCase);

    public static SignalSelection Parse(IReadOnlyList<string>? names)
    {
        var s = new SignalSelection();
        foreach (string raw in names ?? [])
        {
            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Contains('.', StringComparison.Ordinal)) s._full.Add(part);
                else s._signal.Add(part);
            }
        }

        return s;
    }

    public bool IsAll => _full.Count == 0 && _signal.Count == 0;

    public bool Matches(string message, string signal) => IsAll || _signal.Contains(signal) || _full.Contains(message + "." + signal);
}
