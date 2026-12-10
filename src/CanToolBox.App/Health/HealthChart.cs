using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CanToolBox.Core;

namespace CanToolBox.App.Health;

/// <summary>What a <see cref="HealthChart"/> draws from the history.</summary>
public enum HealthChartKind
{
    /// <summary>Bus load per second, in percent.</summary>
    Load,

    /// <summary>Error frames per second, as bars.</summary>
    Errors,

    /// <summary>TEC and REC, with the error-warning (96) and error-passive (128) lines.</summary>
    Counters,
}

/// <summary>Draws one channel's one-second history as a small chart, newest second on the right.</summary>
public sealed class HealthChart : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<HealthSample>), typeof(HealthChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(HealthChartKind), typeof(HealthChart), new FrameworkPropertyMetadata(HealthChartKind.Load, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WindowSecondsProperty = DependencyProperty.Register(
        nameof(WindowSeconds), typeof(int), typeof(HealthChart), new FrameworkPropertyMetadata(300, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TimeBaseNsProperty = DependencyProperty.Register(
        nameof(TimeBaseNs), typeof(long), typeof(HealthChart), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double Left = 46;
    private const double Right = 10;
    private const double Top = 20;
    private const double Bottom = 18;
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Brush LoadBrush = Frozen(Color.FromRgb(0x1F, 0x77, 0xB4));
    private static readonly Brush LoadFill = Frozen(Color.FromArgb(0x40, 0x1F, 0x77, 0xB4));
    private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xD6, 0x27, 0x28));
    private static readonly Brush RecBrush = Frozen(Color.FromRgb(0x1F, 0x77, 0xB4));
    private static readonly Pen GridPen = FrozenPen(new Pen(Frozen(Color.FromRgb(0xE4, 0xE4, 0xE4)), 1));
    private static readonly Pen AxisPen = FrozenPen(new Pen(Brushes.Silver, 1));
    private static readonly Pen WarningPen = FrozenPen(new Pen(Brushes.Orange, 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen PassivePen = FrozenPen(new Pen(Brushes.OrangeRed, 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen CursorPen = FrozenPen(new Pen(Brushes.DimGray, 1) { DashStyle = DashStyles.Dot });
    private double? _hoverX;

    public HealthChart()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    public IReadOnlyList<HealthSample>? Samples
    {
        get => (IReadOnlyList<HealthSample>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public HealthChartKind Kind
    {
        get => (HealthChartKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>Seconds shown, ending at the newest sample; 0 shows them all.</summary>
    public int WindowSeconds
    {
        get => (int)GetValue(WindowSecondsProperty);
        set => SetValue(WindowSecondsProperty, value);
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
        _hoverX = x >= Left && x <= ActualWidth - Right ? x : null;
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
        string title = Kind switch
        {
            HealthChartKind.Load => "Bus load",
            HealthChartKind.Errors => "Error frames per second",
            _ => "Error counters: TEC (red), REC (blue)",
        };
        Text(dc, title, Left, 2, Brushes.Black, dip, 12);

        IReadOnlyList<HealthSample> all = Samples ?? [];
        int window = WindowSeconds;
        int first = window > 0 ? Math.Max(0, all.Count - window) : 0;
        int count = all.Count - first;
        double plotWidth = Math.Max(10, width - Left - Right);
        double plotHeight = Math.Max(10, height - Top - Bottom);
        if (count == 0)
        {
            Text(dc, "No history yet: connect a channel or open a log.", Left, Top + 4, Brushes.Gray, dip, 12);
            return;
        }

        if (Kind == HealthChartKind.Counters && !Enumerable.Range(first, count).Any(i => all[i].TransmitErrorCounter is not null || all[i].ReceiveErrorCounter is not null))
        {
            Text(dc, "This adapter does not report its error counters.", Left, Top + 4, Brushes.Gray, dip, 12);
            return;
        }

        // A full window keeps its scale while it fills, so the newest second is always at the right edge.
        int slots = window > 0 ? Math.Max(window, count) : count;
        double slot = plotWidth / slots;
        double X(int i) => Left + plotWidth - ((count - (i - first)) * slot);

        double max = Kind switch
        {
            HealthChartKind.Load => NiceMax(Enumerable.Range(first, count).Max(i => (all[i].Load ?? 0) * 100), 5),
            HealthChartKind.Errors => NiceMax(Enumerable.Range(first, count).Max(i => all[i].Errors), 5),
            _ => Enumerable.Range(first, count).Max(i => Math.Max(all[i].TransmitErrorCounter ?? 0, all[i].ReceiveErrorCounter ?? 0)) > 140 ? 260 : 140,
        };
        double Y(double v) => Top + plotHeight - (Math.Clamp(v, 0, max) / max * plotHeight);

        // Grid and value axis
        for (int g = 0; g <= 4; g++)
        {
            double v = max * g / 4;
            double y = Y(v);
            dc.DrawLine(GridPen, new Point(Left, y), new Point(Left + plotWidth, y));
            string label = Kind == HealthChartKind.Load ? v.ToString("0.#", CultureInfo.CurrentCulture) + " %" : v.ToString("0", CultureInfo.CurrentCulture);
            Text(dc, label, 2, y - 7, Brushes.Gray, dip, 10);
        }

        dc.DrawLine(AxisPen, new Point(Left, Top + plotHeight), new Point(Left + plotWidth, Top + plotHeight));
        Text(dc, Seconds(all[first].TimeNs), Left, Top + plotHeight + 2, Brushes.Gray, dip, 10);
        string end = Seconds(all[^1].TimeNs + 1_000_000_000);
        FormattedText endText = Format(end, Brushes.Gray, dip, 10);
        dc.DrawText(endText, new Point(Left + plotWidth - endText.Width, Top + plotHeight + 2));

        switch (Kind)
        {
            case HealthChartKind.Load:
                DrawLoad(dc, all, first, count, X, Y, slot, Top + plotHeight);
                break;
            case HealthChartKind.Errors:
                for (int i = first; i < all.Count; i++)
                {
                    if (all[i].Errors == 0) continue;
                    double x = X(i);
                    double y = Y(all[i].Errors);
                    dc.DrawRectangle(ErrorBrush, null, new Rect(x, y, Math.Max(1, slot - (slot > 3 ? 1 : 0)), Top + plotHeight - y));
                }

                break;
            default:
                dc.DrawLine(WarningPen, new Point(Left, Y(96)), new Point(Left + plotWidth, Y(96)));
                dc.DrawLine(PassivePen, new Point(Left, Y(128)), new Point(Left + plotWidth, Y(128)));
                Text(dc, "warning 96", Left + 4, Y(96) - 14, Brushes.Orange, dip, 10);
                Text(dc, "passive 128", Left + 4, Y(128) - 14, Brushes.OrangeRed, dip, 10);
                DrawLine(dc, all, first, X, Y, slot, s => s.TransmitErrorCounter, ErrorBrush);
                DrawLine(dc, all, first, X, Y, slot, s => s.ReceiveErrorCounter, RecBrush);
                break;
        }

        if (_hoverX is double hx)
        {
            int i = first + (int)Math.Floor((hx - X(first)) / slot);
            if (i >= first && i < all.Count)
            {
                HealthSample s = all[i];
                dc.DrawLine(CursorPen, new Point(hx, Top), new Point(hx, Top + plotHeight));
                string value = Kind switch
                {
                    HealthChartKind.Load => s.Load is double l ? (l * 100).ToString("0.0", CultureInfo.CurrentCulture) + " %" : "-",
                    HealthChartKind.Errors => string.Format(CultureInfo.CurrentCulture, "{0:N0} errors, {1:N0} frames", s.Errors, s.Frames),
                    _ => $"TEC {s.TransmitErrorCounter?.ToString(CultureInfo.CurrentCulture) ?? "-"}, REC {s.ReceiveErrorCounter?.ToString(CultureInfo.CurrentCulture) ?? "-"}, {s.State}",
                };
                FormattedText tip = Format($"{Seconds(s.TimeNs)}: {value}", Brushes.Black, dip, 11);
                dc.DrawText(tip, new Point(Math.Max(Left, width - Right - tip.Width), 2));
            }
        }
    }

    private static void DrawLoad(DrawingContext dc, IReadOnlyList<HealthSample> all, int first, int count, Func<int, double> x, Func<double, double> y, double slot, double baseline)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(new Point(x(first), baseline), isFilled: true, isClosed: true);
            for (int i = first; i < first + count; i++)
            {
                double v = (all[i].Load ?? 0) * 100;
                g.LineTo(new Point(x(i), y(v)), isStroked: true, isSmoothJoin: false);
                g.LineTo(new Point(x(i) + slot, y(v)), isStroked: true, isSmoothJoin: false);
            }

            g.LineTo(new Point(x(first + count - 1) + slot, baseline), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        dc.DrawGeometry(LoadFill, new Pen(LoadBrush, 1.2), geometry);
    }

    private static void DrawLine(DrawingContext dc, IReadOnlyList<HealthSample> all, int first, Func<int, double> x, Func<double, double> y, double slot,
        Func<HealthSample, int?> value, Brush brush)
    {
        var geometry = new StreamGeometry();
        bool open = false;
        using (StreamGeometryContext g = geometry.Open())
        {
            for (int i = first; i < all.Count; i++)
            {
                if (value(all[i]) is not int v)
                {
                    open = false;
                    continue;
                }

                var start = new Point(x(i), y(v));
                if (!open) g.BeginFigure(start, isFilled: false, isClosed: false);
                else g.LineTo(start, isStroked: true, isSmoothJoin: false);
                g.LineTo(new Point(x(i) + slot, y(v)), isStroked: true, isSmoothJoin: false);
                open = true;
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(brush, 1.5), geometry);
    }

    /// <summary>A round axis maximum at or above <paramref name="value"/>: 1, 2 or 5 times a power of ten.</summary>
    internal static double NiceMax(double value, double atLeast)
    {
        value = Math.Max(value * 1.1, atLeast);
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (double step in new[] { 1.0, 2.0, 2.5, 5.0, 10.0 })
        {
            if (step * magnitude >= value) return step * magnitude;
        }

        return 10 * magnitude;
    }

    private string Seconds(long ns)
    {
        double s = (ns - TimeBaseNs) / 1e9;
        return s >= 3600
            ? TimeSpan.FromSeconds(Math.Floor(s)).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : s >= 60
                ? TimeSpan.FromSeconds(Math.Floor(s)).ToString(@"m\:ss", CultureInfo.InvariantCulture)
                : s.ToString("0", CultureInfo.InvariantCulture) + " s";
    }

    private static void Text(DrawingContext dc, string text, double x, double y, Brush brush, double dip, double size) =>
        dc.DrawText(Format(text, brush, dip, size), new Point(x, y));

    private static FormattedText Format(string text, Brush brush, double dip, double size) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, brush, dip);

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}
