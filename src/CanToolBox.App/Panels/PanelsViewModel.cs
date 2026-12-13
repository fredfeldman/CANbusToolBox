using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using CanToolBox.Dbc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Panels;

/// <summary>What a panel shows.</summary>
public enum PanelKind
{
    /// <summary>A round dial with a needle.</summary>
    Gauge,

    /// <summary>The value in large digits.</summary>
    Numeric,

    /// <summary>A horizontal bar from the minimum to the maximum.</summary>
    Bar,

    /// <summary>One signal against another over the last seconds.</summary>
    XyPlot,
}

/// <summary>One panel: a signal (two for an XY plot), its range and its latest value.</summary>
public sealed partial class PanelItem : ObservableObject
{
    public PanelItem(PanelKind kind, string signal, string ySignal = "")
    {
        Kind = kind;
        Signal = signal;
        YSignal = ySignal;
        Title = kind == PanelKind.XyPlot ? $"{ShortName(ySignal)} over {ShortName(signal)}" : ShortName(signal);
    }

    public PanelKind Kind { get; }

    /// <summary>"Message.Signal"; the X signal of an XY plot.</summary>
    public string Signal { get; }

    /// <summary>"Message.Signal" drawn upwards in an XY plot; empty for the other kinds.</summary>
    public string YSignal { get; }

    public bool IsXy => Kind == PanelKind.XyPlot;

    public bool HasRange => Kind is PanelKind.Gauge or PanelKind.Bar;

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MinText))]
    public partial double Minimum { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxText))]
    public partial double Maximum { get; set; } = 100;

    /// <summary>How many seconds an XY plot shows.</summary>
    [ObservableProperty]
    public partial double WindowSeconds { get; set; } = 10;

    /// <summary>The minimum as typed; text that is not a number is left as it was.</summary>
    public string MinText
    {
        get => Minimum.ToString("G6", CultureInfo.InvariantCulture);
        set
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) Minimum = v;
        }
    }

    public string MaxText
    {
        get => Maximum.ToString("G6", CultureInfo.InvariantCulture);
        set
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) Maximum = v;
        }
    }

    /// <summary>The value as text, or "—" before the first frame.</summary>
    [ObservableProperty]
    public partial string ValueText { get; set; } = "—";

    [ObservableProperty]
    public partial string Unit { get; set; } = string.Empty;

    /// <summary>The value-table text of the value, if it has one.</summary>
    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    /// <summary>Where the value is between the minimum (0) and the maximum (1), limited to that range.</summary>
    [ObservableProperty]
    public partial double Fraction { get; set; }

    /// <summary>The signal arrived; false shows the panel greyed.</summary>
    [ObservableProperty]
    public partial bool HasValue { get; set; }

    /// <summary>XY plot points (X, Y) in physical values, oldest first.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Point> Points { get; set; } = [];

    /// <summary>Unit-labelled axis names of an XY plot.</summary>
    [ObservableProperty]
    public partial string XLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string YLabel { get; set; } = string.Empty;

    internal long LastNs { get; set; } = long.MinValue;

    private static string ShortName(string key) => key.Contains('.', StringComparison.Ordinal) ? key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..] : key;
}

/// <summary>
/// The Panels tab: gauges, numeric displays, bars and XY plots of decoded signals, for demos and vehicle tests. The
/// layout is saved in panels.json and comes back at the next start.
/// </summary>
public sealed partial class PanelsViewModel : ObservableObject
{
    private const int MaxXyPoints = 4000;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private readonly SignalHistory _history;
    private readonly DbcSet _dbc;
    private readonly Action<string> _report;
    private readonly string _storePath;
    private readonly List<(long TimeNs, double Value)> _xs = [];
    private readonly List<(long TimeNs, double Value)> _ys = [];
    private bool _loading;

    public PanelsViewModel(SignalHistory history, DbcSet dbc, Action<string> report, string? storePath = null)
    {
        _history = history;
        _dbc = dbc;
        _report = report;
        _storePath = storePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "panels.json");
        _dbc.Changed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(RefreshSignalChoices);
        RefreshSignalChoices();
        Load();
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            Save();
        };
    }

    public ObservableCollection<PanelItem> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    public IReadOnlyList<PanelKind> Kinds { get; } = Enum.GetValues<PanelKind>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewIsXy))]
    public partial PanelKind NewKind { get; set; } = PanelKind.Gauge;

    public bool NewIsXy => NewKind == PanelKind.XyPlot;

    /// <summary>The signal to show, "Message.Signal"; the X signal of an XY plot.</summary>
    [ObservableProperty]
    public partial string NewSignal { get; set; } = string.Empty;

    /// <summary>The Y signal of an XY plot.</summary>
    [ObservableProperty]
    public partial string NewYSignal { get; set; } = string.Empty;

    /// <summary>Every signal of the loaded databases, "Message.Signal".</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> SignalChoices { get; set; } = [];

    [RelayCommand]
    private void Add()
    {
        if (Lookup(NewSignal) is not { } x)
        {
            _report($"No signal {NewSignal} in the loaded databases: pick one as Message.Signal");
            return;
        }

        PanelItem item;
        if (NewKind == PanelKind.XyPlot)
        {
            if (Lookup(NewYSignal) is null)
            {
                _report($"No signal {NewYSignal} in the loaded databases: an XY plot needs a Y signal too");
                return;
            }

            item = new PanelItem(PanelKind.XyPlot, NewSignal.Trim(), NewYSignal.Trim());
        }
        else
        {
            item = new PanelItem(NewKind, NewSignal.Trim());
            (item.Minimum, item.Maximum) = DefaultRange(x.Signal);
        }

        Watch(item);
        Items.Add(item);
        _report($"Added a {Describe(NewKind)} for {item.Title}");
    }

    [RelayCommand]
    private void Remove(PanelItem? item)
    {
        if (item is not null) Items.Remove(item);
    }

    [RelayCommand]
    private void MoveLeft(PanelItem? item)
    {
        int at = item is null ? -1 : Items.IndexOf(item);
        if (at > 0) Items.Move(at, at - 1);
    }

    /// <summary>Takes the newest values from the signal history; call it from the UI timer.</summary>
    public void Refresh()
    {
        if (Items.Count == 0) return;
        var series = new Dictionary<string, SignalSeries>(StringComparer.Ordinal);
        foreach (SignalSeries s in _history.All().OrderBy(s => s.Channel))
        {
            series.TryAdd(s.Message.Name + "." + s.Signal.Name, s);
        }

        foreach (PanelItem item in Items)
        {
            SignalSeries? x = series.GetValueOrDefault(item.Signal);
            if (item.IsXy) RefreshXy(item, x, series.GetValueOrDefault(item.YSignal));
            else RefreshValue(item, x);
        }
    }

    private static void RefreshValue(PanelItem item, SignalSeries? series)
    {
        if (series?.Last is not { } last)
        {
            item.HasValue = false;
            return;
        }

        item.HasValue = true;
        if (last.TimeNs == item.LastNs) return;
        item.LastNs = last.TimeNs;
        DbcSignal s = series.Signal;
        item.ValueText = s.FormatValue(last.Value);
        item.Unit = s.Unit;
        item.Description = s.ValueType == SignalValueType.Integer ? s.Describe(s.ToRaw(last.Value)) ?? string.Empty : string.Empty;
        double span = item.Maximum - item.Minimum;
        item.Fraction = span == 0 ? 0 : Math.Clamp((last.Value - item.Minimum) / span, 0, 1);
    }

    private void RefreshXy(PanelItem item, SignalSeries? x, SignalSeries? y)
    {
        if (x?.Last is not { } lastX || y?.Last is not { } lastY)
        {
            item.HasValue = false;
            return;
        }

        item.HasValue = true;
        long newest = Math.Max(lastX.TimeNs, lastY.TimeNs);
        if (newest == item.LastNs) return;
        item.LastNs = newest;
        item.XLabel = Label(x.Signal);
        item.YLabel = Label(y.Signal);
        long from = newest - (long)(Math.Max(0.1, item.WindowSeconds) * 1e9);
        x.CopyRange(from, newest, _xs);
        y.CopyRange(from, newest, _ys);
        item.Points = Pair(_xs, _ys, from);
        item.ValueText = string.Create(CultureInfo.InvariantCulture, $"{x.Signal.FormatValue(lastX.Value)}, {y.Signal.FormatValue(lastY.Value)}");
    }

    /// <summary>
    /// One point per sample of either signal from <paramref name="fromNs"/> on: each signal holds its value until its
    /// next sample, so a point pairs the newest value of both at that moment. Thinned to the most recent points that fit.
    /// </summary>
    public static IReadOnlyList<Point> Pair(List<(long TimeNs, double Value)> xs, List<(long TimeNs, double Value)> ys, long fromNs)
    {
        var points = new List<Point>();
        int i = 0;
        int j = 0;
        double? x = null;
        double? y = null;
        while (i < xs.Count || j < ys.Count)
        {
            long t;
            if (j >= ys.Count || (i < xs.Count && xs[i].TimeNs <= ys[j].TimeNs))
            {
                t = xs[i].TimeNs;
                x = xs[i++].Value;
                if (j < ys.Count && ys[j].TimeNs == t) y = ys[j++].Value;
            }
            else
            {
                t = ys[j].TimeNs;
                y = ys[j++].Value;
            }

            if (x is double px && y is double py && t >= fromNs) points.Add(new Point(px, py));
        }

        if (points.Count <= MaxXyPoints) return points;
        return points.GetRange(points.Count - MaxXyPoints, MaxXyPoints);
    }

    private static string Label(DbcSignal s) => s.Unit.Length > 0 ? $"{s.Name} [{s.Unit}]" : s.Name;

    private static string Describe(PanelKind kind) => kind switch
    {
        PanelKind.Numeric => "numeric display",
        PanelKind.XyPlot => "XY plot",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>The DBC's range, or what the raw bits can hold when the DBC gives none.</summary>
    public static (double Min, double Max) DefaultRange(DbcSignal s)
    {
        if (s.Maximum > s.Minimum) return (s.Minimum, s.Maximum);
        if (s.ValueType != SignalValueType.Integer) return (0, 100);
        double lo = s.IsSigned ? -Math.Pow(2, s.Length - 1) : 0;
        double hi = s.IsSigned ? Math.Pow(2, s.Length - 1) - 1 : Math.Pow(2, s.Length) - 1;
        double a = (lo * s.Factor) + s.Offset;
        double b = (hi * s.Factor) + s.Offset;
        return (Math.Min(a, b), Math.Max(a, b));
    }

    private (DbcMessage Message, DbcSignal Signal)? Lookup(string key)
    {
        string k = key.Trim();
        int dot = k.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0) return null;
        foreach (DbcMessage m in _dbc.Messages.Where(m => m.Name == k[..dot]))
        {
            if (m.FindSignal(k[(dot + 1)..]) is { } s) return (m, s);
        }

        return null;
    }

    private void RefreshSignalChoices()
    {
        SignalChoices = [.. _dbc.Messages.SelectMany(m => m.Signals.Select(s => m.Name + "." + s.Name)).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase)];
    }

    private void Watch(PanelItem item) => item.PropertyChanged += OnItemChanged;

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PanelItem item) return;
        if (e.PropertyName is nameof(PanelItem.Minimum) or nameof(PanelItem.Maximum) or nameof(PanelItem.WindowSeconds))
        {
            item.LastNs = long.MinValue; // recompute the fraction or the points
        }

        if (e.PropertyName is nameof(PanelItem.Title) or nameof(PanelItem.Minimum) or nameof(PanelItem.Maximum) or nameof(PanelItem.WindowSeconds))
        {
            Save();
        }
    }

    private sealed record Stored(PanelKind Kind, string Signal, string? YSignal, string? Title, double Minimum, double Maximum, double WindowSeconds);

    private void Load()
    {
        _loading = true;
        try
        {
            if (!File.Exists(_storePath)) return;
            List<Stored?>? stored = JsonSerializer.Deserialize<List<Stored?>>(File.ReadAllText(_storePath), JsonOptions);
            foreach (Stored? s in stored ?? [])
            {
                if (s is null || string.IsNullOrWhiteSpace(s.Signal) || !Enum.IsDefined(s.Kind)) continue;
                var item = new PanelItem(s.Kind, s.Signal, s.YSignal ?? string.Empty)
                {
                    Minimum = s.Minimum,
                    Maximum = s.Maximum,
                    WindowSeconds = s.WindowSeconds > 0 ? s.WindowSeconds : 10,
                };
                if (!string.IsNullOrWhiteSpace(s.Title)) item.Title = s.Title;
                Watch(item);
                Items.Add(item);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            string? kept = ex is JsonException ? SafeFile.SetAside(_storePath) : null;
            _report($"Could not read the saved panels: {ex.Message}" + (kept is null ? string.Empty : $" (kept as {Path.GetFileName(kept)})"));
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save()
    {
        if (_loading) return;
        try
        {
            var stored = Items.Select(i => new Stored(i.Kind, i.Signal, i.IsXy ? i.YSignal : null, i.Title, i.Minimum, i.Maximum, i.WindowSeconds)).ToList();
            SafeFile.WriteAllText(_storePath, JsonSerializer.Serialize(stored, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _report($"Could not save the panels: {ex.Message}");
        }
    }
}
