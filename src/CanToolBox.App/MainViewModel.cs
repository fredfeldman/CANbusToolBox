using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CanToolBox.Adapters.GsUsb;
using CanToolBox.Adapters.Kvaser;
using CanToolBox.Adapters.Network;
using CanToolBox.Adapters.Pcan;
using CanToolBox.Adapters.Plin;
using CanToolBox.Adapters.Slcan;
using CanToolBox.Adapters.Vector;
using CanToolBox.Adapters.Virtual;
using CanToolBox.App.Bits;
using CanToolBox.App.CanOpen;
using CanToolBox.App.Compare;
using CanToolBox.App.DbcEditor;
using CanToolBox.App.Diagnostics;
using CanToolBox.App.Health;
using CanToolBox.App.Monitor;
using CanToolBox.App.Recording;
using CanToolBox.App.Scripts;
using CanToolBox.App.Signals;
using CanToolBox.App.Trace;
using CanToolBox.App.Transmit;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App;

/// <summary>A replay speed in the speed list; 0 means as fast as possible.</summary>
public sealed record SpeedChoice(string Label, double Speed)
{
    public override string ToString() => Label;
}

/// <summary>A time span the plot shows; 0 shows everything kept.</summary>
public sealed record PlotWindowChoice(string Label, double Seconds)
{
    public override string ToString() => Label;
}

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>Rows the grid keeps; past this the oldest <see cref="TrimRows"/> go.</summary>
    private const int MaxRows = 100_000;
    private const int TrimRows = 20_000;

    /// <summary>Rows added per UI tick at most, so a burst cannot freeze the window.</summary>
    private const int MaxRowsPerTick = 20_000;

    private static readonly int[] AnyNominalBitrates = [10_000, 20_000, 33_333, 50_000, 83_333, 100_000, 125_000, 250_000, 500_000, 800_000, 1_000_000];
    private static readonly int[] AnyDataBitrates = [1_000_000, 2_000_000, 4_000_000, 5_000_000, 8_000_000];

    /// <summary>Frames decoded into the signal history at a time; more slices follow while the tick has time left.</summary>
    private const int HistorySliceFrames = 2_000;

    /// <summary>Time a UI tick spends decoding into the signal history before leaving the rest for the next tick.</summary>
    private const double MaxHistoryMsPerTick = 4;

    private static readonly Brush[] PlotColors =
    [
        Frozen(0x1F, 0x77, 0xB4), Frozen(0xD6, 0x27, 0x28), Frozen(0x2C, 0xA0, 0x2C), Frozen(0xFF, 0x7F, 0x0E), Frozen(0x94, 0x67, 0xBD),
        Frozen(0x8C, 0x56, 0x4B), Frozen(0xE3, 0x77, 0xC2), Frozen(0x17, 0xBE, 0xCF), Frozen(0x7F, 0x7F, 0x7F), Frozen(0xBC, 0xBD, 0x22),
    ];

    private readonly IFileDialogs _dialogs;
    private readonly IBusAdapter[] _adapters;
    private readonly NetworkAdapter _network;
    private readonly FrameDispatcher _dispatcher = new();
    private readonly TraceBuffer _trace = new(1_000_000);
    private readonly MessageStatistics _stats = new();
    private readonly BitActivity _bits = new();
    private readonly BusLoadMeter _load = new();
    private readonly TrafficCounters _counters = new();
    private readonly BusHealthMonitor _health = new();
    private readonly Dictionary<IBusChannel, EventHandler<BusStatus>> _statusHandlers = [];
    private readonly Dictionary<MessageKey, MessageRow> _messageRows = [];
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _filterDelay;
    private readonly List<CanFrame> _scratch = new(MaxRowsPerTick);
    private readonly DbcSet _dbc = new();
    private readonly Dictionary<string, DbcDatabase> _dbcByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly SignalHistory _history;
    private readonly Dictionary<SignalSeries, SignalRow> _signalRows = [];
    private readonly List<CanFrame> _historyScratch = [];
    private readonly AppSettings _settings;
    private readonly CanOpenViewModel _canOpen;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private volatile string[] _bridges;
    private long _historySequence;
    private int _nextPlotColor;
    private bool _disposed;
    private Task? _connecting;
    private bool _readingLog;
    private bool _rebuilding;
    private int _rebuildGeneration;

    private LogRecorder? _recorder;
    private CancellationTokenSource? _replayCts;
    private OpenChannel? _replayTarget;

    // Channel numbers whose frames the trace, Per ID, Bits and Signals may still hold, open or closed since the last Clear.
    private readonly HashSet<int> _shownChannels = [];
    private FrameFilter _filter = FrameFilter.All;
    private bool _traceFromFile;
    private DateTimeOffset? _logStartTime;
    private bool _playbackFinishedShown;
    private long _readSequence;
    private long _statsVersion = -1;
    private long _timeBaseNs = HostClock.NowNs;
    private long _lastSecondNs = HostClock.NowNs;
    private long _rateWindowStartCount;
    private long _lastStatsRefreshNs;
    private string _loadText = string.Empty;
    private IReadOnlyDictionary<int, double> _lastLoad = new Dictionary<int, double>();
    private string _rateText = string.Empty;

    /// <param name="storeFolder">
    /// Where the settings, transmit list, panels and API token are kept; %APPDATA%\CANbusToolBox when null. Tests pass a folder of their own.
    /// </param>
    public MainViewModel(IFileDialogs dialogs, string? storeFolder = null)
    {
        _settings = AppSettings.Load(storeFolder is null ? null : Path.Combine(storeFolder, "settings.json"));
        _dialogs = dialogs;

        // The adapter lists devices on a worker thread: it gets a copy of the list, never the list the UI edits.
        _bridges = [.. _settings.NetworkBridges];
        _network = new NetworkAdapter(() => _bridges.Select(b => NetworkEndpoint.TryParse(b, out NetworkEndpoint? e, out _) ? e : null).OfType<NetworkEndpoint>().ToList());
        _adapters =
        [
            new VirtualAdapter(), new SlcanAdapter(), new GsUsbAdapter(), new PcanAdapter(), new KvaserAdapter(), new VectorAdapter(),
            new PlinAdapter(), _network, new LogPlaybackAdapter(),
        ];
        _dispatcher.AddSink(_trace);
        _dispatcher.AddSink(_stats);
        _dispatcher.AddSink(_bits);
        _dispatcher.AddSink(_load);
        _dispatcher.AddSink(_counters);
        _dispatcher.AddSink(_health);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => OnTick(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        _filterDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => ApplyFilter(), Dispatcher.CurrentDispatcher);
        ReplaySpeed = ReplaySpeeds[1];
        PlotWindow = PlotWindows[1];
        _history = new SignalHistory(_dbc);
        Panels = new Panels.PanelsViewModel(_history, _dbc, text => StatusText = text, storeFolder is null ? null : Path.Combine(storeFolder, "panels.json"));
        _dbc.Changed += (_, _) => OnDbcChanged();
        Recording = new RecordingViewModel(_settings.Recording, _dbc);
        // The tabs and the transmit list work on the active channel.
        Transmit = new TransmitViewModel(() => ActiveChannel?.Channel, text => StatusText = text, _dbc, storeFolder is null ? null : Path.Combine(storeFolder, "transmit.json"));
        Scripts = new ScriptsViewModel(() => ActiveChannel?.Channel, _dbc, _dispatcher, text => StatusText = text);
        Api = new Api.ApiViewModel(_settings.Integration, () => new AppBackend(this), _settings.Save, text => StatusText = text, storeFolder is null ? null : Path.Combine(storeFolder, "api-token"));
        Diagnostics = new DiagnosticsViewModel(() => ActiveChannel?.Channel, _dispatcher, text => StatusText = text, dialogs, path =>
        {
            _settings.DiagnosticFile = path;
            _settings.Save();
        });
        Health = new HealthViewModel(_health,
            () => SelectedDevice is { } d && _adapters.FirstOrDefault(a => a.Id == d.AdapterId) is { } a ? (a, d) : null,
            IsOpen, rate => SelectedNominalBitrate = rate, busy => IsBusy = busy, text => StatusText = text, dialogs);
        Calibration = new Calibration.CalibrationViewModel(() => ActiveChannel?.Channel, _dispatcher, text => StatusText = text, dialogs);
        _canOpen = new CanOpenViewModel(() => ActiveChannel?.Channel, _dispatcher, text => StatusText = text, dialogs);

        // Reverse engineering: the Bits tab, the DBC editor and the log comparison all end in "define a signal here".
        Bits = new BitsViewModel(_bits, _dbc, text => StatusText = text, (key, first, last, length) => _ = DefineSignalAsync(key, first, last, length));
        Compare = new CompareViewModel(dialogs, _dbc, text => StatusText = text, (key, first, last, length) => _ = DefineSignalAsync(key, first, last, length));
        DbcEditor = new DbcEditorViewModel(
            () => [.. _dbcByPath],
            ReplaceDbc,
            path => LoadDbcAsync(path),
            LatestPayload,
            dialogs,
            text => StatusText = text);

        // No disconnecting in the middle of a flash or another diagnostic job.
        Diagnostics.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DiagnosticsViewModel.IsBusy))
            {
                DisconnectCommand.NotifyCanExecuteChanged();
                DisconnectAllCommand.NotifyCanExecuteChanged();
            }
        };
    }

    /// <summary>The XCP/CCP tab: measurement and calibration with an A2L file.</summary>
    public Calibration.CalibrationViewModel Calibration { get; }

    /// <summary>The Panels tab: gauges, numbers, bars and XY plots of signals.</summary>
    public Panels.PanelsViewModel Panels { get; }

    /// <summary>The CANopen tab.</summary>
    public CanOpenViewModel CanOpen => _canOpen;

    /// <summary>The Bits tab: the sniffer and each identifier's bit heat map.</summary>
    public BitsViewModel Bits { get; }

    /// <summary>The DBC tab: editing and saving DBC files.</summary>
    public DbcEditorViewModel DbcEditor { get; }

    /// <summary>The Compare tab: two logs side by side.</summary>
    public CompareViewModel Compare { get; }

    /// <summary>The Recording tab: triggers and file splitting for ● Record.</summary>
    public RecordingViewModel Recording { get; }

    /// <summary>Asks the window to show a tab, by its x:Name.</summary>
    public event EventHandler<string>? TabRequested;

    /// <summary>The row selected in the Per ID list.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowBitsCommand), nameof(DefineSignalForRowCommand))]
    public partial MessageRow? SelectedMessageRow { get; set; }

    private bool HasDataRow() => SelectedMessageRow is { Key.Id: not uint.MaxValue };

    /// <summary>Shows the selected Per ID row in the Bits tab.</summary>
    [RelayCommand(CanExecute = nameof(HasDataRow))]
    private void ShowBits()
    {
        if (SelectedMessageRow is not { } row) return;
        Bits.Show(KeyOf(row.Key));
        TabRequested?.Invoke(this, "BitsTab");
    }

    /// <summary>Starts a signal for the selected Per ID row in the DBC tab (the first byte; change it there).</summary>
    [RelayCommand(CanExecute = nameof(HasDataRow))]
    private async Task DefineSignalForRowAsync()
    {
        if (SelectedMessageRow is not { } row) return;
        FrameIdKey key = KeyOf(row.Key);
        int length = _bits.Snapshot(key)?.Data.Length ?? 8;
        await DefineSignalAsync(key, 0, Math.Min(7, Math.Max(0, (length * 8) - 1)), length);
    }

    private static FrameIdKey KeyOf(MessageKey k) => new(k.Channel, k.Id, k.Extended, k.Format == FrameFormat.Lin);

    private async Task DefineSignalAsync(FrameIdKey key, int first, int last, int length)
    {
        if (await DbcEditor.DefineSignalAsync(key, first, last, length)) TabRequested?.Invoke(this, "DbcTab");
    }

    /// <summary>Puts an edited database in place of the one loaded from <paramref name="path"/>.</summary>
    private void ReplaceDbc(string path, DbcDatabase edited)
    {
        DbcDatabase old = _dbcByPath[path];
        _dbcByPath[path] = edited;
        _dbc.Replace(old, edited);
    }

    /// <summary>The newest payload of a CAN ID on any channel, for the DBC tab's layout.</summary>
    private byte[]? LatestPayload(uint id, bool extended) =>
        _bits.Snapshot().Where(s => !s.Key.Lin && s.Key.Id == id && s.Key.Extended == extended).MaxBy(s => s.LastFrameNs)?.Data;

    /// <summary>A socketcand or cannelloni URL typed in to add as a device.</summary>
    [ObservableProperty]
    public partial string BridgeText { get; set; } = "socketcand://192.168.1.10/can0";

    /// <summary>What the Send box accepts on the selected device.</summary>
    [ObservableProperty]
    public partial string SendHint { get; set; } = CanSendHint;

    private const string CanSendHint = "123#DEADBEEF · 1F334455#11 · 123#R · 123##1AABB (FD, 1 = BRS) · 00123#80:00:00000000#11 (XL)";
    private const string LinSendHint = "L10#0132 (master publishes) · L20#R (header: a slave answers) · L21#0102_c (classic checksum)";

    [RelayCommand]
    private async Task AddBridgeAsync()
    {
        if (!NetworkEndpoint.TryParse(BridgeText, out NetworkEndpoint? endpoint, out string? error))
        {
            StatusText = error ?? "Not a bridge URL.";
            return;
        }

        if (!_settings.NetworkBridges.Contains(endpoint.Url, StringComparer.OrdinalIgnoreCase))
        {
            _settings.NetworkBridges.Add(endpoint.Url);
            _bridges = [.. _settings.NetworkBridges];
            _settings.Save();
        }

        await RefreshDeviceListAsync();
        SelectedDevice = Devices.FirstOrDefault(d => d.AdapterId == NetworkAdapter.AdapterId && d.DeviceId == endpoint.Url) ?? SelectedDevice;
        StatusText = $"Added {endpoint.DisplayName}. The bitrate is set on the Linux side; the one chosen here only feeds the bus-load figure.";
    }

    private bool CanForgetBridge() => CanEditSettings && SelectedDevice is { AdapterId: NetworkAdapter.AdapterId } d && !IsOpen(d);

    [RelayCommand(CanExecute = nameof(CanForgetBridge))]
    private async Task ForgetBridgeAsync()
    {
        string url = SelectedDevice!.DeviceId;
        _settings.NetworkBridges.RemoveAll(b => string.Equals(b, url, StringComparison.OrdinalIgnoreCase));
        _bridges = [.. _settings.NetworkBridges];
        _settings.Save();
        await RefreshDeviceListAsync();
        StatusText = $"Removed {url} from the device list (a server still sending beacons shows up again).";
    }

    /// <summary>The Diagnostics tab.</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    public HealthViewModel Health { get; }

    /// <summary>The Scripts tab.</summary>
    public ScriptsViewModel Scripts { get; }

    /// <summary>The Integration tab: the HTTP, MCP and socketcand server.</summary>
    public Api.ApiViewModel Api { get; }

    /// <summary>The DBC files in use.</summary>
    public DbcSet Dbc => _dbc;

    /// <summary>Raised on every UI tick while not paused, so the plot can redraw.</summary>
    public event EventHandler? PlotDataChanged;

    /// <summary>Every decoded signal seen, for the Signals tab.</summary>
    public ObservableCollection<SignalRow> SignalRows { get; } = [];

    public IReadOnlyList<string> ExportScopes { get; } = [AllSignals, PlottedSignalsOnly];

    private const string AllSignals = "All signals";
    private const string PlottedSignalsOnly = "Plotted signals";

    /// <summary>Which signals an export writes.</summary>
    [ObservableProperty]
    public partial string ExportScope { get; set; } = AllSignals;

    /// <summary>CSV with a column per signal: repeat last values so every row is complete.</summary>
    [ObservableProperty]
    public partial bool ExportFillGaps { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportSignalsCommand), nameof(ExportSignalsFromLogCommand))]
    public partial bool IsExporting { get; set; }

    private bool CanExport() => !_dbc.IsEmpty && !IsExporting;

    /// <summary>Decodes every frame the trace holds (up to its million) and saves the signals.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportSignalsAsync()
    {
        var frames = new List<CanFrame>();
        _trace.CopySince(0, frames, out _, out _);
        if (frames.Count == 0)
        {
            StatusText = "Nothing to export: the trace is empty.";
            return;
        }

        if (_dialogs.PickSignalExport($"signals-{DateTime.Now:yyyyMMdd-HHmmss}") is not { } target) return;
        DateTimeOffset start = _traceFromFile
            ? _logStartTime ?? DateTimeOffset.Now
            : HostClock.OriginWallClock.AddTicks(_timeBaseNs / 100);
        await RunExportAsync(() => frames, target, _timeBaseNs, start, "the trace");
    }

    /// <summary>Decodes a log file straight to an export, however large, without loading it into the trace.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportSignalsFromLogAsync()
    {
        if (_dialogs.PickLogToOpen("Log to decode") is not { } source) return;
        if (_dialogs.PickSignalExport(Path.GetFileNameWithoutExtension(source) + "-signals") is not { } target) return;
        DateTimeOffset? start = null;
        try
        {
            start = await Task.Run(() =>
            {
                using ILogReader reader = LogFormats.OpenReader(source);
                using IEnumerator<CanFrame> e = reader.ReadFrames().GetEnumerator();
                e.MoveNext(); // some formats read their start time with the first records
                return reader.StartTime;
            });
        }
        catch (Exception ex)
        {
            StatusText = $"Cannot read {Path.GetFileName(source)}: {ex.Message}";
            return;
        }

        // Times from the start of the log, as Open log shows them.
        await RunExportAsync(() => LogFormats.ReadFrames(source), target, 0, start ?? DateTimeOffset.Now, Path.GetFileName(source));
    }

    private async Task RunExportAsync(Func<IEnumerable<CanFrame>> frames, SignalExportTarget target, long timeBaseNs, DateTimeOffset start, string what)
    {
        HashSet<(int, DbcSignal)>? plotted = ExportScope == PlottedSignalsOnly
            ? PlottedSignals.Select(r => (r.Series.Channel, r.Series.Signal)).ToHashSet()
            : null;
        if (plotted is { Count: 0 })
        {
            StatusText = "No signals are plotted: tick Plot for the signals to export, or export all signals.";
            return;
        }

        var options = new SignalExportOptions
        {
            Format = target.Format,
            Include = plotted is null ? null : (channel, signal) => plotted.Contains((channel, signal)),
            TimeBaseNs = timeBaseNs,
            StartTime = start,
            FillGaps = ExportFillGaps,
        };
        IsExporting = true;
        StatusText = $"Exporting signals from {what}…";
        try
        {
            DbcSet dbc = _dbc;
            SignalExportResult result = await Task.Run(() => SignalExporter.Export(frames, dbc, target.Path, options));
            StatusText = result.Signals == 0
                ? $"No signals the DBC files know were found in {what}; {Path.GetFileName(target.Path)} holds only the header."
                : $"Exported {result.Signals:N0} signals, {result.Rows:N0} {(target.Format == SignalExportFormat.CsvLong ? "values" : "rows")} from {result.FramesRead:N0} frames to {target.Path}";
        }
        catch (Exception ex)
        {
            StatusText = $"Export failed: {ex.Message}";
        }
        finally
        {
            IsExporting = false;
        }
    }

    /// <summary>The signals ticked for plotting, in lane order.</summary>
    public ObservableCollection<SignalRow> PlottedSignals { get; } = [];

    public IReadOnlyList<PlotWindowChoice> PlotWindows { get; } =
    [
        new("5 s", 5), new("10 s", 10), new("30 s", 30), new("1 min", 60), new("5 min", 300), new("All", 0),
    ];

    [ObservableProperty]
    public partial PlotWindowChoice PlotWindow { get; set; }

    /// <summary>Right edge of the plot (host clock); 0 follows the newest sample.</summary>
    [ObservableProperty]
    public partial long PlotEndNs { get; set; }

    /// <summary>Time shown as 0 s.</summary>
    [ObservableProperty]
    public partial long TimeBaseNs { get; set; }

    [ObservableProperty]
    public partial string DbcText { get; set; } = "No DBC";

    /// <summary>The transmit list at the bottom of the window.</summary>
    public TransmitViewModel Transmit { get; }

    /// <summary>Raised after new rows were added, so the view can scroll to the end.</summary>
    public event EventHandler? RowsAppended;

    public ObservableCollection<DeviceInfo> Devices { get; } = [];

    /// <summary>The buses open now, in the order they were opened.</summary>
    public ObservableCollection<OpenChannel> OpenChannels { get; } = [];

    /// <summary>
    /// The channel that Send, Replay, the transmit list, scripts, Diagnostics and CANopen use. Every open channel
    /// is shown, recorded and decoded; only this one is sent on.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(ReplayCommand), nameof(DisconnectCommand))]
    public partial OpenChannel? ActiveChannel { get; set; }

    /// <summary>More than one channel open.</summary>
    public bool HasSeveralChannels => OpenChannels.Count > 1;

    public string ConnectButtonText => IsConnected ? "Add channel" : "Connect";

    public ObservableCollection<int> NominalBitrates { get; } = [];

    public ObservableCollection<int> DataBitrates { get; } = [];

    public RangeObservableCollection<TraceRow> Rows { get; } = [];

    public ObservableCollection<MessageRow> MessageRows { get; } = [];

    public IReadOnlyList<SpeedChoice> ReplaySpeeds { get; } =
    [
        new("0.5×", 0.5), new("1×", 1), new("2×", 2), new("5×", 5), new("10×", 10), new("Max", 0),
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(ForgetBridgeCommand))]
    public partial DeviceInfo? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial int SelectedNominalBitrate { get; set; } = 500_000;

    [ObservableProperty]
    public partial int SelectedDataBitrate { get; set; } = 2_000_000;

    [ObservableProperty]
    public partial bool FdEnabled { get; set; }

    [ObservableProperty]
    public partial bool XlEnabled { get; set; }

    [ObservableProperty]
    public partial bool ListenOnly { get; set; }

    [ObservableProperty]
    public partial bool CanUseFd { get; set; }

    [ObservableProperty]
    public partial bool CanUseXl { get; set; }

    /// <summary>At least one channel is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectButtonText))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(DisconnectAllCommand), nameof(SendCommand), nameof(ReplayCommand), nameof(OpenLogCommand), nameof(ForgetBridgeCommand))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(DisconnectAllCommand), nameof(OpenLogCommand), nameof(ForgetBridgeCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>The device settings are for the next channel opened, so they stay editable while others are open.</summary>
    public bool CanEditSettings => !IsBusy;

    [ObservableProperty]
    public partial bool AutoScroll { get; set; } = true;

    [ObservableProperty]
    public partial bool Paused { get; set; }

    [ObservableProperty]
    public partial string SendText { get; set; } = "123#DEADBEEF";

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FilterError { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    public partial bool IsRecording { get; set; }

    public string RecordButtonText => IsRecording ? "■ Stop recording" : "● Record…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplayButtonText))]
    public partial bool IsReplaying { get; set; }

    public string ReplayButtonText => IsReplaying ? "■ Stop replay" : "Replay to bus…";

    [ObservableProperty]
    public partial SpeedChoice ReplaySpeed { get; set; }

    [ObservableProperty]
    public partial bool ReplayLoop { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Not connected";

    [ObservableProperty]
    public partial string BusStateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CountersText { get; set; } = string.Empty;

    public async Task InitializeAsync()
    {
        Scripts.Initialize();
        await RefreshDeviceListAsync();
        foreach (string path in _settings.DbcFiles.ToList())
        {
            if (File.Exists(path) || J1939Database.IsName(path)) await LoadDbcAsync(path, remember: false);
        }

        if (_settings.DiagnosticFile is { Length: > 0 } names && File.Exists(names)) Diagnostics.LoadDatabase(names, remember: false);
        await Api.StartIfEnabledAsync();
    }

    /// <summary>Adds the built-in J1939 parameter groups after the loaded files, so a J1939 DBC still wins.</summary>
    [RelayCommand]
    private Task LoadJ1939Async() => LoadDbcAsync(J1939Database.Name);

    [RelayCommand]
    private async Task LoadDbcFileAsync()
    {
        string? path = _dialogs.PickDbcToOpen();
        if (path is not null) await LoadDbcAsync(path);
    }

    /// <summary>
    /// Before changes made in the DBC tab are dropped: asks whether to save them first. False when the user cancels or
    /// saving failed, so nothing should be dropped.
    /// </summary>
    private bool MayDropDbcEdits(IReadOnlyList<string> paths)
    {
        var unsaved = paths.Where(DbcEditor.IsUnsaved).ToList();
        if (unsaved.Count == 0) return true;
        bool? save = _dialogs.AskToSaveDbcChanges([.. unsaved.Select(Path.GetFileName).OfType<string>()]);
        if (save is null) return false;
        return save == false || unsaved.All(DbcEditor.Save);
    }

    /// <summary>Loads a DBC file, or loads it again when it is already in use (after editing it, say).</summary>
    public async Task LoadDbcAsync(string path, bool remember = true)
    {
        if (!MayDropDbcEdits([path]))
        {
            StatusText = $"{Path.GetFileName(path)} was not loaded again: its changes are kept";
            return;
        }

        try
        {
            DbcDatabase db = await Task.Run(() => DatabaseFile.Load(path));
            // In the map before the set raises its change, so the DBC tab lists the file.
            _dbcByPath.TryGetValue(path, out DbcDatabase? old);
            _dbcByPath[path] = db;
            DbcEditor.OnFileReloaded(path);
            if (old is not null) _dbc.Replace(old, db);
            else _dbc.Add(db);
            if (remember && !_settings.DbcFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _settings.DbcFiles.Add(path);
                _settings.Save();
            }

            StatusText = $"Loaded {Path.GetFileName(path)}: {db.Messages.Count} messages"
                + (db.Format is DatabaseFormat.Arxml or DatabaseFormat.Kcd or DatabaseFormat.Sym ? " (decoding only; to edit it in the DBC tab, convert it: cantoolbox convert FILE new.dbc)" : string.Empty)
                + (db.Warnings.Count > 0 ? $"; {db.Warnings.Count} warnings, first: {db.Warnings[0]}" : string.Empty);
        }
        catch (Exception ex)
        {
            // Whatever the parser throws on a broken file (overflowing numbers, bad arguments …) is a file problem, not a crash.
            StatusText = $"Cannot load {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    private bool HasDbc() => !_dbc.IsEmpty;

    [RelayCommand(CanExecute = nameof(HasDbc))]
    private void UnloadDbc()
    {
        if (!MayDropDbcEdits([.. _dbcByPath.Keys]))
        {
            StatusText = "DBC files not unloaded: their changes are kept";
            return;
        }

        _dbcByPath.Clear();
        _dbc.Clear();
        _settings.DbcFiles.Clear();
        _settings.Save();
        StatusText = "DBC files unloaded";
    }

    private void OnDbcChanged()
    {
        Recording.Check(); // a signal trigger may now be known, or no longer
        _history.Forget();
        _historySequence = 0; // decode what the trace already holds
        _signalRows.Clear();
        SignalRows.Clear();
        PlottedSignals.Clear();
        _nextPlotColor = 0;
        int messages = _dbc.Databases.Sum(d => d.Messages.Count);
        DbcText = _dbc.IsEmpty ? "No DBC" : $"{string.Join(", ", _dbc.Databases.Select(d => d.FileName))} ({messages} messages)";
        UnloadDbcCommand.NotifyCanExecuteChanged();
        ExportSignalsCommand.NotifyCanExecuteChanged();
        ExportSignalsFromLogCommand.NotifyCanExecuteChanged();
        _ = RebuildRowsAsync();
        MessageRows.Clear();
        _messageRows.Clear();
        _statsVersion = -1;
        RefreshMessageRows();
        Transmit.OnDbcChanged();
        Bits.OnDbcChanged();
        Compare.OnDbcChanged();
        DbcEditor.OnDbcChanged();
    }

    private void OnPlotToggled(SignalRow row)
    {
        if (row.Plot)
        {
            row.PlotBrush = PlotColors[_nextPlotColor++ % PlotColors.Length];
            if (!PlottedSignals.Contains(row)) PlottedSignals.Add(row);
        }
        else
        {
            PlottedSignals.Remove(row);
        }

        PlotDataChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ClearPlot()
    {
        foreach (SignalRow row in PlottedSignals.ToList()) row.Plot = false;
    }

    [RelayCommand]
    private Task RefreshDevicesAsync() => RefreshDeviceListAsync();

    /// <summary>Lists the devices again. One listing at a time: a second request waits for the first and then runs.</summary>
    private async Task RefreshDeviceListAsync()
    {
        await _refreshGate.WaitAsync();
        try
        {
            if (_disposed) return;
            string? previous = SelectedDevice is { } d ? $"{d.AdapterId}/{d.DeviceId}" : null;
            var found = new List<DeviceInfo>();
            foreach (IBusAdapter adapter in _adapters.Where(a => a.IsAvailable))
            {
                try
                {
                    // Off the UI thread: WMI, SetupAPI and vendor drivers can take a moment to answer.
                    found.AddRange(await Task.Run(() => adapter.EnumerateAsync().AsTask()));
                }
                catch (Exception ex)
                {
                    StatusText = $"{adapter.DisplayName}: {ex.Message}";
                }
            }

            Devices.Clear();
            foreach (DeviceInfo device in found) Devices.Add(device);
            SelectedDevice = Devices.FirstOrDefault(d => $"{d.AdapterId}/{d.DeviceId}" == previous) ?? Devices.FirstOrDefault();
            if (_network.BeaconProblem is { } beacon) StatusText = beacon;
            string[] missing = _adapters.Where(a => !a.IsAvailable).Select(a => a.DisplayName).ToArray();
            AdapterNote = missing.Length == 0 ? string.Empty : $"No driver for: {string.Join(", ", missing)}";
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>Which vendor drivers are missing, so their devices cannot be listed.</summary>
    [ObservableProperty]
    public partial string AdapterNote { get; set; } = string.Empty;

    partial void OnSelectedDeviceChanged(DeviceInfo? value)
    {
        AdapterCapabilities caps = value?.Capabilities ?? new AdapterCapabilities();
        Refill(NominalBitrates, caps.FixedNominalBitrates ?? AnyNominalBitrates);
        Refill(DataBitrates, caps.FixedDataBitrates ?? AnyDataBitrates);
        if (caps.IsLin && SelectedNominalBitrate > 20_000) SelectedNominalBitrate = 19_200; // coming from a CAN device
        if (!NominalBitrates.Contains(SelectedNominalBitrate)) SelectedNominalBitrate = NominalBitrates.Contains(500_000) ? 500_000 : NominalBitrates.Contains(19_200) ? 19_200 : NominalBitrates.FirstOrDefault();
        if (!DataBitrates.Contains(SelectedDataBitrate)) SelectedDataBitrate = DataBitrates.Contains(2_000_000) ? 2_000_000 : DataBitrates.FirstOrDefault();
        CanUseFd = caps.SupportsFd;
        CanUseXl = caps.SupportsXl;
        if (ActiveChannel is null) UpdateSendHint(caps);
        if (!CanUseFd) FdEnabled = false;
        if (!CanUseXl) XlEnabled = false;
    }

    partial void OnActiveChannelChanged(OpenChannel? value)
    {
        UpdateSendHint(value?.Device.Capabilities ?? SelectedDevice?.Capabilities ?? new AdapterCapabilities());
        Transmit.OnChannelChanged();
    }

    /// <summary>The Send box follows the bus it sends on: LIN text for a LIN channel, CAN text otherwise.</summary>
    private void UpdateSendHint(AdapterCapabilities caps)
    {
        SendHint = caps.IsLin ? LinSendHint : CanSendHint;
        if (caps.IsLin && !SendText.StartsWith('L')) SendText = "L20#R";
        else if (!caps.IsLin && SendText.StartsWith('L')) SendText = "123#DEADBEEF";
    }

    private bool IsOpen(DeviceInfo device) =>
        OpenChannels.Any(o => o.Device.AdapterId == device.AdapterId && o.Device.DeviceId == device.DeviceId);

    private bool CanConnect() => !IsBusy && SelectedDevice is { } d && !IsOpen(d);

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        DeviceInfo device = SelectedDevice!;
        IBusAdapter adapter = _adapters.First(a => a.Id == device.AdapterId);

        // A log playback brings its own channel numbers, so it can't share the trace with live channels.
        if (adapter is LogPlaybackAdapter && IsConnected)
        {
            StatusText = "A log playback has to be the only channel: disconnect the others first.";
            return;
        }

        if (OpenChannels.Any(o => o.Channel is LogPlaybackChannel))
        {
            StatusText = "A log is playing as a channel: disconnect it before adding live channels.";
            return;
        }

        var options = new Dictionary<string, string>();
        if (adapter is LogPlaybackAdapter)
        {
            string? path = _dialogs.PickLogToOpen("Log file to play as a bus");
            if (path is null) return;
            options[LogPlaybackAdapter.FileOption] = path;
            options[LogPlaybackAdapter.SpeedOption] = ReplaySpeed.Speed.ToString(CultureInfo.InvariantCulture);
            options[LogPlaybackAdapter.LoopOption] = ReplayLoop ? "true" : "false";
        }

        var config = new BusConfig
        {
            Channel = OpenChannel.FreeNumber(OpenChannels, _shownChannels),
            NominalBitrate = SelectedNominalBitrate,
            FdEnabled = FdEnabled && CanUseFd,
            DataBitrate = SelectedDataBitrate,
            XlEnabled = XlEnabled && CanUseXl,
            ListenOnly = ListenOnly,
            AdapterOptions = options,
        };

        IsBusy = true;
        StatusText = $"Connecting to {device.DisplayName}…";
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connecting = connecting.Task;
        try
        {
            IBusChannel channel = await adapter.OpenAsync(device, config);
            if (_disposed)
            {
                // The window closed while the device was opening: close it again rather than leave it open.
                await DisposeQuietlyAsync(channel);
                return;
            }

            Adopt(channel, device, config, makeActive: true);
            StatusText = channel is LogPlaybackChannel playback
                ? $"Playing {Path.GetFileName(playback.Path)} at {ReplaySpeed.Label}{(ReplayLoop ? ", looping" : string.Empty)}"
                : $"{(OpenChannels.Count > 1 ? $"Channel {config.Channel}" : "Connected")}: {device.DisplayName}, {OpenChannel.Describe(config)}";
            if (channel is SlcanChannel { FirmwareVersion: { } version }) StatusText += $", firmware {version}";
            if (channel is VectorChannel { HasInitAccess: false }) StatusText += "; another application set this channel up, so its bitrate applies";
            if (adapter is NetworkAdapter) StatusText += "; the bitrate is whatever the Linux interface is set to";
            if (channel is PlinChannel plin) StatusText += plin.IsMaster ? ", LIN master" : ", LIN slave (listen only)";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not connect to {device.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            _connecting = null;
            connecting.TrySetResult();
        }
    }

    /// <summary>Takes a channel just opened into the trace, health, load and the channel list.</summary>
    private OpenChannel Adopt(IBusChannel channel, DeviceInfo device, BusConfig config, bool makeActive)
    {
        if (_traceFromFile) ClearAll(); // a loaded log has its own time base; live frames would not line up with it
        var open = new OpenChannel(channel, device, config);
        _shownChannels.Add(config.Channel);
        if (!IsConnected)
        {
            _timeBaseNs = HostClock.NowNs; // the first channel starts the clock; later ones share it
            _playbackFinishedShown = false;
        }

        _load.SetBitrates(config.Channel, config.NominalBitrate, config.FdEnabled ? config.DataBitrate : config.NominalBitrate);
        WatchHealth(channel, config);
        _dispatcher.Attach(channel);
        OpenChannels.Add(open);
        ChannelsChanged();
        if (makeActive)
        {
            ActiveChannel = open;
            _userDevices[Integration.DeviceCatalog.Spec(device)] = true; // the user opened it: API clients may open it too
        }
        else if (ActiveChannel is null)
        {
            ActiveChannel = open;
        }

        return open;
    }

    private static async Task DisposeQuietlyAsync(IBusChannel channel)
    {
        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Closing a device opened during shutdown", ex);
        }
    }

    // Not while a diagnostic job (a flash, say) is using the bus.
    private bool CanDisconnect() => ActiveChannel is not null && !IsBusy && !Diagnostics.IsBusy;

    /// <summary>Closes the active channel; another open one becomes active.</summary>
    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        OpenChannel closing = ActiveChannel!;
        IsBusy = true;
        try
        {
            await CloseChannelAsync(closing);
            StatusText = IsConnected ? $"Closed channel {closing}" : "Not connected";
        }
        catch (Exception ex)
        {
            StatusText = $"Error while disconnecting: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanDisconnectAll() => HasSeveralChannels && !IsBusy && !Diagnostics.IsBusy;

    [RelayCommand(CanExecute = nameof(CanDisconnectAll))]
    private async Task DisconnectAllAsync()
    {
        IsBusy = true;
        try
        {
            await CloseAllChannelsAsync();
            StatusText = "Not connected";
        }
        catch (Exception ex)
        {
            StatusText = $"Error while disconnecting: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Brings the connected state and the commands up to date after a channel opened or closed.</summary>
    private void ChannelsChanged()
    {
        _channelSnapshot = [.. OpenChannels];
        IsConnected = OpenChannels.Count > 0;
        OnPropertyChanged(nameof(HasSeveralChannels));
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectAllCommand.NotifyCanExecuteChanged();
        ForgetBridgeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Clear() => ClearAll();

    private bool HasActiveChannel() => ActiveChannel is not null;

    [RelayCommand(CanExecute = nameof(HasActiveChannel))]
    private async Task SendAsync()
    {
        if (ActiveChannel?.Channel is not { } channel) return;
        if (!CandumpText.TryParse(SendText, out CanFrame? frame, out string? error))
        {
            StatusText = $"Cannot send: {error}";
            return;
        }

        try
        {
            await channel.SendAsync(frame);
        }
        catch (Exception ex)
        {
            StatusText = $"Send failed: {ex.Message}";
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        // Wait for a pause in typing: rebuilding the trace can take a moment with a full buffer.
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    [RelayCommand]
    private void ApplyFilterNow() => ApplyFilter();

    /// <summary>Applies the filter now instead of after the typing delay.</summary>
    public void ApplyFilter()
    {
        _filterDelay.Stop();
        if (!FrameFilter.TryParse(FilterText, out FrameFilter? filter, out string? error))
        {
            FilterError = error ?? "Invalid filter";
            return;
        }

        FilterError = string.Empty;
        if (filter.Text == _filter.Text) return;
        _filter = filter;
        _ = RebuildRowsAsync();
        MessageRows.Clear();
        _messageRows.Clear();
        _statsVersion = -1;
        RefreshMessageRows();
    }

    [RelayCommand]
    private async Task RecordAsync()
    {
        if (_recorder is { } running)
        {
            _recorder = null;
            _dispatcher.RemoveSink(running);
            IsRecording = false;
            await running.DisposeAsync();
            Recording.Show(running);
            Recording.StateText = "Not recording.";
            IReadOnlyList<string> files = running.Files;
            string where = files.Count switch
            {
                0 => "no file (the start trigger never fired)",
                1 => files[0],
                _ => $"{files.Count} files, {Path.GetFileName(files[0])} to {Path.GetFileName(files[^1])}",
            };
            StatusText = running.Error is { } err
                ? $"Recording to {running.CurrentFile ?? running.Path} failed: {err.Message}"
                : $"Saved {running.Written:N0} frames to {where}{SkippedNote(running.Skipped)}{DroppedNote(running.Dropped)}";
            return;
        }

        if (!Recording.TryBuild(out RecordingOptions options, out string? optionsError))
        {
            StatusText = $"Cannot record: {optionsError}";
            TabRequested?.Invoke(this, "RecordTab");
            return;
        }

        string? path = _dialogs.PickLogToSave(options.MakesSeveralFiles ? "Record to (files are numbered _001, _002 …)" : "Record to", $"trace-{DateTime.Now:yyyyMMdd-HHmmss}.blf");
        if (path is null) return;
        Recording.Remember();
        _settings.Save();
        try
        {
            _recorder = LogRecorder.Start(path, options);
        }
        catch (Exception ex)
        {
            StatusText = $"Cannot record to {path}: {ex.Message}";
            return;
        }

        _dispatcher.AddSink(_recorder);
        IsRecording = true;
        Recording.Reset();
        Recording.Show(_recorder);
        string how = options.Describe();
        StatusText = options.Start is null ? $"Recording to {path}" : $"Waiting for the start trigger; recording to {path}";
        if (how.Length > 0) StatusText += $" ({how})";
    }

    private bool CanOpenLog() => !IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanOpenLog))]
    private async Task OpenLogAsync()
    {
        string? path = _dialogs.PickLogToOpen("Open a log");
        if (path is null) return;
        await LoadLogAsync(path);
    }

    /// <summary>Shows a log file in the trace and per-ID views, with times from the start of the log.</summary>
    public async Task LoadLogAsync(string path)
    {
        IsBusy = true;
        StatusText = $"Reading {path}…";

        // Before the reader starts: the UI tick must not show half-read frames against the old time base.
        ClearAll();
        _readingLog = true;
        _traceFromFile = true;
        _timeBaseNs = 0;
        try
        {
            int nominal = SelectedNominalBitrate > 0 ? SelectedNominalBitrate : 500_000;
            int data = FdEnabled ? SelectedDataBitrate : nominal;
            (long count, DateTimeOffset? start) = await Task.Run(() =>
            {
                using ILogReader reader = LogFormats.OpenReader(path);
                long n = 0;
                var seen = new HashSet<int>();
                foreach (CanFrame frame in reader.ReadFrames())
                {
                    _trace.Add(frame);
                    _stats.OnFrame(frame);
                    _bits.OnFrame(frame);
                    _counters.OnFrame(frame);
                    // A log does not say its bitrate: the load is worked out at the rate in the connect bar.
                    if (seen.Add(frame.Channel)) _health.SetBitrates(frame.Channel, frame.IsLin ? 19_200 : nominal, data);
                    _health.OnFrame(frame);
                    n++;
                }

                _health.Finish();

                return (n, reader.StartTime);
            });
            _logStartTime = start;

            _readingLog = false;
            _rateWindowStartCount = _trace.TotalCount;
            TimeBaseNs = _timeBaseNs;
            Task rebuilt = RebuildRowsAsync();
            _statsVersion = -1;
            RefreshMessageRows();
            RefreshSignalRows();
            await rebuilt;
            StatusText =$"{Path.GetFileName(path)}: {count:N0} frames ({LogFormats.ForPath(path).Name})"
                + (start is { } s ? $", recorded {s.LocalDateTime:G}" : string.Empty)
                + (count > _trace.Capacity ? $"; the trace shows the last {_trace.Capacity:N0}" : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = $"Cannot read {path}: {ex.Message}";
        }
        finally
        {
            if (_readingLog)
            {
                // Show what was read before the error.
                _readingLog = false;
                _ = RebuildRowsAsync();
                _statsVersion = -1;
            }

            IsBusy = false;
        }
    }

    private bool CanReplay() => ActiveChannel is { Config.ListenOnly: false };

    // Concurrent so the same button can stop a replay that is running.
    [RelayCommand(CanExecute = nameof(CanReplay), AllowConcurrentExecutions = true)]
    private async Task ReplayAsync()
    {
        if (_replayCts is { } running)
        {
            await running.CancelAsync();
            return;
        }

        if (ActiveChannel is not { } target) return;
        IBusChannel channel = target.Channel;
        BusConfig config = target.Config;
        string? path = _dialogs.PickLogToOpen("Log to send onto the bus");
        if (path is null) return;

        using var cts = new CancellationTokenSource();
        _replayCts = cts;
        _replayTarget = target;
        IsReplaying = true;
        long skipped = 0;
        StatusText = $"Replaying {Path.GetFileName(path)} at {ReplaySpeed.Label}{(ReplayLoop ? ", looping" : string.Empty)}";
        try
        {
            long emitted = await FrameReplayer.RunAsync(
                () => LogFormats.ReadFrames(path),
                async (frame, ct) =>
                {
                    if (!FrameReplayer.CanSendOn(config, channel.Device.Capabilities.IsLin, frame))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }

                    await channel.SendAsync(frame with { Channel = config.Channel, Direction = FrameDirection.Tx }, ct);
                },
                new ReplayOptions { Speed = ReplaySpeed.Speed, Loop = ReplayLoop },
                cts.Token);
            StatusText = $"Replay done: {emitted - skipped:N0} frames sent{ReplaySkippedNote(skipped)}";
        }
        catch (OperationCanceledException)
        {
            StatusText = $"Replay stopped{ReplaySkippedNote(skipped)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Replay failed: {ex.Message}";
        }
        finally
        {
            _replayCts = null;
            _replayTarget = null;
            IsReplaying = false;
        }
    }

    /// <summary>
    /// Shuts everything down: the recording is finished first (so the file is complete), then the bus is closed.
    /// Each step runs even when an earlier one failed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _filterDelay.Stop();
        await StepAsync("integration API", Api.ShutdownAsync);
        Step("transmit list", Transmit.Shutdown);
        Step("scripts", Scripts.Shutdown);
        Step("diagnostics", Diagnostics.Shutdown);
        Step("CANopen", _canOpen.Shutdown);
        if (_recorder is { } recorder)
        {
            _recorder = null;
            await StepAsync("recording", async () =>
            {
                _dispatcher.RemoveSink(recorder);
                await recorder.DisposeAsync();
            });
        }

        if (_connecting is { } connecting)
        {
            // A device still opening: let ConnectAsync finish and close it.
            await StepAsync("connecting", () => connecting.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        await StepAsync("closing the devices", CloseAllChannelsAsync);
        await StepAsync("frame dispatcher", () => _dispatcher.DisposeAsync().AsTask());
        Step("network adapter", _network.Dispose);
    }

    private static void Step(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            CrashLog.Write($"Shutting down ({what})", ex);
        }
    }

    private static async Task StepAsync(string what, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            CrashLog.Write($"Shutting down ({what})", ex);
        }
    }

    /// <summary>Starts collecting bus health for a channel just opened: its bitrates, and its status as it changes.</summary>
    private void WatchHealth(IBusChannel channel, BusConfig config)
    {
        int number = config.Channel;
        _health.SetBitrates(number, config.NominalBitrate, config.FdEnabled ? config.DataBitrate : config.NominalBitrate);

        _health.UpdateStatus(number, channel.Status);
        EventHandler<BusStatus> handler = (_, status) => _health.UpdateStatus(number, status);
        _statusHandlers[channel] = handler;
        channel.StatusChanged += handler;
    }

    private void UnwatchHealth(OpenChannel open)
    {
        if (_statusHandlers.Remove(open.Channel, out EventHandler<BusStatus>? handler)) open.Channel.StatusChanged -= handler;
        _health.EndChannel(open.Number);
    }

    /// <summary>Closes one channel. Frames it already delivered stay in the trace.</summary>
    private async Task CloseChannelAsync(OpenChannel open)
    {
        if (ReferenceEquals(_replayTarget, open) && _replayCts is { } replay) await replay.CancelAsync();
        // Chosen before the removal: removing the selected item makes the picker set ActiveChannel to null.
        bool wasActive = ReferenceEquals(ActiveChannel, open);
        if (wasActive) ActiveChannel = OpenChannels.LastOrDefault(o => !ReferenceEquals(o, open));
        OpenChannels.Remove(open);
        _load.RemoveChannel(open.Number);
        UnwatchHealth(open);
        if (wasActive && ActiveChannel is null) ActiveChannel = OpenChannels.LastOrDefault();
        ChannelsChanged();
        if (!IsConnected) _loadText = string.Empty;
        await _dispatcher.DetachAsync(open.Channel);
        await open.Channel.DisposeAsync();
    }

    /// <summary>Closes every channel; one that fails to close doesn't keep the others open.</summary>
    private async Task CloseAllChannelsAsync()
    {
        Exception? first = null;
        foreach (OpenChannel open in OpenChannels.Reverse().ToList())
        {
            try
            {
                await CloseChannelAsync(open);
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }

        if (first is not null) throw first;
    }

    private void ClearAll()
    {
        _shownChannels.Clear(); // nothing of a closed channel is left, so its number is free again
        _trace.Clear();
        _stats.Clear();
        _bits.Clear();
        Bits.Clear();
        _counters.Reset();
        _health.Reset();
        _history.Clear();
        _readSequence = _trace.TotalCount;
        _historySequence = _trace.TotalCount;
        _rateWindowStartCount = _trace.TotalCount;
        _statsVersion = -1;
        _traceFromFile = false;
        _rebuildGeneration++; // a rebuild still running would bring back the old rows
        _rebuilding = false;
        Rows.Clear();
        MessageRows.Clear();
        _messageRows.Clear();
    }

    /// <summary>
    /// Fills the trace grid again from the buffer, through the current filter. The rows are made on a worker
    /// thread and swapped in at once; until then the UI tick adds no rows. A newer rebuild or a Clear wins.
    /// </summary>
    private async Task RebuildRowsAsync()
    {
        int generation = ++_rebuildGeneration;
        _rebuilding = true;
        long timeBase = _timeBaseNs;
        FrameFilter filter = _filter;
        DbcSet dbc = _dbc;
        try
        {
            (List<TraceRow> rows, long next) = await Task.Run(() =>
            {
                var all = new List<CanFrame>();
                _trace.CopySince(0, all, out long nextSequence, out _);
                IEnumerable<CanFrame> matching = filter.IsEmpty ? all : all.Where(filter.Matches);
                return (matching.TakeLast(MaxRows).Select(f => new TraceRow(f, timeBase, dbc.Find(f))).ToList(), nextSequence);
            });
            if (generation != _rebuildGeneration) return;
            _readSequence = next;
            Rows.ReplaceAll(rows);
            RowsAppended?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (generation == _rebuildGeneration) StatusText = $"Could not fill the trace: {ex.Message}";
        }
        finally
        {
            if (generation == _rebuildGeneration) _rebuilding = false;
        }
    }

    private void OnTick()
    {
        long now = HostClock.NowNs;
        if (!_readingLog) FeedHistory();
        Scripts.Refresh();
        Api.Refresh();
        Diagnostics.Refresh();
        _canOpen.Refresh();
        Calibration.Refresh();
        if (!Paused && !_readingLog)
        {
            if (!_rebuilding) AppendNewRows();
            if (now - _lastStatsRefreshNs >= 250_000_000)
            {
                _lastStatsRefreshNs = now;
                RefreshMessageRows();
                RefreshSignalRows();
                Transmit.Refresh();
                Bits.Refresh(_timeBaseNs);
                DbcEditor.Refresh();
            }

            TimeBaseNs = _timeBaseNs;
            PlotEndNs = IsConnected && !OpenChannels.All(o => o.Channel is LogPlaybackChannel { Finished: true }) ? now : 0;
            if (PlottedSignals.Count > 0) PlotDataChanged?.Invoke(this, EventArgs.Empty);
            Panels.Refresh();
        }

        if (OpenChannels.Select(o => o.Channel).OfType<LogPlaybackChannel>().FirstOrDefault(p => p.Finished) is { } playback && !_playbackFinishedShown)
        {
            _playbackFinishedShown = true;
            StatusText = playback.PlaybackError is { } err
                ? $"Playback of {Path.GetFileName(playback.Path)} failed: {err.Message}"
                : $"Playback of {Path.GetFileName(playback.Path)} finished";
        }

        if (now - _lastSecondNs >= 1_000_000_000)
        {
            long total = _trace.TotalCount;
            double rate = (total - _rateWindowStartCount) / ((now - _lastSecondNs) / 1e9);
            _lastSecondNs = now;
            _rateWindowStartCount = total;
            _rateText = string.Create(CultureInfo.InvariantCulture, $"{rate:N0}/s");
            IReadOnlyDictionary<int, double> load = _load.TakeLoad(now);
            _lastLoad = load;
            _loadText = LoadText(load);
            UpdateCounters();
            if (!_traceFromFile) _health.Tick(now);
            Health.Refresh(_timeBaseNs);
        }
    }

    private void AppendNewRows()
    {
        if (_trace.TotalCount - _readSequence > MaxRows)
        {
            // Far behind, such as after a long pause: catching up in slices would only add rows to trim again.
            _ = RebuildRowsAsync();
            return;
        }

        _scratch.Clear();
        _trace.CopySince(_readSequence, _scratch, out _readSequence, out _, MaxRowsPerTick);
        if (_scratch.Count == 0) return;

        long timeBase = _timeBaseNs;
        FrameFilter filter = _filter;
        List<TraceRow> rows = filter.IsEmpty
            ? _scratch.ConvertAll(f => new TraceRow(f, timeBase, _dbc.Find(f)))
            : _scratch.Where(filter.Matches).Select(f => new TraceRow(f, timeBase, _dbc.Find(f))).ToList();
        if (rows.Count == 0) return;
        if (Rows.Count + rows.Count > MaxRows)
        {
            Rows.RemoveFirst(Math.Max(TrimRows, Rows.Count + rows.Count - MaxRows));
        }

        Rows.AddRange(rows);
        RowsAppended?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Brings the per-ID list up to date, adding new IDs in order and updating the rest in place.</summary>
    private void RefreshMessageRows()
    {
        long version = _stats.Version;
        if (version == _statsVersion) return;
        _statsVersion = version;

        long timeBase = _timeBaseNs;
        foreach (MessageStats s in _stats.Snapshot())
        {
            if (!_messageRows.TryGetValue(s.Key, out MessageRow? row))
            {
                if (!_filter.Matches(s.LastFrame)) continue;
                row = new MessageRow(s.Key, s.LastFrame);
                _messageRows.Add(s.Key, row);
                int at = 0;
                while (at < MessageRows.Count && MessageRow.Compare(MessageRows[at].Key, s.Key) < 0) at++;
                MessageRows.Insert(at, row);
            }

            long before = row.Count;
            row.Update(s, timeBase);
            if (row.Count != before && _dbc.Find(s.LastFrame) is { } message)
            {
                row.Name = message.Name;
                row.Signals = TraceRow.Decode(message, s.LastFrame);
            }
        }
    }

    /// <summary>Decodes what the trace received since last time into the signal history.</summary>
    private void FeedHistory()
    {
        if (_dbc.IsEmpty)
        {
            _historySequence = _trace.TotalCount;
            return;
        }

        // In slices while the tick has time left: after loading a DBC the whole trace is decoded, over several ticks.
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        do
        {
            _historyScratch.Clear();
            _trace.CopySince(_historySequence, _historyScratch, out _historySequence, out _, HistorySliceFrames);
            foreach (CanFrame frame in _historyScratch) _history.OnFrame(frame);
        }
        while (_historyScratch.Count == HistorySliceFrames
            && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds < MaxHistoryMsPerTick);
    }

    private void RefreshSignalRows()
    {
        long timeBase = _timeBaseNs;
        foreach (SignalSeries series in _history.All())
        {
            if (!_signalRows.TryGetValue(series, out SignalRow? row))
            {
                row = new SignalRow(series, OnPlotToggled);
                _signalRows.Add(series, row);
                int at = 0;
                while (at < SignalRows.Count && SignalRow.Compare(SignalRows[at], row) < 0) at++;
                SignalRows.Insert(at, row);
            }

            row.Update(timeBase);
        }
    }

    private void UpdateCounters()
    {
        string counters = string.Create(CultureInfo.InvariantCulture,
            $"Rx {_counters.Rx:N0}   Tx {_counters.Tx:N0}   Errors {_counters.Errors:N0}   {_rateText}{_loadText}");
        if (OpenChannels.Count == 1)
        {
            BusStatus st = OpenChannels[0].Channel.Status;
            BusStateText = $"Bus: {st.State}";
            counters += StatusNotes(st);
        }
        else if (OpenChannels.Count > 1)
        {
            // Per channel: "Bus 1: ErrorActive · 2: BusOff", and each channel's error counters after the totals.
            BusStateText = "Bus " + string.Join(" · ", OpenChannels.Select(o => $"{o.Number}: {o.Channel.Status.State}"));
            foreach (OpenChannel o in OpenChannels)
            {
                string notes = StatusNotes(o.Channel.Status);
                if (notes.Length > 0) counters += $"   [{o.Number}]{notes}";
            }
        }
        else
        {
            BusStateText = string.Empty;
        }

        if (_recorder is { } r)
        {
            string file = Path.GetFileName(r.CurrentFile ?? r.Path);
            counters += r.State switch
            {
                RecorderState.Waiting => "   ● REC armed, waiting for trigger",
                RecorderState.Stopped => string.Create(CultureInfo.InvariantCulture, $"   ● REC stopped by trigger, {r.Written:N0} written"),
                _ => string.Create(CultureInfo.InvariantCulture, $"   ● REC {file} {r.Written:N0}"),
            };
            Recording.Show(r);
            if (r.Dropped > 0) counters += $" (dropped {r.Dropped:N0})";
            if (r.Error is { } err) counters += $" FAILED: {err.Message}";
        }

        CountersText = counters;
    }

    private static string StatusNotes(BusStatus st)
    {
        string notes = string.Empty;
        if (st.TransmitErrorCounter is int tec) notes += $"   TEC {tec} REC {st.ReceiveErrorCounter}";
        if (st.DroppedFrames > 0) notes += $"   Dropped: {st.DroppedFrames:N0}";
        if (st.AdapterErrors > 0) notes += $"   Adapter errors: {st.AdapterErrors:N0}";
        return notes;
    }

    /// <summary>"Load 4.1%" for one channel, "Load 1: 4.1% · 2: 0.3%" for several.</summary>
    private string LoadText(IReadOnlyDictionary<int, double> loads)
    {
        var shown = OpenChannels.Where(o => loads.ContainsKey(o.Number)).ToList();
        if (shown.Count == 0) return string.Empty;
        if (shown.Count == 1 && OpenChannels.Count == 1) return string.Create(CultureInfo.InvariantCulture, $"   Load {loads[shown[0].Number] * 100:0.0}%");
        return "   Load " + string.Join(" · ", shown.Select(o => string.Create(CultureInfo.InvariantCulture, $"{o.Number}: {loads[o.Number] * 100:0.0}%")));
    }

    private static string SkippedNote(long skipped) =>
        skipped > 0 ? $" ({skipped:N0} frames this format cannot hold were left out)" : string.Empty;

    private static string ReplaySkippedNote(long skipped) =>
        skipped > 0 ? $" ({skipped:N0} error, FD, XL or LIN frames this bus cannot send were left out)" : string.Empty;

    private static string DroppedNote(long dropped) =>
        dropped > 0 ? $"; {dropped:N0} lost because the disk could not keep up" : string.Empty;


    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void Refill(ObservableCollection<int> target, IEnumerable<int> values)
    {
        target.Clear();
        foreach (int v in values) target.Add(v);
    }
}
