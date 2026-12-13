using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CanToolBox.App.Panels;

/// <summary>Shared pens, brushes and text for the panel views.</summary>
internal static class PanelDrawing
{
    public static readonly Typeface Face = new("Segoe UI");
    public static readonly Typeface BoldFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Brush Track = Frozen(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)));
    public static readonly Brush Fill = Frozen(new SolidColorBrush(Color.FromRgb(0x1F, 0x77, 0xB4)));
    public static readonly Brush Muted = Frozen(new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)));
    public static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22)));
    public static readonly Pen Grid = Frozen(new Pen(Track, 1));
    public static readonly Pen Tick = Frozen(new Pen(Muted, 1.5));
    public static readonly Pen Needle = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xD6, 0x27, 0x28)), 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    public static FormattedText Text(Visual visual, string text, double size, Brush brush, bool bold = false) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? BoldFace : Face, size, brush, VisualTreeHelper.GetDpi(visual).PixelsPerDip);

    public static string Number(double v) => v.ToString("G4", CultureInfo.InvariantCulture);

    private static T Frozen<T>(T f)
        where T : Freezable
    {
        f.Freeze();
        return f;
    }
}

/// <summary>A round dial: a 270° scale from the minimum to the maximum, a coloured arc up to the value, and a needle.</summary>
public sealed class GaugeView : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
        nameof(Fraction), typeof(double), typeof(GaugeView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(GaugeView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(GaugeView), new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HasValueProperty = DependencyProperty.Register(
        nameof(HasValue), typeof(bool), typeof(GaugeView), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double StartAngle = 135;
    private const double Sweep = 270;

    public double Fraction
    {
        get => (double)GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool HasValue
    {
        get => (bool)GetValue(HasValueProperty);
        set => SetValue(HasValueProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size < 40) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2 + (size * 0.06));
        double radius = (size / 2) - 12;
        double thickness = Math.Max(6, radius * 0.16);

        DrawArc(dc, center, radius, StartAngle, Sweep, new Pen(PanelDrawing.Track, thickness));
        if (HasValue && Fraction > 0)
        {
            DrawArc(dc, center, radius, StartAngle, Sweep * Math.Clamp(Fraction, 0, 1), new Pen(PanelDrawing.Fill, thickness));
        }

        // Ticks every tenth, labels at the ends and the middle.
        for (int i = 0; i <= 10; i++)
        {
            double a = Radians(StartAngle + (Sweep * i / 10));
            double inner = radius - (thickness / 2) - (i % 5 == 0 ? 10 : 5);
            double outer = radius - (thickness / 2) - 1;
            dc.DrawLine(PanelDrawing.Tick, At(center, inner, a), At(center, outer, a));
        }

        Label(dc, center, radius - thickness - 18, StartAngle, PanelDrawing.Number(Minimum));
        Label(dc, center, radius - thickness - 18, StartAngle + Sweep, PanelDrawing.Number(Maximum));
        Label(dc, center, radius - thickness - 18, StartAngle + (Sweep / 2), PanelDrawing.Number((Minimum + Maximum) / 2));

        if (!HasValue) return;
        double needle = Radians(StartAngle + (Sweep * Math.Clamp(Fraction, 0, 1)));
        dc.DrawLine(PanelDrawing.Needle, center, At(center, radius - thickness - 4, needle));
        dc.DrawEllipse(PanelDrawing.Ink, null, center, 5, 5);
    }

    private void Label(DrawingContext dc, Point center, double r, double degrees, string text)
    {
        FormattedText t = PanelDrawing.Text(this, text, 10, PanelDrawing.Muted);
        Point p = At(center, r, Radians(degrees));
        dc.DrawText(t, new Point(p.X - (t.Width / 2), p.Y - (t.Height / 2)));
    }

    private static void DrawArc(DrawingContext dc, Point center, double radius, double startDegrees, double sweepDegrees, Pen pen)
    {
        if (sweepDegrees <= 0) return;
        Point start = At(center, radius, Radians(startDegrees));
        Point end = At(center, radius, Radians(startDegrees + sweepDegrees));
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, sweepDegrees > 180, SweepDirection.Clockwise, true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180;

    private static Point At(Point center, double r, double radians) => new(center.X + (r * Math.Cos(radians)), center.Y + (r * Math.Sin(radians)));
}

/// <summary>A horizontal bar filled from the minimum to the value.</summary>
public sealed class BarView : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
        nameof(Fraction), typeof(double), typeof(BarView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BarView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BarView), new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Fraction
    {
        get => (double)GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 20) return;
        double barHeight = Math.Min(28, h - 16);
        var track = new Rect(0, 0, w, barHeight);
        dc.DrawRoundedRectangle(PanelDrawing.Track, null, track, 4, 4);
        double f = Math.Clamp(Fraction, 0, 1);
        if (f > 0) dc.DrawRoundedRectangle(PanelDrawing.Fill, null, new Rect(0, 0, w * f, barHeight), 4, 4);
        FormattedText lo = PanelDrawing.Text(this, PanelDrawing.Number(Minimum), 10, PanelDrawing.Muted);
        FormattedText hi = PanelDrawing.Text(this, PanelDrawing.Number(Maximum), 10, PanelDrawing.Muted);
        dc.DrawText(lo, new Point(0, barHeight + 2));
        dc.DrawText(hi, new Point(w - hi.Width, barHeight + 2));
    }
}

/// <summary>Y against X: the points of the last seconds joined by a line, the newest marked, axes scaled to fit.</summary>
public sealed class XyPlotView : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<Point>), typeof(XyPlotView), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty XLabelProperty = DependencyProperty.Register(
        nameof(XLabel), typeof(string), typeof(XyPlotView), new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YLabelProperty = DependencyProperty.Register(
        nameof(YLabel), typeof(string), typeof(XyPlotView), new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double Left = 46;
    private const double Bottom = 30;

    public XyPlotView() => ClipToBounds = true;

    public IReadOnlyList<Point>? Points
    {
        get => (IReadOnlyList<Point>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public string XLabel
    {
        get => (string)GetValue(XLabelProperty);
        set => SetValue(XLabelProperty, value);
    }

    public string YLabel
    {
        get => (string)GetValue(YLabelProperty);
        set => SetValue(YLabelProperty, value);
    }

    /// <summary>A range around the data with a little room, never empty.</summary>
    public static (double Lo, double Hi) Scale(IEnumerable<double> values)
    {
        double lo = double.PositiveInfinity;
        double hi = double.NegativeInfinity;
        foreach (double v in values)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) continue;
            lo = Math.Min(lo, v);
            hi = Math.Max(hi, v);
        }

        if (lo > hi) return (0, 1);
        if (hi - lo < 1e-12)
        {
            double pad = Math.Abs(lo) > 0 ? Math.Abs(lo) * 0.1 : 1;
            return (lo - pad, hi + pad);
        }

        double margin = (hi - lo) * 0.05;
        return (lo - margin, hi + margin);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var area = new Rect(Left, 6, Math.Max(1, w - Left - 8), Math.Max(1, h - Bottom - 6));
        if (area.Width < 20 || area.Height < 20) return;

        IReadOnlyList<Point> points = Points ?? [];
        (double x0, double x1) = Scale(points.Select(p => p.X));
        (double y0, double y1) = Scale(points.Select(p => p.Y));

        for (int i = 0; i <= 4; i++)
        {
            double gx = area.Left + (area.Width * i / 4);
            double gy = area.Top + (area.Height * i / 4);
            dc.DrawLine(PanelDrawing.Grid, new Point(gx, area.Top), new Point(gx, area.Bottom));
            dc.DrawLine(PanelDrawing.Grid, new Point(area.Left, gy), new Point(area.Right, gy));
            FormattedText xt = PanelDrawing.Text(this, PanelDrawing.Number(x0 + ((x1 - x0) * i / 4)), 10, PanelDrawing.Muted);
            dc.DrawText(xt, new Point(Math.Clamp(gx - (xt.Width / 2), 0, w - xt.Width), area.Bottom + 2));
            FormattedText yt = PanelDrawing.Text(this, PanelDrawing.Number(y1 - ((y1 - y0) * i / 4)), 10, PanelDrawing.Muted);
            dc.DrawText(yt, new Point(Math.Max(0, Left - yt.Width - 4), gy - (yt.Height / 2)));
        }

        FormattedText xl = PanelDrawing.Text(this, XLabel, 11, PanelDrawing.Ink);
        dc.DrawText(xl, new Point(area.Left + ((area.Width - xl.Width) / 2), h - xl.Height));
        FormattedText yl = PanelDrawing.Text(this, YLabel, 11, PanelDrawing.Ink);
        dc.PushTransform(new RotateTransform(-90));
        dc.DrawText(yl, new Point(-(area.Top + ((area.Height + yl.Width) / 2)), 0));
        dc.Pop();

        if (points.Count == 0) return;
        Point Map(Point p) => new(area.Left + ((p.X - x0) / (x1 - x0) * area.Width), area.Bottom - ((p.Y - y0) / (y1 - y0) * area.Height));

        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(Map(points[0]), false, false);
            for (int i = 1; i < points.Count; i++) g.LineTo(Map(points[i]), true, false);
        }

        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(PanelDrawing.Fill, 1.2), geometry);
        dc.DrawEllipse(PanelDrawing.Needle.Brush, null, Map(points[^1]), 4, 4);
    }
}
