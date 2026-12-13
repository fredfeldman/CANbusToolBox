using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;

namespace CanToolBox.Cli;

/// <summary>Commands on log files only: convert and export.</summary>
internal static class FileCommands
{
    public static Task<int> ConvertAsync(CliContext c)
    {
        (string input, string output) = InAndOut(c.Args);
        if (IsDatabase(input) || Path.GetExtension(output).Equals(".dbc", StringComparison.OrdinalIgnoreCase)) return ConvertDatabase(c, input, output);
        BusCommands.FormatOf(input);
        BusCommands.CheckWritable(output);
        FrameFilter filter = BusCommands.Filter(c.Args.Get("filter"), "filter");

        long read = 0;
        long written;
        long skipped;
        try
        {
            using ILogReader reader = LogFormats.OpenReader(input);
            ILogWriter? writer = null;
            try
            {
                foreach (CanFrame frame in reader.ReadFrames())
                {
                    c.Token.ThrowIfCancellationRequested();
                    read++;

                    // Created at the first frame: some formats know their start time only once they read it. The log's times
                    // are from its start, so the writer's start is 0 and every frame keeps its time.
                    writer ??= LogFormats.CreateWriter(output, new LogWriterOptions(reader.StartTime ?? File.GetLastWriteTime(input), 0));
                    if (filter.Matches(frame)) writer.Write(frame);
                }

                writer ??= LogFormats.CreateWriter(output, new LogWriterOptions(reader.StartTime ?? File.GetLastWriteTime(input), 0));
                written = writer.Written;
                skipped = writer.Skipped;
            }
            finally
            {
                writer?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or NotSupportedException)
        {
            throw new CliException($"Cannot convert {input}: {ex.Message}");
        }

        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Wrote {written:N0} of {read:N0} frames from {input} to {output}")
            + (skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {skipped:N0} the format cannot hold") : string.Empty)
            + ".");
        return Task.FromResult(Cli.Ok);
    }

    public static async Task<int> ExportAsync(CliContext c)
    {
        (string input, string output) = InAndOut(c.Args);
        BusCommands.FormatOf(input);
        if (c.Args.All("dbc").Count == 0) throw new UsageException("Give the DBC files to decode with: --dbc FILE.");
        SignalExportFormat format = Path.GetExtension(output).ToLowerInvariant() switch
        {
            ".csv" => c.Args.Has("long") ? SignalExportFormat.CsvLong : SignalExportFormat.CsvWide,
            ".mf4" => SignalExportFormat.Mf4,
            _ => throw new UsageException($"{output}: export writes .csv or .mf4."),
        };
        if (format != SignalExportFormat.CsvWide && c.Args.Has("fill-gaps")) throw new UsageException("--fill-gaps is for CSV with a column per signal.");
        if (format == SignalExportFormat.Mf4 && c.Args.Has("long")) throw new UsageException("--long is for CSV.");
        string? dir = Path.GetDirectoryName(Path.GetFullPath(output));
        if (dir is not null && !Directory.Exists(dir)) throw new CliException($"The folder {dir} does not exist.");
        DbcSet dbc = c.LoadDbc();

        try
        {
            DateTimeOffset? start;
            using (ILogReader reader = LogFormats.OpenReader(input))
            {
                using IEnumerator<CanFrame> e = reader.ReadFrames().GetEnumerator();
                e.MoveNext(); // some formats read their start time with the first records
                start = reader.StartTime;
            }

            var options = new SignalExportOptions
            {
                Format = format,
                TimeBaseNs = 0,
                StartTime = start ?? File.GetLastWriteTime(input),
                FillGaps = c.Args.Has("fill-gaps"),
            };
            SignalExportResult result = await Task.Run(() => SignalExporter.Export(() => LogFormats.ReadFrames(input), dbc, output, options, c.Token), c.Token);
            c.Out.WriteLine(result.Signals == 0
                ? $"No signal the DBC files know is in {input}; {output} holds only the header."
                : string.Create(CultureInfo.InvariantCulture, $"Exported {result.Signals:N0} signals, {result.Rows:N0} {(format == SignalExportFormat.CsvLong ? "values" : "rows")} from {result.FramesRead:N0} frames to {output}."));
            return Cli.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or InvalidOperationException)
        {
            throw new CliException($"Cannot export {input}: {ex.Message}");
        }
    }

    private static bool IsDatabase(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".dbc" or ".ldf" or ".arxml" or ".kcd" or ".sym" or ".xml";

    /// <summary>A signal database (ARXML, KCD, SYM or DBC) written as a DBC file.</summary>
    private static Task<int> ConvertDatabase(CliContext c, string input, string output)
    {
        if (!Path.GetExtension(output).Equals(".dbc", StringComparison.OrdinalIgnoreCase)) throw new UsageException($"{output}: a signal database converts to .dbc.");
        if (c.Args.Get("filter") is not null) throw new UsageException("--filter is for logs, not signal databases.");
        string? dir = Path.GetDirectoryName(Path.GetFullPath(output));
        if (dir is not null && !Directory.Exists(dir)) throw new CliException($"The folder {dir} does not exist.");
        DbcDatabase db;
        try
        {
            db = DatabaseFile.Load(input);
            if (db.IsLin) throw new CliException($"{input} is a LIN description file; LIN frames cannot be written as a DBC file.");
            DbcWriter.Save(db, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidDataException or OverflowException)
        {
            throw new CliException($"Cannot convert {input}: {ex.Message}");
        }

        foreach (string warning in db.Warnings) c.Error.WriteLine("Warning: " + warning);
        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Wrote {db.Messages.Count:N0} messages, {db.Messages.Sum(m => m.Signals.Count):N0} signals from {input} to {output}")
            + (db.Warnings.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {db.Warnings.Count} warnings") : string.Empty) + ".");
        return Task.FromResult(Cli.Ok);
    }

    private static (string Input, string Output) InAndOut(CliArgs args)
    {
        string input = args.Value(0, "input log");
        string output = args.Value(1, "output file");
        args.NoMoreValuesThan(2);
        if (!File.Exists(input)) throw new CliException($"{input} does not exist.");
        if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("The output cannot be the input.");
        }

        return (input, output);
    }
}
