using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Calibration;

/// <summary>One measurement or characteristic of the A2L in the XCP/CCP tab.</summary>
public sealed partial class CalibrationRow(A2lObject item) : ObservableObject
{
    public A2lObject Item { get; } = item;

    public string Name => Item.Name;

    public bool IsMeasurement => Item is A2lMeasurement;

    /// <summary>"Measurement", or the characteristic's kind with its size: "CURVE 8", "MAP 4×4".</summary>
    public string Kind => Item switch
    {
        A2lMeasurement { Count: > 1 } m => $"Measurement [{m.Count}]",
        A2lMeasurement => "Measurement",
        A2lCharacteristic { Dimensions.Count: > 0 } c => $"{c.Kind} {string.Join("×", c.Dimensions)}",
        A2lCharacteristic { Count: > 1 } c => $"{c.Kind} {c.Count}",
        A2lCharacteristic c => c.Kind,
        _ => string.Empty,
    };

    public string Address => string.Create(CultureInfo.InvariantCulture, $"0x{Item.Address:X8}");

    public string Unit => Item.Unit;

    public string Description => Item is A2lCharacteristic { Unsupported: { } why } ? $"{Item.Description} (cannot be read: {why})" : Item.Description;

    public string Limits => Item is A2lCharacteristic { IsText: true } ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{Item.LowerLimit:G6} … {Item.UpperLimit:G6}");

    /// <summary>Whether the tool may write it: a characteristic that is not READ_ONLY, or a READ_WRITE measurement.</summary>
    public bool CanWrite => Item switch
    {
        A2lCharacteristic c => c.Unsupported is null && !c.ReadOnly,
        A2lMeasurement m => m.Writable,
        _ => false,
    };

    /// <summary>Only single values are measured; tick to add to the DAQ list.</summary>
    [ObservableProperty]
    public partial bool Measure { get; set; }

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;

    /// <summary>What to write, as typed: a number, numbers separated by commas or spaces, a text for TAB_VERB or ASCII.</summary>
    [ObservableProperty]
    public partial string NewValue { get; set; } = string.Empty;
}

/// <summary>
/// The XCP/CCP tab: load an A2L, connect on the active channel by XCP on CAN or CCP, read and write
/// characteristics by name, and measure by DAQ or by polling.
/// </summary>
public sealed partial class CalibrationViewModel : ObservableObject
{
    public const string PollingChoice = "Polling, 100 ms";

    private readonly Func<IBusChannel?> _channel;
    private readonly FrameDispatcher _dispatcher;
    private readonly Action<string> _report;
    private readonly IFileDialogs _dialogs;
    private readonly ConcurrentDictionary<string, A2lValue> _latest = new(StringComparer.Ordinal);
    private CalibrationSession? _session;
    private long _cycles;

    public CalibrationViewModel(Func<IBusChannel?> channel, FrameDispatcher dispatcher, Action<string> report, IFileDialogs dialogs)
    {
        _channel = channel;
        _dispatcher = dispatcher;
        _report = report;
        _dialogs = dialogs;
    }

    public ObservableCollection<CalibrationRow> Rows { get; } = [];

    public IReadOnlyList<string> Protocols { get; } = ["XCP", "CCP"];

    [ObservableProperty]
    public partial string Protocol { get; set; } = "XCP";

    [ObservableProperty]
    public partial A2lFile? A2l { get; set; }

    [ObservableProperty]
    public partial string A2lText { get; set; } = "No A2L loaded";

    /// <summary>Master to ECU, hex.</summary>
    [ObservableProperty]
    public partial string CommandIdText { get; set; } = string.Empty;

    /// <summary>ECU to master, hex.</summary>
    [ObservableProperty]
    public partial string ResponseIdText { get; set; } = string.Empty;

    /// <summary>CCP station address, hex.</summary>
    [ObservableProperty]
    public partial string StationText { get; set; } = "0";

    public bool IsCcp => Protocol == "CCP";

    /// <summary>The A2L's events, and polling.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> EventChoices { get; set; } = [PollingChoice];

    [ObservableProperty]
    public partial string EventChoice { get; set; } = PollingChoice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(ReadAllCommand), nameof(WriteCommand), nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(ReadAllCommand), nameof(WriteCommand), nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsMeasuring { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Load an A2L file, then Connect. On virtual:demo the demo ECU answers XCP on 7F0/7F1 and CCP on 6E0/6E1 (samples\\demo-xcp.a2l).";

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    /// <summary>The rows the filter lets through.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<CalibrationRow> VisibleRows { get; set; } = [];

    partial void OnFilterChanged(string value) => ApplyFilter();

    partial void OnProtocolChanged(string value)
    {
        OnPropertyChanged(nameof(IsCcp));
        FillIds();
    }

    [RelayCommand]
    private void LoadA2l()
    {
        if (_dialogs.PickA2lToOpen() is { } path) Load(path);
    }

    /// <summary>Reads an A2L and lists what is in it.</summary>
    public void Load(string path)
    {
        A2lFile a2l;
        try
        {
            a2l = CanToolBox.Diagnostics.A2l.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            _report($"Cannot read {Path.GetFileName(path)}: {ex.Message}");
            return;
        }

        A2l = a2l;
        A2lText = $"{Path.GetFileName(path)}: {a2l.Measurements.Count} measurements, {a2l.Characteristics.Count} characteristics";
        Rows.Clear();
        foreach (A2lMeasurement m in a2l.Measurements) Rows.Add(new CalibrationRow(m));
        foreach (A2lCharacteristic c in a2l.Characteristics) Rows.Add(new CalibrationRow(c));
        EventChoices = [.. a2l.Events.Select(EventText), PollingChoice];
        EventChoice = EventChoices[0];
        Protocol = a2l.Xcp is null && a2l.Ccp is not null ? "CCP" : "XCP";
        FillIds();
        ApplyFilter();
        _report(a2l.Warnings.Count == 0 ? $"Loaded {A2lText}" : $"Loaded {A2lText}; {a2l.Warnings.Count} warnings, the first: {a2l.Warnings[0]}");
    }

    private static string EventText(A2lEvent e) =>
        string.Create(CultureInfo.InvariantCulture, $"Event {e.Number}: {e.Name}{(e.PeriodMs > 0 ? $" ({e.PeriodMs:G4} ms)" : string.Empty)}");

    private void FillIds()
    {
        if (A2l is null) return;
        if (IsCcp && A2l.Ccp is { } c)
        {
            CommandIdText = c.CroId.ToString("X", CultureInfo.InvariantCulture);
            ResponseIdText = c.DtoId.ToString("X", CultureInfo.InvariantCulture);
            StationText = c.StationAddress.ToString("X", CultureInfo.InvariantCulture);
        }
        else if (!IsCcp && A2l.Xcp is { } x)
        {
            CommandIdText = x.MasterId.ToString("X", CultureInfo.InvariantCulture);
            ResponseIdText = x.SlaveId.ToString("X", CultureInfo.InvariantCulture);
        }
    }

    private void ApplyFilter()
    {
        string f = Filter.Trim();
        VisibleRows = f.Length == 0
            ? [.. Rows]
            : [.. Rows.Where(r => r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Description.Contains(f, StringComparison.OrdinalIgnoreCase))];
    }

    private bool CanConnect() => !IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (A2l is null)
        {
            StatusText = "Load an A2L file first.";
            return;
        }

        if (_channel() is not { } channel)
        {
            StatusText = "Connect to a bus first: XCP and CCP use the active channel.";
            return;
        }

        if (!TryHex(CommandIdText, out uint cro) || !TryHex(ResponseIdText, out uint dto) || !TryHex(StationText, out uint station) || station > 0xFFFF)
        {
            StatusText = "The CAN IDs and the station address are hex numbers, such as 7F0.";
            return;
        }

        var options = new CalibrationOptions
        {
            CommandId = cro,
            ResponseId = dto,
            CommandExtended = cro > 0x7FF,
            ResponseExtended = dto > 0x7FF,
            StationAddress = (ushort)station,
        };
        FrameSender send = (f, ct) => channel.SendAsync(f, ct);
        ICalibrationClient client = IsCcp ? new CcpClient(options, send) : new XcpClient(options, send);
        _dispatcher.AddSink(client, channel.FrameChannel());
        IsBusy = true;
        try
        {
            await client.ConnectAsync();
            _session = new CalibrationSession(A2l, client);
            _session.Sample += OnSample;
            IsConnected = true;
            StatusText = $"Connected: {client.Description}";
            _report(StatusText);
            await ReadAllAsync();
        }
        catch (CalibrationException ex)
        {
            _dispatcher.RemoveSink(client);
            client.Dispose();
            StatusText = ex.Message;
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
        if (_session is not { } session) return;
        IsBusy = true;
        try
        {
            await session.DisposeAsync();
        }
        finally
        {
            _dispatcher.RemoveSink(session.Client);
            session.Client.Dispose();
            session.Sample -= OnSample;
            _session = null;
            IsConnected = false;
            IsMeasuring = false;
            IsBusy = false;
            StatusText = "Disconnected";
        }
    }

    private bool CanUse() => IsConnected && !IsBusy;

    /// <summary>Reads every characteristic (and the measurements not being measured).</summary>
    [RelayCommand(CanExecute = nameof(CanUse))]
    private async Task ReadAllAsync()
    {
        if (_session is not { } session) return;
        bool wasBusy = IsBusy;
        IsBusy = true;
        int failed = 0;
        try
        {
            foreach (CalibrationRow row in Rows.Where(r => !(IsMeasuring && r.Measure) && r.Item is not A2lCharacteristic { Unsupported: not null }))
            {
                try
                {
                    row.Value = (await session.ReadAsync(row.Name)).Text;
                }
                catch (CalibrationException ex)
                {
                    row.Value = "?";
                    if (failed++ == 0) StatusText = ex.Message;
                }
            }

            if (failed == 0) StatusText = $"Read {Rows.Count} values";
        }
        finally
        {
            IsBusy = wasBusy;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUse))]
    private async Task WriteAsync(CalibrationRow? row)
    {
        if (_session is not { } session || row is null) return;
        if (!row.CanWrite)
        {
            StatusText = $"{row.Name} cannot be written.";
            return;
        }

        IsBusy = true;
        try
        {
            A2lValue written;
            if (row.Item is A2lCharacteristic { IsText: true })
            {
                written = await session.WriteTextAsync(row.Name, row.NewValue);
            }
            else if (ParseValues(row.Item, row.NewValue) is { } values)
            {
                written = await session.WriteAsync(row.Name, values);
            }
            else
            {
                StatusText = $"{row.Name}: '{row.NewValue}' is not {(row.Item.Count == 1 ? "a number" : $"{row.Item.Count} numbers")}.";
                return;
            }

            row.Value = written.Text;
            row.NewValue = string.Empty;
            StatusText = $"{row.Name} := {written.Text}";
            _report(StatusText);
        }
        catch (CalibrationException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Numbers separated by commas, semicolons or spaces, or a TAB_VERB text; null when they do not parse.</summary>
    public static IReadOnlyList<double>? ParseValues(A2lObject item, string text)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(text);
        var values = new List<double>();
        foreach (string part in text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                values.Add(v);
            }
            else if (item.Conversion.Texts.FirstOrDefault(t => t.Value.Equals(part, StringComparison.OrdinalIgnoreCase)) is { Value: not null } named)
            {
                values.Add(item.Conversion.ToPhysical(named.Key));
            }
            else
            {
                return null;
            }
        }

        return values.Count == item.Count ? values : null;
    }

    private bool CanStart() => IsConnected && !IsBusy && !IsMeasuring;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (_session is not { } session) return;
        string[] names = [.. Rows.Where(r => r.Measure).Select(r => r.Name)];
        if (names.Length == 0)
        {
            StatusText = "Tick Measure for the values to measure.";
            return;
        }

        int ev = 0;
        TimeSpan? poll = null;
        if (EventChoice == PollingChoice) poll = TimeSpan.FromMilliseconds(100);
        else if (A2l?.Events.FirstOrDefault(e => EventText(e) == EventChoice) is { } chosen) ev = chosen.Number;
        IsBusy = true;
        try
        {
            _latest.Clear();
            Interlocked.Exchange(ref _cycles, 0);
            StatusText = await session.StartAsync(names, ev, 1, poll);
            IsMeasuring = true;
        }
        catch (CalibrationException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanStop() => IsMeasuring && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (_session is not { } session) return;
        IsBusy = true;
        try
        {
            await session.StopAsync();
            StatusText = string.Create(CultureInfo.InvariantCulture, $"Stopped after {Interlocked.Read(ref _cycles):N0} cycles");
        }
        catch (CalibrationException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsMeasuring = false;
            IsBusy = false;
        }
    }

    /// <summary>Shows the newest measured values; call it from the UI timer.</summary>
    public void Refresh()
    {
        if (!IsMeasuring || _latest.IsEmpty) return;
        foreach (CalibrationRow row in Rows)
        {
            if (row.Measure && _latest.TryGetValue(row.Name, out A2lValue? v)) row.Value = v.Text;
        }
    }

    private void OnSample(object? sender, MeasurementSample sample)
    {
        Interlocked.Increment(ref _cycles);
        foreach (A2lValue v in sample.Values) _latest[v.Object.Name] = v;
    }

    private static bool TryHex(string text, out uint value)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
