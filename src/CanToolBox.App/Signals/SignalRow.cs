using System.Globalization;
using System.Windows.Media;
using CanToolBox.Dbc;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CanToolBox.App.Signals;

/// <summary>One signal in the Signals tab: its latest value, and whether it is plotted.</summary>
public sealed partial class SignalRow : ObservableObject
{
    private readonly Action<SignalRow> _plotChanged;
    private long _lastNs = long.MinValue;

    public SignalRow(SignalSeries series, Action<SignalRow> plotChanged)
    {
        Series = series;
        _plotChanged = plotChanged;
        DbcMessage m = series.Message;
        DbcSignal s = series.Signal;
        Channel = series.Channel.ToString(CultureInfo.InvariantCulture);
        MessageName = m.Name;
        Id = m.IdText;
        Name = s.Name;
        Unit = s.Unit;
        Range = string.Create(CultureInfo.InvariantCulture, $"{s.Minimum:G6} … {s.Maximum:G6}");
        Comment = s.Comment;
        Order = Array.IndexOf([.. m.Signals], s);
    }

    public SignalSeries Series { get; }

    /// <summary>The channel the signal arrived on.</summary>
    public string Channel { get; }

    public string MessageName { get; }

    public string Id { get; }

    public string Name { get; }

    public string Unit { get; }

    public string Range { get; }

    public string Comment { get; }

    /// <summary>Position of the signal in its message, for sorting.</summary>
    public int Order { get; }

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Raw { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Updated { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool Plot { get; set; }

    /// <summary>The line colour while plotted.</summary>
    [ObservableProperty]
    public partial Brush? PlotBrush { get; set; }

    public void Update(long timeBaseNs)
    {
        if (Series.Last is not { } last || last.TimeNs == _lastNs) return;
        _lastNs = last.TimeNs;
        DbcSignal s = Series.Signal;
        Value = s.FormatValue(last.Value);
        if (s.ValueType == SignalValueType.Integer)
        {
            ulong raw = s.ToRaw(last.Value);
            Raw = "0x" + raw.ToString("X", CultureInfo.InvariantCulture);
            Description = s.Describe(raw) ?? string.Empty;
        }

        Updated = ((last.TimeNs - timeBaseNs) / 1e9).ToString("0.000", CultureInfo.InvariantCulture);
    }

    public static int Compare(SignalRow a, SignalRow b)
    {
        int c = string.Compare(a.MessageName, b.MessageName, StringComparison.OrdinalIgnoreCase);
        if (c == 0) c = a.Series.Channel.CompareTo(b.Series.Channel);
        return c != 0 ? c : a.Order.CompareTo(b.Order);
    }

    partial void OnPlotChanged(bool value) => _plotChanged(this);
}
