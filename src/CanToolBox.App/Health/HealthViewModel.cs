using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CanToolBox.Adapters.Network;
using CanToolBox.Core;
using CanToolBox.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Health;

/// <summary>One line of a breakdown table: an error type or a frame field, its count and share.</summary>
public sealed record CountRow(string Name, long Count, string Share);

/// <summary>One error frame in the recent-errors list.</summary>
public sealed record ErrorRow(string Time, string Channel, string Type, string Position, string Direction, string Counters);

/// <summary>A time span the history charts can show.</summary>
public sealed record ChartWindow(string Label, int Seconds)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Bus health tab: per-channel error analysis (type, position, direction), the history of load, errors and
/// error counters, recent error frames, and bitrate detection for the device picked in the connect bar.
/// </summary>
public sealed partial class HealthViewModel : ObservableObject
{
    public const int MaxErrorRows = 200;

    private readonly BusHealthMonitor _monitor;
    private readonly Func<(IBusAdapter Adapter, DeviceInfo Device)?> _device;
    private readonly Func<DeviceInfo, bool> _isOpen;
    private readonly Action<int> _useBitrate;
    private readonly Action<bool> _setBusy;
    private readonly Action<string> _status;
    private readonly IFileDialogs _dialogs;
    private long _shownVersion = -1;
    private long _timeBaseNs;
    private CancellationTokenSource? _detectCts;

    /// <param name="device">The device and adapter picked in the connect bar, or null.</param>
    /// <param name="isOpen">True when a device is already open as a channel.</param>
    /// <param name="useBitrate">Puts a bitrate into the connect bar.</param>
    /// <param name="setBusy">Marks the app busy while detection holds the device, so nothing else opens it.</param>
    public HealthViewModel(BusHealthMonitor monitor, Func<(IBusAdapter Adapter, DeviceInfo Device)?> device, Func<DeviceInfo, bool> isOpen,
        Action<int> useBitrate, Action<bool> setBusy, Action<string> status, IFileDialogs dialogs)
    {
        _monitor = monitor;
        _device = device;
        _isOpen = isOpen;
        _useBitrate = useBitrate;
        _setBusy = setBusy;
        _status = status;
        _dialogs = dialogs;
        SelectedWindow = Windows[1];
    }

    public ObservableCollection<int> Channels { get; } = [];

    [ObservableProperty]
    public partial int? SelectedChannel { get; set; }

    public IReadOnlyList<ChartWindow> Windows { get; } =
        [new("1 min", 60), new("5 min", 300), new("15 min", 900), new("1 hour", 3600), new("All kept", 0)];

    [ObservableProperty]
    public partial ChartWindow SelectedWindow { get; set; }

    /// <summary>The selected channel's one-second history, for the charts.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    public partial IReadOnlyList<HealthSample> History { get; set; } = [];

    /// <summary>Time shown as 0 s on the charts' axis.</summary>
    [ObservableProperty]
    public partial long TimeBaseNs { get; set; }

    [ObservableProperty]
    public partial string FramesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CountersText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasData { get; set; }

    public ObservableCollection<CountRow> TypeRows { get; } = [];

    public ObservableCollection<CountRow> FieldRows { get; } = [];

    /// <summary>The newest error frames of the selected channel, newest first.</summary>
    public ObservableCollection<ErrorRow> RecentErrors { get; } = [];

    // ---- Bitrate detection ----

    public ObservableCollection<string> DetectLines { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DetectCommand), nameof(CancelDetectCommand), nameof(UseDetectedCommand))]
    public partial bool IsDetecting { get; set; }

    [ObservableProperty]
    public partial string DetectText { get; set; } =
        "Pick a device in the connect bar (not connected), then Detect: it listens, listen-only, at each standard rate in turn.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseDetectedCommand))]
    public partial int? DetectedBitrate { get; set; }

    /// <summary>Try every rate and take the best, instead of stopping at the first clean one.</summary>
    [ObservableProperty]
    public partial bool TryAllRates { get; set; }

    /// <summary>Seconds to listen at each rate.</summary>
    [ObservableProperty]
    public partial double ListenSeconds { get; set; } = 1;

    partial void OnSelectedChannelChanged(int? value) => Refresh(_timeBaseNs, force: true);

    partial void OnSelectedWindowChanged(ChartWindow value) => OnPropertyChanged(nameof(WindowSeconds));

    /// <summary>Seconds the charts show; 0 shows all the history kept.</summary>
    public int WindowSeconds => SelectedWindow?.Seconds ?? 300;

    /// <summary>Shows the monitor's figures; does nothing when nothing changed, unless <paramref name="force"/>.</summary>
    public void Refresh(long timeBaseNs, bool force = false)
    {
        long version = _monitor.Version;
        if (!force && version == _shownVersion && timeBaseNs == _timeBaseNs) return;
        _shownVersion = version;
        _timeBaseNs = timeBaseNs;
        TimeBaseNs = timeBaseNs;

        IReadOnlyList<int> channels = _monitor.Channels;
        if (!Channels.SequenceEqual(channels))
        {
            int? keep = SelectedChannel;
            Channels.Clear();
            foreach (int c in channels) Channels.Add(c);
            SelectedChannel = keep is int k && channels.Contains(k) ? k : channels.Count > 0 ? channels[0] : null;
            if (SelectedChannel != keep) return; // the change of channel refreshed already
        }

        ChannelHealth? h = SelectedChannel is int channel ? _monitor.Report(channel) : null;
        Show(h);
    }

    private void Show(ChannelHealth? h)
    {
        var c = CultureInfo.CurrentCulture;
        HasData = h is not null;
        if (h is null)
        {
            History = [];
            FramesText = ErrorsText = LoadText = CountersText = StateText = string.Empty;
            TypeRows.Clear();
            FieldRows.Clear();
            RecentErrors.Clear();
            return;
        }

        History = h.History;
        FramesText = string.Format(c, "{0:N0} frames over {1:N0} s", h.Frames, h.CompletedSeconds);
        ErrorsText = h.ErrorFrames + h.LinErrors == 0
            ? "No error frames"
            : string.Format(c, "{0:N0} error frames ({1:P2}), peak {2:N0}/s", h.ErrorFrames + h.LinErrors, h.ErrorRate, h.PeakErrorsPerSecond)
                + (h.WhileSending + h.WhileReceiving > 0 ? string.Format(c, "; {0:N0} while sending, {1:N0} while receiving", h.WhileSending, h.WhileReceiving) : string.Empty)
                + (h.LinErrors > 0 ? string.Format(c, "; {0:N0} LIN", h.LinErrors) : string.Empty);
        LoadText = h.PeakLoad is double peak
            ? string.Format(c, "Load: now {0:P1}, average {1:P1}, peak {2:P1}", h.History.Count > 0 ? h.History[^1].Load ?? 0 : 0, h.AverageLoad, peak)
            : "Load: bitrate not known";
        CountersText = h.TransmitErrorCounter is null && h.ReceiveErrorCounter is null
            ? "TEC/REC: not reported by this adapter"
            : string.Format(c, "TEC {0}, REC {1} (highest {2} and {3})", Num(h.TransmitErrorCounter), Num(h.ReceiveErrorCounter), Num(h.MaxTransmitErrorCounter), Num(h.MaxReceiveErrorCounter));
        StateText = $"State: {h.State}" + (h.WorstState != h.State ? $", worst {h.WorstState}" : string.Empty)
            + (h.ErrorPassiveCount > 0 ? string.Format(c, ", error-passive {0}×", h.ErrorPassiveCount) : string.Empty)
            + (h.BusOffCount > 0 ? string.Format(c, ", bus-off {0}×", h.BusOffCount) : string.Empty);

        Fill(TypeRows, h.ByType.Select(p => (CanErrorInfo.TypeName(p.Key), p.Value)), h.ErrorFrames);
        Fill(FieldRows, h.ByField.Select(p => (CanErrorInfo.FieldName(p.Key), p.Value)), h.ErrorFrames);

        RecentErrors.Clear();
        foreach (ErrorEvent e in _monitor.RecentErrors(h.Channel).Reverse().Take(MaxErrorRows)) RecentErrors.Add(Row(e, _timeBaseNs));
    }

    private static string Num(int? value) => value?.ToString(CultureInfo.CurrentCulture) ?? "-";

    private static void Fill(ObservableCollection<CountRow> rows, IEnumerable<(string Name, long Count)> counts, long total)
    {
        rows.Clear();
        foreach ((string name, long count) in counts.OrderByDescending(p => p.Count))
        {
            rows.Add(new CountRow(name, count, total == 0 ? string.Empty : ((double)count / total).ToString("P1", CultureInfo.CurrentCulture)));
        }
    }

    internal static ErrorRow Row(ErrorEvent e, long timeBaseNs)
    {
        string time = ((e.Frame.TimestampNs - timeBaseNs) / 1e9).ToString("0.000000", CultureInfo.InvariantCulture);
        string channel = e.Frame.Channel.ToString(CultureInfo.InvariantCulture);
        if (e.Info is not { } info)
        {
            return new ErrorRow(time, channel, $"LIN {e.Frame.LinErrorKind}", $"ID {e.Frame.Id:X2}", string.Empty, string.Empty);
        }

        string counters = info.TransmitErrorCounter is null && info.ReceiveErrorCounter is null
            ? string.Empty
            : $"{Num(info.TransmitErrorCounter)} / {Num(info.ReceiveErrorCounter)}";
        return new ErrorRow(time, channel, CanErrorInfo.TypeName(info.Type),
            info.Position == CanErrorPosition.Unknown ? string.Empty : CanErrorInfo.PositionName(info.Position),
            info.Transmitting switch { true => "Sending", false => "Receiving", null => string.Empty }, counters);
    }

    [RelayCommand]
    private void ResetCounts()
    {
        _monitor.Reset();
        Refresh(_timeBaseNs, force: true);
    }

    private bool HasHistory() => History.Count > 0;

    [RelayCommand(CanExecute = nameof(HasHistory))]
    private void ExportCsv()
    {
        string? path = _dialogs.PickCsvToSave("Save the bus health history", $"bus-health-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (path is null) return;
        try
        {
            using var writer = new StreamWriter(path);
            HealthReport.WriteHistoryCsv(writer, _monitor.Channels.Select(_monitor.Report).OfType<ChannelHealth>(), _timeBaseNs);
            _status($"Bus health history saved to {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status($"Cannot save {path}: {ex.Message}");
        }
    }

    // ---- Bitrate detection ----

    private bool CanDetect() => !IsDetecting;

    [RelayCommand(CanExecute = nameof(CanDetect))]
    private async Task DetectAsync()
    {
        DetectLines.Clear();
        DetectedBitrate = null;
        if (_device() is not ({ } adapter, { } device))
        {
            DetectText = "Pick a device in the connect bar first.";
            return;
        }

        string? why = adapter switch
        {
            LogPlaybackAdapter => "A log file has no bitrate to detect.",
            NetworkAdapter => "Over the network the bitrate is whatever the Linux interface is set to.",
            _ => BitrateDetector.WhyNot(device),
        };
        if (why is null && _isOpen(device)) why = $"{device.DisplayName} is connected: disconnect it first, detection opens it on its own.";
        if (why is not null)
        {
            DetectText = why;
            return;
        }

        var options = new BitrateDetectOptions
        {
            ListenTime = TimeSpan.FromSeconds(Math.Clamp(ListenSeconds, 0.1, 30)),
            StopAtFirstMatch = !TryAllRates,
        };
        int rates = BitrateDetector.RatesFor(device, options).Count;
        DetectText = $"Listening on {device.DisplayName} at up to {rates} rates…";
        IsDetecting = true;
        _setBusy(true);
        using var cts = new CancellationTokenSource();
        _detectCts = cts;
        try
        {
            // Progress<T> posts back to this (UI) thread.
            var progress = new Progress<BitrateProbe>(p => DetectLines.Add(p.ToString()));
            BitrateDetectResult result = await BitrateDetector.DetectAsync(adapter, device, options, progress, cts.Token);
            DetectedBitrate = result.Bitrate;
            DetectText = result.Message;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            DetectText = "Stopped.";
        }
        catch (Exception ex)
        {
            DetectText = $"Detection failed: {ex.Message}";
        }
        finally
        {
            _detectCts = null;
            IsDetecting = false;
            _setBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(IsDetecting))]
    private void CancelDetect() => _detectCts?.Cancel();

    private bool HasDetected() => DetectedBitrate is not null && !IsDetecting;

    [RelayCommand(CanExecute = nameof(HasDetected))]
    private void UseDetected()
    {
        if (DetectedBitrate is not int rate) return;
        _useBitrate(rate);
        _status($"Bitrate set to {BitrateDetector.Format(rate)}: Connect to open the bus at it.");
    }
}
