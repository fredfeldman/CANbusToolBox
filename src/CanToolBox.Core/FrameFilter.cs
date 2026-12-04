using System.Globalization;

namespace CanToolBox.Core;

/// <summary>
/// A display filter written as space- or comma-separated terms:
/// <list type="bullet">
/// <item><c>123</c> one ID (3 hex digits or fewer = 11-bit, 8 digits = 29-bit); <c>100-1FF</c> a range</item>
/// <item><c>!123</c>, <c>!100-1FF</c> leave those IDs out</item>
/// <item><c>classic</c>, <c>fd</c>, <c>xl</c>, <c>rtr</c>, <c>err</c> frame kinds; <c>std</c>, <c>ext</c> ID width; <c>rx</c>, <c>tx</c> direction</item>
/// <item><c>ch1</c>, <c>ch2</c> … channel</item>
/// <item><c>data=11..33</c> payload starts with these bytes; <c>..</c> matches any byte</item>
/// </list>
/// Terms of the same kind are alternatives (OR); different kinds must all match (AND).
/// An empty filter matches everything.
/// </summary>
public sealed class FrameFilter
{
    private readonly List<IdRange> _include = [];
    private readonly List<IdRange> _exclude = [];
    private readonly HashSet<string> _kinds = [];
    private readonly HashSet<FrameDirection> _directions = [];
    private readonly List<byte?[]> _dataPatterns = [];
    private readonly HashSet<int> _channels = [];
    private bool? _extended;

    private FrameFilter(string text) => Text = text;

    /// <summary>Matches every frame.</summary>
    public static FrameFilter All { get; } = new(string.Empty);

    public string Text { get; }

    public bool IsEmpty => _include.Count == 0 && _exclude.Count == 0 && _kinds.Count == 0 && _directions.Count == 0
        && _dataPatterns.Count == 0 && _channels.Count == 0 && _extended is null;

    public static FrameFilter Parse(string? text) =>
        TryParse(text, out FrameFilter? filter, out string? error) ? filter : throw new FormatException(error);

    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FrameFilter? filter, out string? error)
    {
        error = null;
        var f = new FrameFilter(text?.Trim() ?? string.Empty);
        foreach (string raw in f.Text.Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            string term = raw.ToLowerInvariant();
            switch (term)
            {
                case "classic" or "can" or "fd" or "xl" or "lin" or "rtr" or "err" or "error":
                    f._kinds.Add(term switch { "can" => "classic", "error" => "err", _ => term });
                    continue;
                case "std":
                    f._extended = false;
                    continue;
                case "ext":
                    f._extended = true;
                    continue;
                case "rx":
                    f._directions.Add(FrameDirection.Rx);
                    continue;
                case "tx":
                    f._directions.Add(FrameDirection.Tx);
                    f._directions.Add(FrameDirection.TxEcho);
                    continue;
            }

            if (term.StartsWith("ch", StringComparison.Ordinal) && int.TryParse(term.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int channel))
            {
                f._channels.Add(channel);
                continue;
            }

            if (term.StartsWith("data=", StringComparison.Ordinal))
            {
                if (!TryParseDataPattern(term[5..], out byte?[]? pattern))
                {
                    error = $"'{raw}': write data=11..33, two hex digits per byte, '..' for any byte.";
                    filter = null;
                    return false;
                }

                f._dataPatterns.Add(pattern);
                continue;
            }

            bool exclude = term.StartsWith('!');
            if (!TryParseIdRange(exclude ? term[1..] : term, out IdRange range))
            {
                error = $"'{raw}' is not a filter term. Use IDs (123, 100-1FF, !123), fd, classic, xl, lin, rtr, err, std, ext, rx, tx, ch1 or data=11..33.";
                filter = null;
                return false;
            }

            (exclude ? f._exclude : f._include).Add(range);
        }

        filter = f;
        return true;
    }

    public bool Matches(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_channels.Count > 0 && !_channels.Contains(frame.Channel)) return false;
        if (_directions.Count > 0 && !_directions.Contains(frame.Direction)) return false;
        if (_extended is bool ext && frame.IsExtended != ext) return false;

        if (_kinds.Count > 0)
        {
            string kind = frame.IsError ? "err"
                : frame.IsRemote ? "rtr"
                : frame.Format switch { FrameFormat.Fd => "fd", FrameFormat.Xl => "xl", FrameFormat.Lin => "lin", _ => "classic" };
            // An RTR is also a classic frame.
            if (!_kinds.Contains(kind) && !(kind == "rtr" && _kinds.Contains("classic"))) return false;
        }

        if (!frame.IsError || frame.IsLin) // a LIN error belongs to the frame ID it happened on
        {
            if (_include.Count > 0 && !_include.Exists(r => r.Contains(frame))) return false;
            if (_exclude.Exists(r => r.Contains(frame))) return false;
        }
        else if (_include.Count > 0)
        {
            return false; // error frames have no ID; an ID filter hides them
        }

        if (_dataPatterns.Count > 0)
        {
            ReadOnlySpan<byte> data = frame.Data.Span;
            bool any = false;
            foreach (byte?[] pattern in _dataPatterns)
            {
                if (pattern.Length > data.Length) continue;
                bool ok = true;
                for (int i = 0; i < pattern.Length && ok; i++)
                {
                    ok = pattern[i] is not byte b || data[i] == b;
                }

                if (ok)
                {
                    any = true;
                    break;
                }
            }

            if (!any) return false;
        }

        return true;
    }

    public override string ToString() => Text;

    private static bool TryParseIdRange(string text, out IdRange range)
    {
        range = default;
        int dash = text.IndexOf('-');
        string first = dash < 0 ? text : text[..dash];
        string last = dash < 0 ? text : text[(dash + 1)..];
        if (first.Length is 0 or > 8 || last.Length is 0 or > 8) return false;
        if (!uint.TryParse(first, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint lo)) return false;
        if (!uint.TryParse(last, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hi)) return false;
        if (hi < lo) (lo, hi) = (hi, lo);

        // 8 hex digits means a 29-bit ID; anything shorter that fits 11 bits means an 11-bit ID.
        bool? extended = first.Length == 8 || last.Length == 8 ? true
            : hi <= CanFrame.MaxStandardId ? false
            : hi <= CanFrame.MaxExtendedId ? true
            : null;
        if (extended is null) return false;
        range = new IdRange(lo, hi, extended.Value);
        return true;
    }

    private static bool TryParseDataPattern(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte?[]? pattern)
    {
        pattern = null;
        if (text.Length == 0 || text.Length % 2 != 0 || text.Length > 2 * CanFrame.MaxXlLength) return false;
        var result = new byte?[text.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            string pair = text.Substring(i * 2, 2);
            if (pair == "..") continue;
            if (!byte.TryParse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) return false;
            result[i] = b;
        }

        pattern = result;
        return true;
    }

    private readonly record struct IdRange(uint Low, uint High, bool Extended)
    {
        // XL priority IDs are 11-bit and are matched like standard IDs.
        public bool Contains(CanFrame f) => f.IsExtended == Extended && f.Id >= Low && f.Id <= High;
    }
}
