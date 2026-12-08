using System.Globalization;
using System.Text.RegularExpressions;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.Logging;

/// <summary>How a recording starts, stops and is split into files.</summary>
public sealed record RecordingOptions
{
    /// <summary>The smallest file size worth splitting at, in MB: a smaller one starts a new file every few frames.</summary>
    public const double MinSplitMegabytes = 0.1;

    /// <summary>The shortest time worth splitting at, in seconds.</summary>
    public const int MinSplitSeconds = 1;

    /// <summary>The frames that go into the file. Triggers still see every frame.</summary>
    public FrameFilter Filter { get; init; } = FrameFilter.All;

    /// <summary>Recording starts at the first frame that matches; null starts at once.</summary>
    public FrameTrigger? Start { get; init; }

    /// <summary>Recording stops at the first frame that matches (plus <see cref="PostTrigger"/>); null records until stopped.</summary>
    public FrameTrigger? Stop { get; init; }

    /// <summary>How much of the traffic before the start trigger goes into the file.</summary>
    public TimeSpan PreTrigger { get; init; }

    /// <summary>How long recording goes on after the stop trigger.</summary>
    public TimeSpan PostTrigger { get; init; }

    /// <summary>After the stop trigger, wait for the start trigger again and record to a new file. Needs a start trigger.</summary>
    public bool Rearm { get; init; }

    /// <summary>Start a new file once the current one reaches about this many bytes.</summary>
    public long? SplitBytes { get; init; }

    /// <summary>Start a new file once the current one covers this much time.</summary>
    public TimeSpan? SplitAfter { get; init; }

    /// <summary>Records everything to one file, as the plain Record button does.</summary>
    public static RecordingOptions Plain { get; } = new();

    /// <summary>Whether more than one file can come out of the recording, so the files are numbered.</summary>
    public bool MakesSeveralFiles => SplitBytes is not null || SplitAfter is not null || (Rearm && Start is not null);

    /// <summary>Whether recording does anything other than write every frame that passes the filter.</summary>
    public bool HasTriggers => Start is not null || Stop is not null;

    /// <summary>A short description for the status bar, or an empty string for a plain recording.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Start is not null) parts.Add($"start on {Start.Text}" + (PreTrigger > TimeSpan.Zero ? $" (keep {Seconds(PreTrigger)} before)" : string.Empty));
        if (Stop is not null) parts.Add($"stop on {Stop.Text}" + (PostTrigger > TimeSpan.Zero ? $" (+{Seconds(PostTrigger)})" : string.Empty));
        if (Rearm && Start is not null) parts.Add("re-arm");
        if (SplitBytes is { } b) parts.Add(string.Create(CultureInfo.InvariantCulture, $"new file every {b / 1_048_576.0:0.##} MB"));
        if (SplitAfter is { } t) parts.Add($"new file every {Duration(t)}");
        if (!Filter.IsEmpty) parts.Add($"filter {Filter.Text}");
        return string.Join(", ", parts);
    }

    private static string Seconds(TimeSpan t) => string.Create(CultureInfo.InvariantCulture, $"{t.TotalSeconds:0.###} s");

    private static string Duration(TimeSpan t) => t.TotalMinutes >= 1 && t.TotalSeconds % 60 == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{t.TotalMinutes:0.##} min")
        : Seconds(t);
}

/// <summary>
/// A condition on one frame that starts or stops a recording: either a frame filter
/// (<c>7DF</c>, <c>err</c>, <c>18FEF100 ch2</c>, <c>123 data=..FF</c>) or a signal condition from the loaded DBC files
/// (<c>EngineSpeed &gt; 3000</c>, <c>EngineData.Gear == 2</c>, <c>Status = Fault</c>).
/// </summary>
public sealed partial class FrameTrigger
{
    private readonly Func<CanFrame, bool> _matches;

    private FrameTrigger(string text, Func<CanFrame, bool> matches)
    {
        Text = text;
        _matches = matches;
    }

    /// <summary>The text the trigger was made from.</summary>
    public string Text { get; }

    public bool Matches(CanFrame frame) => _matches(frame);

    public override string ToString() => Text;

    /// <summary>A trigger from any test of a frame, for code that builds its own.</summary>
    public static FrameTrigger From(string text, Func<CanFrame, bool> matches) => new(text, matches);

    /// <summary>Reads a trigger. A signal condition is looked up in <paramref name="dbc"/> as it is now.</summary>
    public static bool TryParse(string? text, DbcSet? dbc, out FrameTrigger? trigger, out string? error)
    {
        trigger = null;
        error = null;
        text = text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            error = "The trigger is empty.";
            return false;
        }

        Match m = SignalCondition().Match(text);
        if (m.Success && !m.Groups["name"].Value.Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSignal(text, m, dbc, out trigger, out error);
        }

        if (!FrameFilter.TryParse(text, out FrameFilter? filter, out error)) return false;
        if (filter.IsEmpty)
        {
            error = "The trigger is empty.";
            return false;
        }

        trigger = new FrameTrigger(text, filter.Matches);
        return true;
    }

    public static FrameTrigger Parse(string text, DbcSet? dbc = null) =>
        TryParse(text, dbc, out FrameTrigger? t, out string? error) ? t! : throw new FormatException(error);

    private static bool TryParseSignal(string text, Match m, DbcSet? dbc, out FrameTrigger? trigger, out string? error)
    {
        trigger = null;
        string name = m.Groups["name"].Value;
        string? messageName = m.Groups["msg"].Success ? m.Groups["msg"].Value : null;
        string op = m.Groups["op"].Value;
        string valueText = m.Groups["value"].Value.Trim();

        DbcDatabase[] databases = dbc?.Databases.ToArray() ?? [];
        if (databases.Length == 0)
        {
            error = $"'{name}' looks like a signal condition, but no DBC file is loaded.";
            return false;
        }

        // Every message carrying the signal, in each file; a frame is decoded with the first file that knows it, as elsewhere.
        var targets = new Dictionary<DbcMessage, DbcSignal>(ReferenceEqualityComparer.Instance);
        foreach (DbcDatabase db in databases)
        {
            foreach (DbcMessage message in db.Messages)
            {
                if (messageName is not null && message.Name != messageName) continue;
                if (message.FindSignal(name) is { } s) targets[message] = s;
            }
        }

        if (targets.Count == 0)
        {
            error = messageName is null ? $"No loaded DBC file has a signal '{name}'." : $"No loaded DBC file has a signal '{messageName}.{name}'.";
            return false;
        }

        Func<DbcSignal, ulong, bool>? test = TryNumber(valueText, out double number) ? NumberTest(op, number) : null;
        if (test is null)
        {
            // A value description such as "Fault": the raw value it stands for, in each signal.
            if (op is not ("=" or "==" or "!="))
            {
                error = $"'{valueText}' is not a number; a named value can only be compared with = or !=.";
                return false;
            }

            string wanted = valueText.Trim('"');
            bool any = targets.Values.Any(s => s.ValueDescriptions.Values.Any(v => v.Equals(wanted, StringComparison.OrdinalIgnoreCase)));
            if (!any)
            {
                error = $"'{wanted}' is neither a number nor a named value of {name}.";
                return false;
            }

            bool equal = op != "!=";
            test = (s, raw) => s.ValueDescriptions.TryGetValue(s.RawAsInteger(raw), out string? d)
                ? d.Equals(wanted, StringComparison.OrdinalIgnoreCase) == equal
                : !equal;
        }

        Func<DbcSignal, ulong, bool> compare = test;
        trigger = new FrameTrigger(text, frame =>
        {
            DbcMessage? message = null;
            foreach (DbcDatabase db in databases)
            {
                if ((message = db.Find(frame)) is not null) break;
            }

            if (message is null || !targets.TryGetValue(message, out DbcSignal? signal)) return false;
            ReadOnlySpan<byte> data = frame.Data.Span;
            return signal.TryGetRaw(data, out ulong raw) && signal.IsActive(data) && compare(signal, raw);
        });
        error = null;
        return true;
    }

    private static Func<DbcSignal, ulong, bool>? NumberTest(string op, double value)
    {
        // Compared as the physical value; = tolerates the rounding of factor and offset.
        static bool Same(double a, double b) => Math.Abs(a - b) <= 1e-9 * Math.Max(1, Math.Abs(b));
        return op switch
        {
            "=" or "==" => (s, raw) => Same(s.ToPhysical(raw), value),
            "!=" => (s, raw) => !Same(s.ToPhysical(raw), value),
            ">" => (s, raw) => s.ToPhysical(raw) > value,
            ">=" => (s, raw) => s.ToPhysical(raw) >= value,
            "<" => (s, raw) => s.ToPhysical(raw) < value,
            "<=" => (s, raw) => s.ToPhysical(raw) <= value,
            _ => null,
        };
    }

    private static bool TryNumber(string text, out double value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex))
        {
            value = hex;
            return true;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex(@"^(?:(?<msg>[A-Za-z_]\w*)\.)?(?<name>[A-Za-z_]\w*)\s*(?<op>==|!=|>=|<=|=|>|<)\s*(?<value>""[^""]*""|\S+)$")]
    private static partial Regex SignalCondition();
}
