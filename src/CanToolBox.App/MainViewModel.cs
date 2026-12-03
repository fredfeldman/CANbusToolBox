using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CanToolBox.Adapters.Slcan;
using CanToolBox.Adapters.Virtual;
using CanToolBox.App.Trace;
using CanToolBox.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>Rows the grid keeps; past this the oldest <see cref="TrimRows"/> go.</summary>
    private const int MaxRows = 100_000;
    private const int TrimRows = 20_000;

    /// <summary>Rows added per UI tick at most, so a burst cannot freeze the window.</summary>
    private const int MaxRowsPerTick = 20_000;

    private static readonly int[] AnyNominalBitrates = [10_000, 20_000, 33_333, 50_000, 83_333, 100_000, 125_000, 250_000, 500_000, 800_000, 1_000_000];
    private static readonly int[] AnyDataBitrates = [1_000_000, 2_000_000, 4_000_000, 5_000_000, 8_000_000];

    private readonly IBusAdapter[] _adapters = [new VirtualAdapter(), new SlcanAdapter()];
    private readonly FrameDispatcher _dispatcher = new();
    private readonly TraceBuffer _trace = new(1_000_000);
    private readonly DispatcherTimer _timer;
    private readonly List<CanFrame> _scratch = new(MaxRowsPerTick);

    private IBusChannel? _channel;
    private long _readSequence;
    private long _timeBaseNs = HostClock.NowNs;
    private long _rateWindowStartNs = HostClock.NowNs;
    private long _rateWindowStartCount;

    public MainViewModel()
    {
        _dispatcher.AddSink(_trace);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => OnTick(), Dispatcher.CurrentDispatcher);
        _timer.Start();
    }

    /// <summary>Raised after new rows were added, so the view can scroll to the end.</summary>
    public event EventHandler? RowsAppended;

    public ObservableCollection<DeviceInfo> Devices { get; } = [];

    public ObservableCollection<int> NominalBitrates { get; } = [];

    public ObservableCollection<int> DataBitrates { get; } = [];

    public RangeObservableCollection<TraceRow> Rows { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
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
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(SendCommand))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand))]
    public partial bool IsBusy { get; set; }

    public bool CanEditSettings => !IsConnected && !IsBusy;

    [ObservableProperty]
    public partial bool AutoScroll { get; set; } = true;

    [ObservableProperty]
    public partial bool Paused { get; set; }

    [ObservableProperty]
    public partial string SendText { get; set; } = "123#DEADBEEF";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Not connected";

    [ObservableProperty]
    public partial string BusStateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CountersText { get; set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await RefreshDevicesAsync();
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
                foreach (DeviceInfo device in await adapter.EnumerateAsync())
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
    }

    partial void OnSelectedDeviceChanged(DeviceInfo? value)
    {
        AdapterCapabilities caps = value?.Capabilities ?? new AdapterCapabilities();
        Refill(NominalBitrates, caps.FixedNominalBitrates ?? AnyNominalBitrates);
        Refill(DataBitrates, caps.FixedDataBitrates ?? AnyDataBitrates);
        if (!NominalBitrates.Contains(SelectedNominalBitrate)) SelectedNominalBitrate = NominalBitrates.Contains(500_000) ? 500_000 : NominalBitrates.FirstOrDefault();
        if (!DataBitrates.Contains(SelectedDataBitrate)) SelectedDataBitrate = DataBitrates.Contains(2_000_000) ? 2_000_000 : DataBitrates.FirstOrDefault();
        CanUseFd = caps.SupportsFd;
        CanUseXl = caps.SupportsXl;
        if (!CanUseFd) FdEnabled = false;
        if (!CanUseXl) XlEnabled = false;
    }

    private bool CanConnect() => !IsConnected && !IsBusy && SelectedDevice is not null;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        DeviceInfo device = SelectedDevice!;
        IBusAdapter adapter = _adapters.First(a => a.Id == device.AdapterId);
        var config = new BusConfig
        {
            Channel = 1,
            NominalBitrate = SelectedNominalBitrate,
            FdEnabled = FdEnabled && CanUseFd,
            DataBitrate = SelectedDataBitrate,
            XlEnabled = XlEnabled && CanUseXl,
            ListenOnly = ListenOnly,
        };

        IsBusy = true;
        StatusText = $"Connecting to {device.DisplayName}…";
        try
        {
            IBusChannel channel = await adapter.OpenAsync(device, config);
            _channel = channel;
            _timeBaseNs = HostClock.NowNs;
            _dispatcher.Attach(channel);
            IsConnected = true;
            StatusText = $"Connected: {device.DisplayName}, {Describe(config)}";
            if (channel is SlcanChannel { FirmwareVersion: { } version }) StatusText += $", firmware {version}";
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
    private void Clear()
    {
        _trace.Clear();
        _readSequence = _trace.TotalCount;
        Rows.Clear();
    }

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

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        await CloseChannelAsync();
        await _dispatcher.DisposeAsync();
    }

    private async Task CloseChannelAsync()
    {
        IBusChannel? channel = _channel;
        _channel = null;
        IsConnected = false;
        if (channel is null) return;
        await _dispatcher.DetachAsync(channel);
        await channel.DisposeAsync();
    }

    private void OnTick()
    {
        long now = HostClock.NowNs;
        if (!Paused)
        {
            _scratch.Clear();
            _trace.CopySince(_readSequence, _scratch, out _readSequence, out _, MaxRowsPerTick);
            if (_scratch.Count > 0)
            {
                long timeBase = _timeBaseNs;
                if (Rows.Count + _scratch.Count > MaxRows)
                {
                    Rows.RemoveFirst(Math.Max(TrimRows, Rows.Count + _scratch.Count - MaxRows));
                }

                Rows.AddRange(_scratch.Select(f => new TraceRow(f, timeBase)));
                RowsAppended?.Invoke(this, EventArgs.Empty);
            }
        }

        if (now - _rateWindowStartNs >= 1_000_000_000)
        {
            long total = _trace.TotalCount;
            double rate = (total - _rateWindowStartCount) / ((now - _rateWindowStartNs) / 1e9);
            _rateWindowStartNs = now;
            _rateWindowStartCount = total;

            BusStatus? status = _channel?.Status;
            BusStateText = status is { } s ? $"Bus: {s.State}" : string.Empty;
            string counters = string.Create(CultureInfo.InvariantCulture, $"Frames: {total:N0}   Rate: {rate:N0}/s");
            if (status is { } st)
            {
                if (st.TransmitErrorCounter is int tec) counters += $"   TEC {tec} REC {st.ReceiveErrorCounter}";
                if (st.DroppedFrames > 0) counters += $"   Dropped: {st.DroppedFrames:N0}";
                if (st.AdapterErrors > 0) counters += $"   Adapter errors: {st.AdapterErrors:N0}";
            }

            CountersText = counters;
        }
    }

    private static string Describe(BusConfig c)
    {
        string text = $"{c.NominalBitrate / 1000.0:0.###} kbit/s";
        if (c.FdEnabled) text += $", FD data {c.DataBitrate / 1_000_000.0:0.###} Mbit/s";
        if (c.XlEnabled) text += ", XL";
        if (c.ListenOnly) text += ", listen-only";
        return text;
    }

    private static void Refill(ObservableCollection<int> target, IEnumerable<int> values)
    {
        target.Clear();
        foreach (int v in values) target.Add(v);
    }
}
