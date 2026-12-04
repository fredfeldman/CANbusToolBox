using System.Globalization;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>
/// Vector ASC (ASCII) log, as written by CANalyzer/CANoe: hex base, absolute timestamps in seconds
/// with microsecond resolution. Classic frames use the short line form, CAN FD frames the
/// <c>CANFD</c> line form. CAN XL frames are left out.
/// </summary>
public sealed class AscLogWriter : TextLogWriter
{
    public AscLogWriter(Stream stream, LogWriterOptions options)
        : base(stream, options)
    {
        string date = AscDate.Format(options.StartTime);
        Out.WriteLine($"date {date}");
        Out.WriteLine("base hex  timestamps absolute");
        Out.WriteLine("internal events logged");
        Out.WriteLine("// version 13.0.0");
        Out.WriteLine($"Begin Triggerblock {date}");
        Out.WriteLine("   0.000000 Start of measurement");
    }

    protected override bool WriteFrame(CanFrame f)
    {
        if (f.Format is FrameFormat.Xl or FrameFormat.Lin) return false;
        string time = (Options.OffsetNs(f) / 1e9).ToString("0.000000", LogText.Inv).PadLeft(11);
        string ch = f.Channel.ToString(LogText.Inv);
        string dir = f.Direction == FrameDirection.Rx ? "Rx" : "Tx";

        if (f.IsError)
        {
            Out.WriteLine($"{time} {ch}  ErrorFrame");
        }
        else if (f.Format == FrameFormat.Fd)
        {
            int flags = 0x1000 | (f.BitRateSwitch ? 0x2000 : 0) | (f.ErrorStateIndicator ? 0x4000 : 0);
            var sb = new StringBuilder(256);
            sb.Append(time).Append(" CANFD ").Append(ch.PadLeft(3)).Append(' ').Append(dir.PadRight(4)).Append(' ')
              .Append(Id(f).PadLeft(8)).Append("  ").Append(new string(' ', 32)).Append(' ')
              .Append(f.BitRateSwitch ? '1' : '0').Append(' ')
              .Append(f.ErrorStateIndicator ? '1' : '0').Append(' ')
              .Append(f.Dlc.ToString("x", LogText.Inv)).Append(' ')
              .Append(f.Length.ToString(LogText.Inv).PadLeft(2)).Append(' ');
            if (f.Length > 0) sb.Append(LogText.Hex(f.Data.Span)).Append(' ');
            // message duration, message length, flags, CRC, bit timing (arb, data, ext arb, ext data)
            sb.Append("       0 ").Append("   0 ").Append(flags.ToString("X", LogText.Inv).PadLeft(8)).Append(' ')
              .Append("       0        0        0        0        0");
            Out.WriteLine(sb.ToString());
        }
        else
        {
            string type = f.IsRemote ? $"r {f.Dlc:x}" : $"d {f.Dlc:x}";
            string data = f.IsRemote || f.Length == 0 ? string.Empty : " " + LogText.Hex(f.Data.Span);
            Out.WriteLine($"{time} {ch}  {Id(f),-15} {dir,-4} {type}{data}");
        }

        return true;
    }

    protected override void WriteFooter() => Out.WriteLine("End TriggerBlock");

    private static string Id(CanFrame f) => f.Id.ToString("X", LogText.Inv) + (f.IsExtended ? "x" : string.Empty);
}

public sealed class AscLogReader(Stream stream) : ILogReader
{
    public DateTimeOffset? StartTime { get; private set; }

    public IEnumerable<CanFrame> ReadFrames()
    {
        bool hex = true;
        bool relative = false;
        double lastSeconds = 0;

        foreach (string raw in LogText.Lines(stream))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;

            string[] t = LogText.Tokens(line);
            if (!char.IsDigit(line[0]))
            {
                ReadHeaderLine(line, t, ref hex, ref relative);
                continue;
            }

            if (t.Length < 3 || !double.TryParse(t[0], NumberStyles.Float, LogText.Inv, out double seconds)) continue;
            if (relative)
            {
                seconds += lastSeconds;
            }

            lastSeconds = seconds;
            CanFrame? frame = string.Equals(t[1], "CANFD", StringComparison.OrdinalIgnoreCase)
                ? ParseFd(t, hex)
                : ParseClassic(t, hex);
            if (frame is not null)
            {
                yield return frame with { TimestampNs = (long)Math.Round(seconds * 1e9) };
            }
        }
    }

    public void Dispose() => stream.Dispose();

    private void ReadHeaderLine(string line, string[] t, ref bool hex, ref bool relative)
    {
        if (t[0].Equals("base", StringComparison.OrdinalIgnoreCase) && t.Length >= 2)
        {
            hex = !t[1].Equals("dec", StringComparison.OrdinalIgnoreCase);
            int ts = Array.FindIndex(t, x => x.Equals("timestamps", StringComparison.OrdinalIgnoreCase));
            if (ts >= 0 && ts + 1 < t.Length) relative = t[ts + 1].Equals("relative", StringComparison.OrdinalIgnoreCase);
        }
        else if (t[0].Equals("date", StringComparison.OrdinalIgnoreCase) && StartTime is null)
        {
            StartTime = AscDate.TryParse(line[4..].Trim());
        }
        else if (line.StartsWith("Begin Triggerblock", StringComparison.OrdinalIgnoreCase))
        {
            StartTime = AscDate.TryParse(line["Begin Triggerblock".Length..].Trim()) ?? StartTime;
        }
    }

    // 1.234567 1  123x  Rx   d 8 11 22 ...   |   1.234567 1  123  Rx   r 8   |   1.234567 1  ErrorFrame
    private static CanFrame? ParseClassic(string[] t, bool hex)
    {
        if (!int.TryParse(t[1], NumberStyles.Integer, LogText.Inv, out int channel)) return null; // statistics, J1939 and other events
        if (t[2].Equals("ErrorFrame", StringComparison.OrdinalIgnoreCase))
        {
            return CanFrame.ErrorFrame() with { Channel = channel };
        }

        if (t.Length < 5 || !TryParseId(t[2], hex, out uint id, out bool ext)) return null;
        FrameDirection? dir = Direction(t[3]);
        if (dir is null) return null; // TxRq and the like

        try
        {
            if (t[4].Equals("r", StringComparison.OrdinalIgnoreCase))
            {
                int rdlc = t.Length > 5 && TryParseNumber(t[5], hex, out int r) ? r : 0;
                return CanFrame.Remote(id, rdlc, ext) with { Channel = channel, Direction = dir.Value };
            }

            if (!t[4].Equals("d", StringComparison.OrdinalIgnoreCase) || t.Length < 6 || !TryParseNumber(t[5], hex, out int dlc)) return null;
            int length = Math.Min(dlc, 8);
            if (!TryParseBytes(t, 6, length, hex, out byte[] data)) return null;
            return CanFrame.Classic(id, data, ext, dlc > 8 ? dlc : null) with { Channel = channel, Direction = dir.Value };
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // 1.234567 CANFD 1 Rx 123 [name] brs esi dlc len data... duration length flags ...
    private static CanFrame? ParseFd(string[] t, bool hex)
    {
        if (t.Length < 9 || !int.TryParse(t[2], NumberStyles.Integer, LogText.Inv, out int channel)) return null;
        if (t[3].Equals("ErrorFrame", StringComparison.OrdinalIgnoreCase)) return CanFrame.ErrorFrame() with { Channel = channel };
        FrameDirection? dir = Direction(t[3]);
        if (dir is null || !TryParseId(t[4], hex, out uint id, out bool ext)) return null;

        int i = 5;
        if (t[i] is not ("0" or "1")) i++; // a symbolic message name
        if (t.Length < i + 4) return null;
        bool brs = t[i] == "1";
        bool esi = t[i + 1] == "1";
        if (!TryParseNumber(t[i + 2], hex, out int dlc)) return null;
        if (!int.TryParse(t[i + 3], NumberStyles.Integer, LogText.Inv, out int length)) return null; // always decimal
        int dataStart = i + 4;
        if (!TryParseBytes(t, dataStart, length, hex, out byte[] data)) return null;

        // flags follow message duration and message length
        int flagsIndex = dataStart + length + 2;
        int? flags = flagsIndex < t.Length && int.TryParse(t[flagsIndex], NumberStyles.HexNumber, LogText.Inv, out int fl) ? fl : null;
        bool isFd = flags is int f ? (f & 0x1000) != 0 || length > 8 : true;

        try
        {
            CanFrame frame;
            if (isFd)
            {
                frame = CanFrame.Fd(id, data, ext, brs, esi);
            }
            else if (flags is int rf && (rf & 0x10) != 0)
            {
                frame = CanFrame.Remote(id, dlc, ext);
            }
            else
            {
                frame = CanFrame.Classic(id, data, ext, dlc > 8 && length == 8 ? dlc : null);
            }

            return frame with { Channel = channel, Direction = dir.Value };
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static FrameDirection? Direction(string token) => token switch
    {
        "Rx" or "rx" => FrameDirection.Rx,
        "Tx" or "tx" => FrameDirection.TxEcho,
        _ => null,
    };

    private static bool TryParseId(string token, bool hex, out uint id, out bool extended)
    {
        extended = token.EndsWith('x') || token.EndsWith('X');
        string digits = extended ? token[..^1] : token;
        bool ok = hex
            ? uint.TryParse(digits, NumberStyles.HexNumber, LogText.Inv, out id)
            : uint.TryParse(digits, NumberStyles.Integer, LogText.Inv, out id);
        if (ok && !extended && id > CanFrame.MaxStandardId) extended = true; // some tools omit the x
        return ok;
    }

    private static bool TryParseNumber(string token, bool hex, out int value) => hex
        ? int.TryParse(token, NumberStyles.HexNumber, LogText.Inv, out value)
        : int.TryParse(token, NumberStyles.Integer, LogText.Inv, out value);

    private static bool TryParseBytes(string[] t, int start, int count, bool hex, out byte[] data)
    {
        data = new byte[count];
        if (start + count > t.Length) return false;
        for (int i = 0; i < count; i++)
        {
            bool ok = hex
                ? byte.TryParse(t[start + i], NumberStyles.HexNumber, LogText.Inv, out data[i])
                : byte.TryParse(t[start + i], NumberStyles.Integer, LogText.Inv, out data[i]);
            if (!ok) return false;
        }

        return true;
    }
}

/// <summary>The date format in ASC headers: <c>Wed Dec 03 06:32:00.123 am 2026</c>.</summary>
internal static class AscDate
{
    private static readonly string[] Formats =
    [
        // The weekday is dropped before parsing: some loggers get it wrong, and it adds nothing.
        "MMM d h:mm:ss.fff tt yyyy",
        "MMM d h:mm:ss tt yyyy",
        "MMM d H:mm:ss.fff yyyy",
        "MMM d H:mm:ss yyyy",
    ];

    // German month abbreviations that CANoe writes on German Windows.
    private static readonly (string De, string En)[] GermanMonths = [("Mär", "Mar"), ("Mai", "May"), ("Okt", "Oct"), ("Dez", "Dec")];
    private static readonly string[] Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun", "Mo", "Di", "Mi", "Do", "Fr", "Sa", "So"];

    public static string Format(DateTimeOffset time) =>
        time.ToLocalTime().ToString("ddd MMM dd hh:mm:ss.fff tt yyyy", LogText.Inv).Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal);

    public static DateTimeOffset? TryParse(string text)
    {
        string s = string.Join(' ', LogText.Tokens(text));
        foreach ((string de, string en) in GermanMonths) s = s.Replace(" " + de + " ", " " + en + " ", StringComparison.OrdinalIgnoreCase);
        string[] parts = s.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Equals("am", StringComparison.OrdinalIgnoreCase) || parts[i].Equals("pm", StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = parts[i].ToUpperInvariant();
            }
        }

        bool startsWithDay = parts.Length > 0 && Array.Exists(Days, d => parts[0].Equals(d, StringComparison.OrdinalIgnoreCase));
        s = string.Join(' ', startsWithDay ? parts[1..] : parts);

        return DateTime.TryParseExact(s, Formats, LogText.Inv, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out DateTime dt)
            ? new DateTimeOffset(dt)
            : null;
    }
}
