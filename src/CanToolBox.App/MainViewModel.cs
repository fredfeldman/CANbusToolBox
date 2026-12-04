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
using CanToolBox.App.CanOpen;
using CanToolBox.App.Diagnostics;
using CanToolBox.App.Monitor;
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

    /// <summary>Frames decoded into the signal history per UI tick at most.</summary>
    private const int MaxHistoryFramesPerTick = 50_000;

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
    private readonly BusLoadMeter _load = new();
    private readonly TrafficCounters _counters = new();
    private readonly Dictionary<MessageKey, MessageRow> _messageRows = [];
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _filterDelay;
    private readonly List<CanFrame> _scratch = new(MaxRowsPerTick);
    private readonly DbcSet _dbc = new();
    private readonly Dictionary<string, DbcDatabase> _dbcByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly SignalHistory _history;
    private readonly Dictionary<DbcSignal, SignalRow> _signalRows = [];
    private readonly List<CanFrame> _historyScratch = [];
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly CanOpenViewModel _canOpen;
    private long _historySequence;
    private int _nextPlotColor;

    private IBusChannel? _channel;
    private BusConfig? _config;
    private LogRecorder? _recorder;
    private CancellationTokenSource? _replayCts;
    private FrameFilter _filter = FrameFilter.All;
    private bool _traceFromFile;
    private bool _playbackFinishedShown;
    private long _readSequence;
    private long _statsVersion = -1;
    private long _timeBaseNs = HostClock.NowNs;
    private long _lastSecondNs = HostClock.NowNs;
    private long _rateWindowStartCount;
    private long _lastStatsRefreshNs;
    private string _loadText = string.Empty;
    private string _rateText = string.Empty;

    public MainViewModel(IFileDialogs dialogs)
    {
        _dialogs = dialogs;
        _network = new NetworkAdapter(() => _settings.NetworkBridges.Select(b => NetworkEndpoint.TryParse(b, out NetworkEndpoint? e, out _) ? e : null).OfType<NetworkEndpoint>().ToList());
        _adapters =
        [
            new VirtualAdapter(), new SlcanAdapter(), new GsUsbAdapter(), new PcanAdapter(), new KvaserAdapter(), new VectorAdapter(),
            new PlinAdapter(), _network, new LogPlaybackAdapter(),
        ];
        _dispatcher.AddSink(_trace);
        _dispatcher.AddSink(_stats);
        _dispatcher.AddSink(_load);
        _dispatcher.AddSink(_counters);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => OnTick(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        _filterDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => ApplyFilter(), Dispatcher.CurrentDispatcher);
        ReplaySpeed = ReplaySpeeds[1];
        PlotWindow = PlotWindows[1];
        _history = new SignalHistory(_dbc);
        _dbc.Changed += (_, _) => OnDbcChanged();
        Transmit = new TransmitViewModel(() => _channel, text => StatusText = text, _dbc);
        Scripts = new ScriptsViewModel(() => _channel, _dbc, _dispatcher, text => StatusText = text);
        Diagnostics = new DiagnosticsViewModel(() => _channel, _dispatcher, text => StatusText = text, dialogs);
        _canOpen = new CanOpenViewModel(() => _channel, _dispatcher, text => StatusText = text, dialogs);
    }

    /// <summary>The CANopen tab.</summary>
    public CanOpenViewModel CanOpen => _canOpen;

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
            _settings.Save();
        }

        await RefreshDevicesAsync();
        SelectedDevice = Devices.FirstOrDefault(d => d.AdapterId == NetworkAdapter.AdapterId && d.DeviceId == endpoint.Url) ?? SelectedDevice;
        StatusText = $"Added {endpoint.DisplayName}. The bitrate is set on the Linux side; the one chosen here only feeds the bus-load figure.";
    }

    private bool CanForgetBridge() => CanEditSettings && SelectedDevice?.AdapterId == NetworkAdapter.AdapterId;

    [RelayCommand(CanExecute = nameof(CanForgetBridge))]
    private async Task ForgetBridgeAsync()
    {
        string url = SelectedDevice!.DeviceId;
        _settings.NetworkBridges.RemoveAll(b => string.Equals(b, url, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        await RefreshDevicesAsync();
        StatusText = $"Removed {url} from the device list (a server still sending beacons shows up again).";
    }

    /// <summary>The Diagnostics tab.</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>The Scripts tab.</summary>
    public ScriptsViewModel Scripts { get; }

    /// <summary>The DBC files in use.</summary>
    public DbcSet Dbc => _dbc;

    /// <summary>Raised on every UI tick while not paused, so the plot can redraw.</summary>
    public event EventHandler? PlotDataChanged;

    /// <summary>Every decoded signal seen, for the Signals tab.</summary>
    public ObservableCollection<SignalRow> SignalRows { get; } = [];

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(SendCommand), nameof(ReplayCommand), nameof(OpenLogCommand))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(OpenLogCommand))]
    public partial bool IsBusy { get; set; }

    public bool CanEditSettings => !IsConnected && !IsBusy;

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
        await RefreshDevicesAsync();
        foreach (string path in _settings.DbcFiles.ToList())
        {
            if (File.Exists(path)) await LoadDbcAsync(path, remember: false);
        }
    }

    [RelayCommand]
    private async Task LoadDbcFileAsync()
    {
        string? path = _dialogs.PickDbcToOpen();
        if (path is not null) await LoadDbcAsync(path);
    }

    /// <summary>Loads a DBC file, or loads it again when it is already in use (after editing it, say).</summary>
    public async Task LoadDbcAsync(string path, bool remember = true)
    {
        try
        {
            DbcDatabase db = await Task.Run(() => Path.GetExtension(path).Equals(".ldf", StringComparison.OrdinalIgnoreCase) ? LdfParser.Load(path) : DbcParser.Load(path));
            if (_dbcByPath.TryGetValue(path, out DbcDatabase? old)) _dbc.Replace(old, db);
            else _dbc.Add(db);
            _dbcByPath[path] = db;
            if (remember && !_settings.DbcFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _settings.DbcFiles.Add(path);
                _settings.Save();
            }

            StatusText = $"Loaded {Path.GetFileName(path)}: {db.Messages.Count} messages"
                + (db.Warnings.Count > 0 ? $"; {db.Warnings.Count} lines skipped, first: {db.Warnings[0]}" : string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbcParseException or FormatException)
        {
            StatusText = $"Cannot load {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    private bool HasDbc() => !_dbc.IsEmpty;

    [RelayCommand(CanExecute = nameof(HasDbc))]
    private void UnloadDbc()
    {
        _dbcByPath.Clear();
        _dbc.Clear();
        _settings.DbcFiles.Clear();
        _settings.Save();
        StatusText = "DBC files unloaded";
    }

    private void OnDbcChanged()
    {
        _history.Forget();
        _historySequence = 0; // decode what the trace already holds
        _signalRows.Clear();
        SignalRows.Clear();
        PlottedSignals.Clear();
        _nextPlotColor = 0;
        int messages = _dbc.Databases.Sum(d => d.Messages.Count);
        DbcText = _dbc.IsEmpty ? "No DBC" : $"{string.Join(", ", _dbc.Databases.Select(d => d.FileName))} ({messages} messages)";
        UnloadDbcCommand.NotifyCanExecuteChanged();
        RebuildRows();
        MessageRows.Clear();
        _messageRows.Clear();
        _statsVersion = -1;
        RefreshMessageRows();
        Transmit.OnDbcChanged();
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
    private async Task RefreshDevicesAsync()
    {
        string? previous = SelectedDevice is { } d ? $"{d.AdapterId}/{d.DeviceId}" : null;
        Devices.Clear();
        foreach (IBusAdapter adapter in _adapters.Where(a => a.IsAvailable))
        {
            try
            {
                // Off the UI thread: WMI, SetupAPI and vendor drivers can take a moment to answer.
                foreach (DeviceInfo device in await Task.Run(() => adapter.EnumerateAsync().AsTask()))
                {
                    Devices.Add(device);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"{adapter.DisplayName}: {ex.Message}";
            }
        }

        SelectedDevice = Devices.FirstOrDefault(d => $"{d.AdapterId}/{d.DeviceId}" == previous) ?? Devices.FirstOrDefault();
        if (_network.BeaconProblem is { } beacon) StatusText = beacon;
        string[] missing = _adapters.Where(a => !a.IsAvailable).Select(a => a.DisplayName).ToArray();
        AdapterNote = missing.Length == 0 ? string.Empty : $"No driver for: {string.Join(", ", missing)}";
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
        SendHint = caps.IsLin ? LinSendHint : CanSendHint;
        if (caps.IsLin && !SendText.StartsWith('L')) SendText = "L20#R";
        else if (!caps.IsLin && SendText.StartsWith('L')) SendText = "123#DEADBEEF";
        if (!CanUseFd) FdEnabled = false;
        if (!CanUseXl) XlEnabled = false;
    }

    private bool CanConnect() => !IsConnected && !IsBusy && SelectedDevice is not null;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        DeviceInfo device = SelectedDevice!;
        IBusAdapter adapter = _adapters.First(a => a.Id == device.AdapterId);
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
            Channel = 1,
            NominalBitrate = SelectedNominalBitrate,
            FdEnabled = FdEnabled && CanUseFd,
            DataBitrate = SelectedDataBitrate,
            XlEnabled = XlEnabled && CanUseXl,
            ListenOnly = ListenOnly,
            AdapterOptions = options,
        };

        IsBusy = true;
        StatusText = $"Connecting to {device.DisplayName}…";
        try
        {
            IBusChannel channel = await adapter.OpenAsync(device, config);
            if (_traceFromFile) ClearAll(); // a loaded log has its own time base; live frames would not line up with it
            _channel = channel;
            _config = config;
            _timeBaseNs = HostClock.NowNs;
            _playbackFinishedShown = false;
            _load.SetBitrates(config.Channel, config.NominalBitrate, config.FdEnabled ? config.DataBitrate : config.NominalBitrate);
            _dispatcher.Attach(channel);
            IsConnected = true;
            StatusText = channel is LogPlaybackChannel playback
                ? $"Playing {Path.GetFileName(playback.Path)} at {ReplaySpeed.Label}{(ReplayLoop ? ", looping" : string.Empty)}"
                : $"Connected: {device.DisplayName}, {Describe(config)}";
            if (channel is SlcanChannel { FirmwareVersion: { } version }) StatusText += $", firmware {version}";
            if (channel is VectorChannel { HasInitAccess: false }) StatusText += "; another application set this channel up, so its bitrate applies";
            if (adapter is NetworkAdapter) StatusText += "; the bitrate is whatever the Linux interface is set to";
            if (channel is PlinChannel plin) StatusText += plin.IsMaster ? ", LIN master" : ", LIN slave (listen only)";
            Transmit.OnChannelChanged();
        }
        catch (Exception ex)
        {
            StatusText = $"Could not connect to {device.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanDisconnect() => IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        IsBusy = true;
        try
        {
            await CloseChannelAsync();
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

    [RelayCommand]
    private void Clear() => ClearAll();

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task SendAsync()
    {
        if (_channel is null) return;
        if (!CandumpText.TryParse(SendText, out CanFrame? frame, out string? error))
        {
            StatusText = $"Cannot send: {error}";
            return;
        }

        try
        {
            await _channel.SendAsync(frame);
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
        RebuildRows();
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
            StatusText = running.Error is { } err
                ? $"Recording to {running.Path} failed: {err.Message}"
                : $"Saved {running.Written:N0} frames to {running.Path}{SkippedNote(running.Skipped)}{DroppedNote(running.Dropped)}";
            return;
        }

        string? path = _dialogs.PickLogToSave("Record to", $"trace-{DateTime.Now:yyyyMMdd-HHmmss}.blf");
        if (path is null) return;
        try
        {
            _recorder = LogRecorder.Start(path);
        }
        catch (Exception ex)
        {
            StatusText = $"Cannot record to {path}: {ex.Message}";
            return;
        }

        _dispatcher.AddSink(_recorder);
        IsRecording = true;
        StatusText = $"Recording to {path}";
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
        try
        {
            ClearAll();
            (long count, DateTimeOffset? start) = await Task.Run(() =>
            {
                using ILogReader reader = LogFormats.OpenReader(path);
                long n = 0;
                foreach (CanFrame frame in reader.ReadFrames())
                {
                    _trace.Add(frame);
                    _stats.OnFrame(frame);
                    _counters.OnFrame(frame);
                    n++;
                }

                return (n, reader.StartTime);
            });

            _traceFromFile = true;
            _timeBaseNs = 0;
            RebuildRows();
            _statsVersion = -1;
            RefreshMessageRows();
            StatusText = $"{Path.GetFileName(path)}: {count:N0} frames ({LogFormats.ForPath(path).Name})"
                + (start is { } s ? $", recorded {s.LocalDateTime:G}" : string.Empty)
                + (count > _trace.Capacity ? $"; the trace shows the last {_trace.Capacity:N0}" : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = $"Cannot read {path}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanReplay() => IsConnected && _config is { ListenOnly: false };

    // Concurrent so the same button can stop a replay that is running.
    [RelayCommand(CanExecute = nameof(CanReplay), AllowConcurrentExecutions = true)]
    private async Task ReplayAsync()
    {
        if (_replayCts is { } running)
        {
            await running.CancelAsync();
            return;
        }

        if (_channel is not { } channel || _config is not { } config) return;
        string? path = _dialogs.PickLogToOpen("Log to send onto the bus");
        if (path is null) return;

        using var cts = new CancellationTokenSource();
        _replayCts = cts;
        IsReplaying = true;
        long skipped = 0;
        StatusText = $"Replaying {Path.GetFileName(path)} at {ReplaySpeed.Label}{(ReplayLoop ? ", looping" : string.Empty)}";
        try
        {
            long emitted = await FrameReplayer.RunAsync(
                () => LogFormats.ReadFrames(path),
                async (frame, ct) =>
                {
                    if (!CanSendOn(config, channel.Device.Capabilities.IsLin, frame))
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
            IsReplaying = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        _filterDelay.Stop();
        Transmit.Shutdown();
        Scripts.Shutdown();
        Diagnostics.Shutdown();
        _canOpen.Shutdown();
        await CloseChannelAsync();
        if (_recorder is { } recorder)
        {
            _recorder = null;
            _dispatcher.RemoveSink(recorder);
            await recorder.DisposeAsync();
        }

        await _dispatcher.DisposeAsync();
        _network.Dispose();
    }

    private async Task CloseChannelAsync()
    {
        if (_replayCts is { } replay) await replay.CancelAsync();
        IBusChannel? channel = _channel;
        _channel = null;
        if (_config is { } config) _load.RemoveChannel(config.Channel);
        _config = null;
        IsConnected = false;
        _loadText = string.Empty;
        Transmit.OnChannelChanged();
        if (channel is null) return;
        await _dispatcher.DetachAsync(channel);
        await channel.DisposeAsync();
    }

    private void ClearAll()
    {
        _trace.Clear();
        _stats.Clear();
        _counters.Reset();
        _history.Clear();
        _readSequence = _trace.TotalCount;
        _historySequence = _trace.TotalCount;
        _rateWindowStartCount = _trace.TotalCount;
        _statsVersion = -1;
        _traceFromFile = false;
        Rows.Clear();
        MessageRows.Clear();
        _messageRows.Clear();
    }

    /// <summary>Fills the trace grid again from the buffer, through the current filter.</summary>
    private void RebuildRows()
    {
        var all = new List<CanFrame>();
        _trace.CopySince(0, all, out _readSequence, out _);
        long timeBase = _timeBaseNs;
        FrameFilter filter = _filter;
        List<TraceRow> rows = all.Where(filter.Matches).TakeLast(MaxRows).Select(f => new TraceRow(f, timeBase, _dbc.Find(f))).ToList();
        Rows.Clear();
        Rows.AddRange(rows);
        RowsAppended?.Invoke(this, EventArgs.Empty);
    }

    private void OnTick()
    {
        long now = HostClock.NowNs;
        FeedHistory();
        Scripts.Refresh();
        Diagnostics.Refresh();
        _canOpen.Refresh();
        if (!Paused)
        {
            AppendNewRows();
            if (now - _lastStatsRefreshNs >= 250_000_000)
            {
                _lastStatsRefreshNs = now;
                RefreshMessageRows();
                RefreshSignalRows();
                Transmit.Refresh();
            }

            TimeBaseNs = _timeBaseNs;
            PlotEndNs = IsConnected && _channel is not LogPlaybackChannel { Finished: true } ? now : 0;
            if (PlottedSignals.Count > 0) PlotDataChanged?.Invoke(this, EventArgs.Empty);
        }

        if (_channel is LogPlaybackChannel { Finished: true } playback && !_playbackFinishedShown)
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
            _loadText = _config is { } config && _load.TakeLoad(now).TryGetValue(config.Channel, out double load)
                ? string.Create(CultureInfo.InvariantCulture, $"   Load {load * 100:0.0}%")
                : string.Empty;
            UpdateCounters();
        }
    }

    private void AppendNewRows()
    {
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

        _historyScratch.Clear();
        _trace.CopySince(_historySequence, _historyScratch, out _historySequence, out _, MaxHistoryFramesPerTick);
        foreach (CanFrame frame in _historyScratch) _history.OnFrame(frame);
    }

    private void RefreshSignalRows()
    {
        long timeBase = _timeBaseNs;
        foreach (SignalSeries series in _history.All())
        {
            if (!_signalRows.TryGetValue(series.Signal, out SignalRow? row))
            {
                row = new SignalRow(series, OnPlotToggled);
                _signalRows.Add(series.Signal, row);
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
        if (_channel?.Status is { } st)
        {
            BusStateText = $"Bus: {st.State}";
            if (st.TransmitErrorCounter is int tec) counters += $"   TEC {tec} REC {st.ReceiveErrorCounter}";
            if (st.DroppedFrames > 0) counters += $"   Dropped: {st.DroppedFrames:N0}";
            if (st.AdapterErrors > 0) counters += $"   Adapter errors: {st.AdapterErrors:N0}";
        }
        else
        {
            BusStateText = string.Empty;
        }

        if (_recorder is { } r)
        {
            counters += string.Create(CultureInfo.InvariantCulture, $"   ● REC {Path.GetFileName(r.Path)} {r.Recorded:N0}");
            if (r.Dropped > 0) counters += $" (dropped {r.Dropped:N0})";
            if (r.Error is { } err) counters += $" FAILED: {err.Message}";
        }

        CountersText = counters;
    }

    private static bool CanSendOn(BusConfig config, bool lin, CanFrame frame) =>
        !frame.IsError
        && frame.IsLin == lin
        && (frame.Format != FrameFormat.Fd || config.FdEnabled)
        && (frame.Format != FrameFormat.Xl || config.XlEnabled);

    private static string SkippedNote(long skipped) =>
        skipped > 0 ? $" ({skipped:N0} frames this format cannot hold were left out)" : string.Empty;

    private static string ReplaySkippedNote(long skipped) =>
        skipped > 0 ? $" ({skipped:N0} error, FD, XL or LIN frames this bus cannot send were left out)" : string.Empty;

    private static string DroppedNote(long dropped) =>
        dropped > 0 ? $"; {dropped:N0} lost because the disk could not keep up" : string.Empty;

    private static string Describe(BusConfig c)
    {
        string text = c.NominalBitrate < 50_000 ? $"{c.NominalBitrate:N0} baud" : $"{c.NominalBitrate / 1000.0:0.###} kbit/s";
        if (c.FdEnabled) text += $", FD data {c.DataBitrate / 1_000_000.0:0.###} Mbit/s";
        if (c.XlEnabled) text += ", XL";
        if (c.ListenOnly) text += ", listen-only";
        return text;
    }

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
