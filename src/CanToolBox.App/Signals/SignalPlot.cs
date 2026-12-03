using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CanToolBox.Dbc;

namespace CanToolBox.App.Signals;

/// <summary>
/// Draws plotted signals, one lane each, over a shared time axis. Values are drawn as steps:
/// a CAN signal holds its value until the next frame changes it.
/// </summary>
public sealed class SignalPlot : FrameworkElement
{
    public static readonly DependencyProperty SignalsProperty = DependencyProperty.Register(
        nameof(Signals), typeof(IReadOnlyList<SignalRow>), typeof(SignalPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSignalsChanged));

    public static readonly DependencyProperty WindowSecondsProperty = DependencyProperty.Register(
        nameof(WindowSeconds), typeof(double), typeof(SignalPlot), new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EndNsProperty = DependencyProperty.Register(
        nameof(EndNs), typeof(long), typeof(SignalPlot), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TimeBaseNsProperty = DependencyProperty.Register(
        nameof(TimeBaseNs), typeof(long), typeof(SignalPlot), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double LabelWidth = 170;
    private const double AxisHeight = 22;
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Typeface BoldFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4)), 1));
    private static readonly Pen CursorPen = Frozen(new Pen(Brushes.DimGray, 1) { DashStyle = DashStyles.Dash });
    private readonly List<(long TimeNs, double Value)> _points = [];
    private double? _hoverX;

    public SignalPlot()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    /// <summary>The signals to draw, in lane order.</summary>
    public IReadOnlyList<SignalRow>? Signals
    {
        get => (IReadOnlyList<SignalRow>?)GetValue(SignalsProperty);
        set => SetValue(SignalsProperty, value);
    }

    /// <summary>Seconds shown; 0 shows everything kept.</summary>
    public double WindowSeconds
    {
        get => (double)GetValue(WindowSecondsProperty);
        set => SetValue(WindowSecondsProperty, value);
    }

    /// <summary>Time at the right edge (host clock, ns); 0 follows the newest sample.</summary>
    public long EndNs
    {
        get => (long)GetValue(EndNsProperty);
        set => SetValue(EndNsProperty, value);
    }

    /// <summary>Time shown as 0 s on the axis.</summary>
    public long TimeBaseNs
    {
        get => (long)GetValue(TimeBaseNsProperty);
        set => SetValue(TimeBaseNsProperty, value);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        double x = e.GetPosition(this).X;
        _hoverX = x > LabelWidth ? x : null;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        IReadOnlyList<SignalRow> signals = Signals ?? [];
        if (signals.Count == 0)
        {
            DrawText(dc, "Tick Plot next to a signal on the Signals tab to draw it here.", 16, 16, Brushes.Gray, dip, 13);
            return;
        }

        double plotLeft = LabelWidth;
        double plotWidth = Math.Max(10, width - plotLeft - 12);
        double laneHeight = Math.Max(30, (height - AxisHeight) / signals.Count);

        (long start, long end) = TimeRange(signals);
        double span = Math.Max(1, end - start);
        double X(long t) => plotLeft + ((t - start) / span * plotWidth);
        long? hoverTime = _hoverX is double hx ? start + (long)((hx - plotLeft) / plotWidth * span) : null;

        DrawTimeAxis(dc, start, end, plotLeft, plotWidth, laneHeight * signals.Count, dip);

        for (int lane = 0; lane < signals.Count; lane++)
        {
            SignalRow row = signals[lane];
            double top = lane * laneHeight;
            double bottom = top + laneHeight;
            dc.DrawLine(GridPen, new Point(0, bottom), new Point(width, bottom));
            Brush brush = row.PlotBrush ?? Brushes.SteelBlue;

            row.Series.CopyRange(start, end, _points);
            DrawText(dc, $"{row.MessageName}.", 6, top + 4, Brushes.Gray, dip, 11);
            DrawText(dc, row.Name, 6, top + 18, brush, dip, 13, bold: true);
            if (row.Series.Last is { } last)
            {
                DrawText(dc, $"{row.Series.Signal.FormatValue(last.Value)} {row.Unit}", 6, top + 36, Brushes.Black, dip, 12);
            }

            if (_points.Count == 0) continue;
            double min = _points.Min(p => p.Value);
            double max = _points.Max(p => p.Value);
            if (max - min < 1e-12)
            {
                min -= 1;
                max += 1;
            }

            double pad = (max - min) * 0.08;
            min -= pad;
            max += pad;
            double innerTop = top + 4;
            double innerHeight = laneHeight - 8;
            double Y(double v) => innerTop + ((max - v) / (max - min) * innerHeight);

            DrawText(dc, (max - pad).ToString("G7", CultureInfo.InvariantCulture), plotLeft - 4, innerTop, Brushes.Gray, dip, 10, alignRight: true);
            DrawText(dc, (min + pad).ToString("G7", CultureInfo.InvariantCulture), plotLeft - 4, innerTop + innerHeight - 13, Brushes.Gray, dip, 10, alignRight: true);

            var pen = new Pen(brush, 1.4);
            pen.Freeze();
            var geometry = new StreamGeometry();
            using (StreamGeometryContext g = geometry.Open())
            {
                Trace(g, X, Y, plotLeft, plotLeft + plotWidth, end);
            }

            geometry.Freeze();
            dc.PushClip(new RectangleGeometry(new Rect(plotLeft, top, plotWidth + 1, laneHeight)));
            dc.DrawGeometry(null, pen, geometry);
            dc.Pop();

            if (hoverTime is long ht && ValueAt(ht) is double hv)
            {
                DrawText(dc, $"{row.Series.Signal.FormatValue(hv)} {row.Unit}", _hoverX!.Value + 4, top + 4, brush, dip, 12, bold: true);
            }
        }

        if (_hoverX is double cx && hoverTime is long time)
        {
            dc.DrawLine(CursorPen, new Point(cx, 0), new Point(cx, laneHeight * signals.Count));
            DrawText(dc, Seconds(time - TimeBaseNs) + " s", cx + 4, (laneHeight * signals.Count) + 4, Brushes.DimGray, dip, 11);
        }
    }

    private static void OnSignalsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var plot = (SignalPlot)d;
        if (e.OldValue is INotifyCollectionChanged oldList) oldList.CollectionChanged -= plot.OnListChanged;
        if (e.NewValue is INotifyCollectionChanged newList) newList.CollectionChanged += plot.OnListChanged;
    }

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    private (long Start, long End) TimeRange(IReadOnlyList<SignalRow> signals)
    {
        long end = EndNs;
        if (end == 0)
        {
            end = signals.Select(s => s.Series.Last?.TimeNs ?? long.MinValue).DefaultIfEmpty(long.MinValue).Max();
            if (end == long.MinValue) end = TimeBaseNs + 1_000_000_000;
        }

        if (WindowSeconds > 0) return (end - (long)(WindowSeconds * 1e9), end);
        long start = signals.Select(s => s.Series.First?.TimeNs ?? long.MaxValue).DefaultIfEmpty(long.MaxValue).Min();
        return (start == long.MaxValue || start >= end ? end - 1_000_000_000 : start, end);
    }

    /// <summary>Stepped line through the copied points; where there are more points than pixels, each column gets its range.</summary>
    private void Trace(StreamGeometryContext g, Func<long, double> x, Func<double, double> y, double left, double right, long end)
    {
        bool dense = _points.Count > (right - left) * 2;
        double startX = Math.Max(left, x(_points[0].TimeNs));
        double prevY = y(_points[0].Value);
        g.BeginFigure(new Point(startX, prevY), false, false);
        if (!dense)
        {
            for (int i = 1; i < _points.Count; i++)
            {
                double px = x(_points[i].TimeNs);
                double py = y(_points[i].Value);
                g.LineTo(new Point(px, prevY), true, false);
                g.LineTo(new Point(px, py), true, false);
                prevY = py;
            }
        }
        else
        {
            int i = 1;
            while (i < _points.Count)
            {
                int column = (int)x(_points[i].TimeNs);
                double lo = double.MaxValue;
                double hi = double.MinValue;
                double lastY = prevY;
                while (i < _points.Count && (int)x(_points[i].TimeNs) == column)
                {
                    double py = y(_points[i].Value);
                    lo = Math.Min(lo, py);
                    hi = Math.Max(hi, py);
                    lastY = py;
                    i++;
                }

                g.LineTo(new Point(column, prevY), true, false);
                g.LineTo(new Point(column, lo), true, false);
                g.LineTo(new Point(column, hi), true, false);
                g.LineTo(new Point(column, lastY), true, false);
                prevY = lastY;
            }
        }

        // Hold the last value up to the right edge, or to now when following live data.
        g.LineTo(new Point(Math.Min(right, x(end)), prevY), true, false);
    }

    private double? ValueAt(long time)
    {
        double? value = null;
        foreach ((long t, double v) in _points)
        {
            if (t > time) break;
            value = v;
        }

        return value;
    }

    private void DrawTimeAxis(DrawingContext dc, long start, long end, double left, double width, double bottom, double dip)
    {
        double spanS = (end - start) / 1e9;
        double step = NiceStep(spanS / 8);
        double firstTick = Math.Ceiling((start - TimeBaseNs) / 1e9 / step) * step;
        for (double s = firstTick; s * 1e9 + TimeBaseNs <= end; s += step)
        {
            double x = left + ((s * 1e9) + TimeBaseNs - start) / (end - start) * width;
            dc.DrawLine(GridPen, new Point(x, 0), new Point(x, bottom));
            DrawText(dc, s.ToString(step < 0.01 ? "0.000" : step < 1 ? "0.00" : "0.#", CultureInfo.InvariantCulture), x - 12, bottom + 4, Brushes.Gray, dip, 10);
        }
    }

    private static double NiceStep(double rough)
    {
        if (rough <= 0) return 1;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double n = rough / magnitude;
        return magnitude * (n < 1.5 ? 1 : n < 3.5 ? 2 : n < 7.5 ? 5 : 10);
    }

    private static string Seconds(long ns) => (ns / 1e9).ToString("0.000", CultureInfo.InvariantCulture);

    private static void DrawText(DrawingContext dc, string text, double x, double y, Brush brush, double dip, double size, bool bold = false, bool alignRight = false)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? BoldFace : Face, size, brush, dip);
        if (alignRight) formatted.TextAlignment = TextAlignment.Right;
        dc.DrawText(formatted, new Point(x, y));
    }

    private static Pen Frozen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}
