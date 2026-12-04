using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>Writes frames to a log. Not thread-safe; <see cref="LogRecorder"/> feeds it from one thread.</summary>
public interface ILogWriter : IDisposable
{
    /// <summary>Frames written so far.</summary>
    long Written { get; }

    /// <summary>Frames this format cannot hold (for example CAN XL in ASC) and so left out.</summary>
    long Skipped { get; }

    void Write(CanFrame frame);
}

/// <summary>Reads frames from a log.</summary>
public interface ILogReader : IDisposable
{
    /// <summary>The wall-clock time the measurement started, when the file records it.</summary>
    DateTimeOffset? StartTime { get; }

    /// <summary>
    /// The frames in file order. <see cref="CanFrame.TimestampNs"/> is nanoseconds since the start of
    /// the measurement; channels are 1-based. Lines or objects the reader does not understand are skipped.
    /// </summary>
    IEnumerable<CanFrame> ReadFrames();
}

/// <param name="StartTime">Wall-clock time of the start of the measurement.</param>
/// <param name="StartNs">The <see cref="HostClock"/> time of that moment; a frame's offset in the log is its timestamp minus this.</param>
public sealed record LogWriterOptions(DateTimeOffset StartTime, long StartNs)
{
    /// <summary>Starts now.</summary>
    public static LogWriterOptions Now() => new(DateTimeOffset.Now, HostClock.NowNs);

    public long OffsetNs(CanFrame frame) => Math.Max(0, frame.TimestampNs - StartNs);
}

/// <summary>One log file format.</summary>
public sealed record LogFormat(
    string Name,
    string Extension,
    string Description,
    Func<Stream, LogWriterOptions, ILogWriter> CreateWriter,
    Func<Stream, ILogReader> CreateReader);

public static class LogFormats
{
    public static LogFormat Asc { get; } = new("Vector ASC", ".asc", "Vector ASCII log (CANalyzer, CANoe, python-can)",
        (s, o) => new AscLogWriter(s, o), s => new AscLogReader(s));

    public static LogFormat Blf { get; } = new("Vector BLF", ".blf", "Vector binary log (CANalyzer, CANoe, python-can)",
        (s, o) => new BlfLogWriter(s, o), s => new BlfLogReader(s));

    public static LogFormat Trc { get; } = new("PEAK TRC", ".trc", "PEAK trace (PCAN-View, PCAN-Explorer), version 2.1",
        (s, o) => new TrcLogWriter(s, o), s => new TrcLogReader(s));

    public static LogFormat Csv { get; } = new("CSV", ".csv", "Comma-separated values, one frame per row",
        (s, o) => new CsvLogWriter(s, o), s => new CsvLogReader(s));

    public static LogFormat Candump { get; } = new("candump", ".log", "Linux can-utils candump -L",
        (s, o) => new CandumpLogWriter(s, o), s => new CandumpLogReader(s));

    public static LogFormat Mf4 { get; } = new("ASAM MF4", ".mf4", "ASAM MDF 4.1 bus logging (CANape, CANoe, asammdf, data loggers); CAN, CAN FD and LIN",
        (s, o) => new Mf4LogWriter(s, o), s => new Mf4LogReader(s));

    public static IReadOnlyList<LogFormat> All { get; } = [Blf, Mf4, Asc, Trc, Csv, Candump];

    /// <summary>The format for a file name's extension.</summary>
    /// <exception cref="NotSupportedException">No format uses that extension.</exception>
    public static LogFormat ForPath(string path)
    {
        string ext = Path.GetExtension(path);
        return All.FirstOrDefault(f => string.Equals(f.Extension, ext, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotSupportedException($"'{ext}' is not a known log format. Use {string.Join(", ", All.Select(f => f.Extension))}.");
    }

    /// <summary>A filter string for Windows file dialogs.</summary>
    public static string FileDialogFilter(bool includeAll)
    {
        IEnumerable<string> each = All.Select(f => $"{f.Name} (*{f.Extension})|*{f.Extension}");
        string all = $"All CAN logs|{string.Join(";", All.Select(f => "*" + f.Extension))}";
        return string.Join("|", includeAll ? each.Prepend(all) : each);
    }

    public static ILogWriter CreateWriter(string path, LogWriterOptions options)
    {
        LogFormat format = ForPath(path);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        try
        {
            return format.CreateWriter(stream, options);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static ILogReader OpenReader(string path)
    {
        LogFormat format = ForPath(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        try
        {
            return format.CreateReader(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Opens the file, yields its frames, and closes it again; can be enumerated more than once.</summary>
    public static IEnumerable<CanFrame> ReadFrames(string path)
    {
        using ILogReader reader = OpenReader(path);
        foreach (CanFrame frame in reader.ReadFrames()) yield return frame;
    }
}
