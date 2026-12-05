using System.Globalization;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>Shared plumbing for line-based log writers.</summary>
public abstract class TextLogWriter : ILogWriter
{
    protected TextLogWriter(Stream stream, LogWriterOptions options, string newLine = "\n")
    {
        Options = options;
        Out = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16) { NewLine = newLine };
    }

    protected LogWriterOptions Options { get; }

    protected StreamWriter Out { get; }

    public long Written { get; private set; }

    public long Skipped { get; private set; }

    public void Write(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (WriteFrame(frame)) Written++;
        else Skipped++;
    }

    /// <returns>False when the format cannot hold the frame.</returns>
    protected abstract bool WriteFrame(CanFrame frame);

    /// <summary>Writes anything that belongs after the last frame.</summary>
    protected virtual void WriteFooter()
    {
    }

    public void Dispose()
    {
        try
        {
            WriteFooter();
        }
        finally
        {
            Out.Dispose(); // closes the stream even when the last flush fails (disk full)
            GC.SuppressFinalize(this);
        }
    }
}

internal static class LogText
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Bytes as uppercase hex, separated by <paramref name="separator"/> (none when null).</summary>
    public static string Hex(ReadOnlySpan<byte> data, char? separator = ' ')
    {
        if (data.IsEmpty) return string.Empty;
        var sb = new StringBuilder(data.Length * 3);
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0 && separator is char c) sb.Append(c);
            sb.Append(data[i].ToString("X2", Inv));
        }

        return sb.ToString();
    }

    public static bool TryParseHexBytes(IReadOnlyList<string> tokens, int start, int count, out byte[] bytes)
    {
        bytes = new byte[count];
        if (start + count > tokens.Count) return false;
        for (int i = 0; i < count; i++)
        {
            if (!byte.TryParse(tokens[start + i], NumberStyles.HexNumber, Inv, out bytes[i])) return false;
        }

        return true;
    }

    public static IEnumerable<string> Lines(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16, leaveOpen: true);
        while (reader.ReadLine() is { } line) yield return line;
    }

    public static string[] Tokens(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// Linux can-utils <c>candump -L</c> format: <c>(1733211120.123456) can0 123#DEADBEEF</c>.
/// Channel 1 is written as can0. Timestamps are Unix seconds. CAN XL frames use the can-utils XL form;
/// LIN and error frames are left out.
/// </summary>
public sealed class CandumpLogWriter(Stream stream, LogWriterOptions options) : TextLogWriter(stream, options)
{
    protected override bool WriteFrame(CanFrame frame)
    {
        if (frame.Format == FrameFormat.Lin || frame.IsError) return false;
        long ns = Options.OffsetNs(frame);
        decimal unix = Options.StartTime.ToUnixTimeMilliseconds() / 1000m + ns / 1_000_000_000m;
        Out.Write('(');
        Out.Write(unix.ToString("0.000000", LogText.Inv));
        Out.Write(") can");
        Out.Write((frame.Channel - 1).ToString(LogText.Inv));
        Out.Write(' ');
        Out.Write(CandumpText.Format(frame));
        if (frame.Direction != FrameDirection.Rx) Out.Write(" T");
        Out.WriteLine();
        return true;
    }
}

public sealed class CandumpLogReader(Stream stream) : ILogReader
{
    private decimal? _firstUnix;

    public DateTimeOffset? StartTime => _firstUnix is decimal u ? DateTimeOffset.FromUnixTimeMilliseconds((long)(u * 1000)).ToLocalTime() : null;

    public IEnumerable<CanFrame> ReadFrames()
    {
        var channelNames = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in LogText.Lines(stream))
        {
            string[] t = LogText.Tokens(line);
            if (t.Length < 3 || t[0].Length < 3 || t[0][0] != '(' || t[0][^1] != ')') continue;
            if (!decimal.TryParse(t[0].AsSpan(1, t[0].Length - 2), NumberStyles.Number, LogText.Inv, out decimal unix)) continue;
            if (!CandumpText.TryParse(t[2], out CanFrame? frame, out _)) continue;

            _firstUnix ??= unix;
            long ns = (long)((unix - _firstUnix.Value) * 1_000_000_000m);
            int channel = ChannelNumber(t[1], channelNames);
            FrameDirection dir = t.Length > 3 && t[3] == "T" ? FrameDirection.TxEcho : FrameDirection.Rx;
            yield return frame with { TimestampNs = ns, Channel = channel, Direction = dir };
        }
    }

    public void Dispose() => stream.Dispose();

    /// <summary>can0 → 1, vcan3 → 4; other names are numbered in order of first appearance.</summary>
    private static int ChannelNumber(string name, Dictionary<string, int> seen)
    {
        int i = name.Length;
        while (i > 0 && char.IsDigit(name[i - 1])) i--;
        if (i < name.Length && name[..i] is "can" or "vcan" or "slcan" && int.TryParse(name.AsSpan(i), out int n)) return n + 1;
        if (!seen.TryGetValue(name, out int c))
        {
            c = seen.Count + 1;
            seen.Add(name, c);
        }

        return c;
    }
}

/// <summary>
/// One frame per row, with a header row:
/// <c>time_s,wall_time,channel,direction,format,id,extended,rtr,brs,esi,error,dlc,length,data,sdt,vcid,af,lin_classic</c>.
/// <c>time_s</c> counts from the start of the measurement; data is hex without spaces. Holds every frame kind.
/// </summary>
public sealed class CsvLogWriter : TextLogWriter
{
    public const string Header = "time_s,wall_time,channel,direction,format,id,extended,rtr,brs,esi,error,dlc,length,data,sdt,vcid,af,lin_classic";

    public CsvLogWriter(Stream stream, LogWriterOptions options)
        : base(stream, options, "\r\n")
    {
        Out.WriteLine(Header);
    }

    protected override bool WriteFrame(CanFrame f)
    {
        long ns = Options.OffsetNs(f);
        DateTimeOffset wall = Options.StartTime.AddTicks(ns / 100);
        bool xl = f.Format == FrameFormat.Xl;
        Out.WriteLine(string.Join(',',
            (ns / 1e9).ToString("0.000000000", LogText.Inv),
            wall.ToString("yyyy-MM-ddTHH:mm:ss.ffffffzzz", LogText.Inv),
            f.Channel.ToString(LogText.Inv),
            f.Direction == FrameDirection.Rx ? "Rx" : "Tx",
            f.Format switch { FrameFormat.Fd => "FD", FrameFormat.Xl => "XL", FrameFormat.Lin => "LIN", _ => "CAN" },
            f.IsError && !f.IsLin ? string.Empty : f.IdText,
            Bit(f.IsExtended), Bit(f.IsRemote), Bit(f.BitRateSwitch), Bit(f.ErrorStateIndicator), Bit(f.IsError),
            f.Dlc.ToString(LogText.Inv),
            f.Length.ToString(LogText.Inv),
            LogText.Hex(f.Data.Span, null),
            xl ? f.Xl.Sdt.ToString("X2", LogText.Inv) : string.Empty,
            xl ? f.Xl.Vcid.ToString("X2", LogText.Inv) : string.Empty,
            xl ? f.Xl.AcceptanceField.ToString("X8", LogText.Inv) : string.Empty,
            f.IsLin ? Bit(f.Flags.HasFlag(FrameFlags.LinClassicChecksum)) : string.Empty));
        return true;
    }

    private static string Bit(bool value) => value ? "1" : "0";
}

public sealed class CsvLogReader(Stream stream) : ILogReader
{
    public DateTimeOffset? StartTime { get; private set; }

    public IEnumerable<CanFrame> ReadFrames()
    {
        Dictionary<string, int>? col = null;
        foreach (string line in LogText.Lines(stream))
        {
            if (line.Length == 0) continue;
            string[] v = line.Split(',');
            if (col is null)
            {
                col = v.Select((name, i) => (name.Trim().ToLowerInvariant(), i)).ToDictionary(p => p.Item1, p => p.i);
                if (!col.ContainsKey("time_s") || !col.ContainsKey("data")) yield break; // not our CSV
                continue;
            }

            if (TryParse(v, col) is CanFrame frame) yield return frame;
        }
    }

    public void Dispose() => stream.Dispose();

    private CanFrame? TryParse(string[] v, Dictionary<string, int> col)
    {
        string Get(string name) => col.TryGetValue(name, out int i) && i < v.Length ? v[i].Trim() : string.Empty;
        bool Flag(string name) => Get(name) == "1";

        try
        {
            if (!double.TryParse(Get("time_s"), NumberStyles.Float, LogText.Inv, out double seconds)) return null;
            if (StartTime is null && DateTimeOffset.TryParse(Get("wall_time"), LogText.Inv, DateTimeStyles.None, out DateTimeOffset wall))
            {
                StartTime = wall.AddTicks(-(long)(seconds * TimeSpan.TicksPerSecond));
            }

            byte[] data = Convert.FromHexString(Get("data"));
            bool ext = Flag("extended");
            uint id = Get("id") is { Length: > 0 } idText ? uint.Parse(idText, NumberStyles.HexNumber, LogText.Inv) : 0;
            int dlc = int.TryParse(Get("dlc"), NumberStyles.Integer, LogText.Inv, out int d) ? d : data.Length;
            CanFrame frame = Get("format").ToUpperInvariant() switch
            {
                "LIN" when Flag("error") => CanFrame.LinErrorFrame(id, data.Length > 0 ? (LinError)data[0] : LinError.Other),
                "LIN" when Flag("rtr") => CanFrame.LinHeader(id, Math.Min(dlc, 8)),
                "LIN" => CanFrame.Lin(id, data, Flag("lin_classic")),
                _ when Flag("error") => CanFrame.ErrorFrame(data),
                "FD" => CanFrame.Fd(id, data, ext, Flag("brs"), Flag("esi")),
                "XL" => CanFrame.XlFrame(id, data, new XlFields(
                    byte.Parse(Get("sdt"), NumberStyles.HexNumber, LogText.Inv),
                    byte.Parse(Get("vcid"), NumberStyles.HexNumber, LogText.Inv),
                    uint.Parse(Get("af"), NumberStyles.HexNumber, LogText.Inv))),
                _ when Flag("rtr") => CanFrame.Remote(id, dlc, ext),
                _ => CanFrame.Classic(id, data, ext, dlc > 8 ? dlc : null),
            };
            int channel = int.TryParse(Get("channel"), NumberStyles.Integer, LogText.Inv, out int c) ? c : 1;
            return frame with
            {
                TimestampNs = (long)Math.Round(seconds * 1e9),
                Channel = channel,
                Direction = Get("direction") == "Tx" ? FrameDirection.TxEcho : FrameDirection.Rx,
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }
}
