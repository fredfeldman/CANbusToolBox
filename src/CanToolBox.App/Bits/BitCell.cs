using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CanToolBox.App.Bits;

/// <summary>One payload bit in a <see cref="BitGrid"/>: byte by byte, bit 7 on the left.</summary>
public sealed partial class BitCell(int bit) : ObservableObject
{
    public static readonly Brush Plain = Frozen(Colors.White);
    public static readonly Brush Absent = Frozen(Color.FromRgb(0xE4, 0xE4, 0xE4));
    public static readonly Brush Muted = Frozen(Color.FromRgb(0xA0, 0xA0, 0xA0));
    public static readonly Brush Ink = Frozen(Colors.Black);
    public static readonly Brush RecentEdge = Frozen(Color.FromRgb(0x1F, 0x5F, 0xD0));
    public static readonly Brush QuietEdge = Frozen(Color.FromRgb(0xD0, 0xD0, 0xD0));

    /// <summary>White to orange-red, by how often a bit changed compared with the busiest bit.</summary>
    public static readonly Brush[] Heat = Enumerable.Range(0, 11)
        .Select(i => Frozen(Blend(Colors.White, Color.FromRgb(0xF0, 0x50, 0x20), i / 10.0)))
        .ToArray();

    /// <summary>Signal colours for the layout view, light enough to read a 0 or 1 on.</summary>
    public static readonly Brush[] SignalColors =
    [
        Frozen(Color.FromRgb(0xBF, 0xDB, 0xF7)), Frozen(Color.FromRgb(0xC8, 0xEB, 0xC0)), Frozen(Color.FromRgb(0xFF, 0xD8, 0xA8)),
        Frozen(Color.FromRgb(0xE2, 0xCC, 0xF2)), Frozen(Color.FromRgb(0xF7, 0xC6, 0xC6)), Frozen(Color.FromRgb(0xC4, 0xEE, 0xEE)),
        Frozen(Color.FromRgb(0xF2, 0xEA, 0xB0)), Frozen(Color.FromRgb(0xDD, 0xD3, 0xC7)),
    ];

    /// <summary>The DBC bit number: byte × 8 + bit.</summary>
    public int Bit { get; } = bit;

    public int Byte => Bit / 8;

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Brush Background { get; set; } = Plain;

    [ObservableProperty]
    public partial Brush Foreground { get; set; } = Ink;

    /// <summary>The frame edge: blue when the bit changed a moment ago.</summary>
    [ObservableProperty]
    public partial Brush Edge { get; set; } = QuietEdge;

    [ObservableProperty]
    public partial FontWeight Weight { get; set; } = FontWeights.Normal;

    [ObservableProperty]
    public partial string ToolTip { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>"Byte 2 bit 5 (start bit 21)".</summary>
    public string Where => string.Create(CultureInfo.InvariantCulture, $"Byte {Byte} bit {Bit % 8} (start bit {Bit})");

    /// <summary>The cells of a payload of <paramref name="bytes"/> bytes, in grid order: byte 0 bit 7 first.</summary>
    public static List<BitCell> ForBytes(int bytes)
    {
        var cells = new List<BitCell>(bytes * 8);
        for (int b = 0; b < bytes; b++)
        {
            for (int bit = 7; bit >= 0; bit--) cells.Add(new BitCell((b * 8) + bit));
        }

        return cells;
    }

    /// <summary>Makes <paramref name="cells"/> hold a payload of <paramref name="bytes"/> bytes, keeping it when it already does.</summary>
    public static bool Resize(System.Collections.ObjectModel.ObservableCollection<BitCell> cells, int bytes)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (cells.Count == bytes * 8) return false;
        cells.Clear();
        foreach (BitCell c in ForBytes(bytes)) cells.Add(c);
        return true;
    }

    /// <summary>The selected bits as a span of DBC bit numbers: lowest and highest. Null when none is selected.</summary>
    public static (int First, int Last)? Selection(IEnumerable<BitCell> cells)
    {
        var bits = cells.Where(c => c.IsSelected).Select(c => c.Bit).ToList();
        return bits.Count == 0 ? null : (bits.Min(), bits.Max());
    }

    private static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + ((b.R - a.R) * t)),
        (byte)(a.G + ((b.G - a.G) * t)),
        (byte)(a.B + ((b.B - a.B) * t)));

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}
