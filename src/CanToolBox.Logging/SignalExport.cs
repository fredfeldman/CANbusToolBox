using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.Logging;

/// <summary>How decoded signals are written.</summary>
public enum SignalExportFormat
{
    /// <summary>CSV with a time column and one column per signal; one row per decoded frame.</summary>
    CsvWide,

    /// <summary>CSV with one row per value: time, channel, message, signal, value, unit, value name.</summary>
    CsvLong,

    /// <summary>ASAM MDF 4.1 with one channel group per message, each with a time master and a channel per signal.</summary>
    Mf4,
}

/// <summary>What to export and how.</summary>
public sealed record SignalExportOptions
{
    public SignalExportFormat Format { get; init; } = SignalExportFormat.CsvWide;

    /// <summary>Which signals to write: given the channel and the signal. Null writes every signal.</summary>
    public Func<int, DbcSignal, bool>? Include { get; init; }

    /// <summary>Frame time written as 0 s. Null uses the first frame's time.</summary>
    public long? TimeBaseNs { get; init; }

    /// <summary>The wall-clock time of <see cref="TimeBaseNs"/>, for the MF4 header; null writes the time of the export.</summary>
    public DateTimeOffset? StartTime { get; init; }

    /// <summary>
    /// Wide CSV only: a signal that is not in a row's frame repeats its last value instead of leaving the cell empty,
    /// so every row is a complete snapshot.
    /// </summary>
    public bool FillGaps { get; init; }

    /// <summary>The CSV field separator.</summary>
    public char Separator { get; init; } = ',';
}

/// <summary>What an export wrote.</summary>
public sealed record SignalExportResult(long FramesRead, long Rows, int Signals);

/// <summary>
/// Writes the signals a DBC (or LDF) decodes from frames to CSV or MF4, for Excel, MATLAB, pandas or asammdf.
/// The frames are read twice (once to find which signals occur, once to write them), so the source is a function
/// that starts the frames again each time it is called: a list in memory or a log file opened anew.
/// </summary>
public static class SignalExporter
{
    /// <summary>Exports to <paramref name="path"/>, replacing it.</summary>
    public static SignalExportResult Export(Func<IEnumerable<CanFrame>> frames, DbcSet dbc, string path, SignalExportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        return Export(frames, dbc, stream, options, cancellationToken);
    }

    /// <summary>Exports to <paramref name="stream"/> (seekable for MF4). The stream is left open.</summary>
    public static SignalExportResult Export(Func<IEnumerable<CanFrame>> frames, DbcSet dbc, Stream stream, SignalExportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(dbc);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);

        // Pass 1: which (channel, message) pairs occur, which of their signals are wanted, and the first time.
        var groups = new Dictionary<(int Channel, DbcMessage Message), Group>();
        var order = new List<Group>();
        long? first = null;
        foreach (CanFrame frame in frames())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Decodable(frame, dbc, out DbcMessage? message)) continue;
            first ??= frame.TimestampNs;
            if (groups.ContainsKey((frame.Channel, message))) continue;
            DbcSignal[] wanted = message.Signals.Where(s => options.Include?.Invoke(frame.Channel, s) ?? true).ToArray();
            if (wanted.Length == 0) continue;
            var group = new Group(frame.Channel, message, wanted);
            groups.Add((frame.Channel, message), group);
            order.Add(group);
        }

        // A stable, readable column order: by channel, then message name, then the signal order in the message.
        order.Sort((a, b) =>
        {
            int c = a.Channel.CompareTo(b.Channel);
            return c != 0 ? c : string.Compare(a.Message.Name, b.Message.Name, StringComparison.OrdinalIgnoreCase);
        });
        bool severalChannels = order.Select(g => g.Channel).Distinct().Count() > 1;
        long timeBase = options.TimeBaseNs ?? first ?? 0;
        var context = new Context(frames, dbc, groups, order, severalChannels, timeBase, options, cancellationToken);
        return options.Format switch
        {
            SignalExportFormat.CsvWide => WriteCsvWide(context, stream),
            SignalExportFormat.CsvLong => WriteCsvLong(context, stream),
            SignalExportFormat.Mf4 => WriteMf4(context, stream),
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Format, "Unknown export format."),
        };
    }

    /// <summary>The CSV column name of a signal: "Message.Signal", with "1:" in front when there are several channels.</summary>
    public static string ColumnName(int channel, DbcMessage message, DbcSignal signal, bool severalChannels)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signal);
        string name = $"{message.Name}.{signal.Name}";
        if (severalChannels) name = string.Create(CultureInfo.InvariantCulture, $"{channel}:{name}");
        return signal.Unit.Length > 0 ? $"{name} [{signal.Unit}]" : name;
    }

    private static bool Decodable(CanFrame frame, DbcSet dbc, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DbcMessage? message)
    {
        message = null;
        if (frame.IsRemote || frame.IsError) return false;
        message = dbc.Find(frame);
        return message is not null;
    }

    private static SignalExportResult WriteCsvWide(Context c, Stream stream)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
        char sep = c.Options.Separator;
        int columns = 0;
        var header = new StringBuilder("Time [s]");
        foreach (Group g in c.Order)
        {
            g.Column = columns + 1;
            foreach (DbcSignal s in g.Signals)
            {
                header.Append(sep).Append(Quote(ColumnName(g.Channel, g.Message, s, c.SeveralChannels), sep));
                columns++;
            }
        }

        writer.WriteLine(header.ToString());
        string?[] cells = new string?[columns + 1];
        long read = 0;
        long rows = 0;
        var line = new StringBuilder();
        foreach (CanFrame frame in c.Frames())
        {
            c.Token.ThrowIfCancellationRequested();
            read++;
            if (!Decodable(frame, c.Dbc, out DbcMessage? message) || !c.Groups.TryGetValue((frame.Channel, message), out Group? g)) continue;
            Dictionary<DbcSignal, double> values = Values(message, frame);
            if (!c.Options.FillGaps) Array.Clear(cells);
            bool any = false;
            for (int i = 0; i < g.Signals.Length; i++)
            {
                if (!values.TryGetValue(g.Signals[i], out double v)) continue;
                cells[g.Column + i] = Number(v);
                any = true;
            }

            if (!any) continue;
            line.Clear();
            line.Append(Seconds(frame.TimestampNs - c.TimeBase));
            for (int i = 1; i <= columns; i++) line.Append(sep).Append(cells[i]);
            writer.WriteLine(line.ToString());
            rows++;
        }

        return new SignalExportResult(read, rows, columns);
    }

    private static SignalExportResult WriteCsvLong(Context c, Stream stream)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
        char sep = c.Options.Separator;
        writer.WriteLine(string.Join(sep, "Time [s]", "Channel", "Message", "Signal", "Value", "Unit", "Value name"));
        long read = 0;
        long rows = 0;
        var line = new StringBuilder();
        foreach (CanFrame frame in c.Frames())
        {
            c.Token.ThrowIfCancellationRequested();
            read++;
            if (!Decodable(frame, c.Dbc, out DbcMessage? message) || !c.Groups.TryGetValue((frame.Channel, message), out Group? g)) continue;
            Dictionary<DbcSignal, double> values = Values(message, frame);
            string time = Seconds(frame.TimestampNs - c.TimeBase);
            foreach (DbcSignal s in g.Signals)
            {
                if (!values.TryGetValue(s, out double v)) continue;
                string? name = s.ValueType == SignalValueType.Integer ? s.Describe(s.ToRaw(v)) : null;
                line.Clear();
                line.Append(time).Append(sep)
                    .Append(frame.Channel.ToString(CultureInfo.InvariantCulture)).Append(sep)
                    .Append(Quote(message.Name, sep)).Append(sep)
                    .Append(Quote(s.Name, sep)).Append(sep)
                    .Append(Number(v)).Append(sep)
                    .Append(Quote(s.Unit, sep)).Append(sep)
                    .Append(Quote(name ?? string.Empty, sep));
                writer.WriteLine(line.ToString());
                rows++;
            }
        }

        return new SignalExportResult(read, rows, c.Order.Sum(g => g.Signals.Length));
    }

    /// <summary>
    /// One unsorted data group with 2-byte record IDs; each (channel, message) is a channel group whose record is
    /// the time (seconds as a 64-bit float) and one 64-bit float per signal. A signal missing from a frame
    /// (a multiplexed signal for another mux value) is written as NaN.
    /// </summary>
    private static SignalExportResult WriteMf4(Context c, Stream stream)
    {
        if (!stream.CanSeek) throw new ArgumentException("MF4 needs a seekable stream.", nameof(stream));
        if (c.Order.Count > ushort.MaxValue) throw new InvalidOperationException("Too many messages for one MF4 file.");
        long origin = stream.Position;
        var blocks = new List<MdfBlock>();
        DateTimeOffset start = c.Options.StartTime ?? DateTimeOffset.Now;
        MdfBlock hd = new("##HD", 6, HeaderData(start));
        MdfBlock fh = new("##FH", 2, HistoryData(DateTimeOffset.Now));
        MdfBlock fhComment = MdfBlock.Xml(
            "<FHcomment><TX>Signals decoded by CANbus Tool Box</TX><tool_id>CANbus Tool Box</tool_id>" +
            "<tool_vendor>CANbus Tool Box</tool_vendor><tool_version>0.1</tool_version></FHcomment>");
        fh.Links[1] = fhComment;
        hd.Links[1] = fh;
        byte[] dgData = new byte[8];
        dgData[0] = 2; // 2-byte record IDs
        MdfBlock dg = new("##DG", 4, dgData);
        hd.Links[0] = dg;
        blocks.AddRange([hd, fh, fhComment, dg]);

        MdfBlock? previous = null;
        ushort recordId = 0;
        foreach (Group g in c.Order)
        {
            g.RecordId = ++recordId;
            byte[] cgData = new byte[32];
            BinaryPrimitives.WriteUInt64LittleEndian(cgData, g.RecordId);
            BinaryPrimitives.WriteUInt32LittleEndian(cgData.AsSpan(24), (uint)(8 + 8 * g.Signals.Length));
            MdfBlock cg = new("##CG", 6, cgData);
            string acquisition = c.SeveralChannels ? string.Create(CultureInfo.InvariantCulture, $"{g.Message.Name} (channel {g.Channel})") : g.Message.Name;
            MdfBlock acqName = MdfBlock.Text(acquisition);
            cg.Links[2] = acqName;
            byte[] siData = new byte[8];
            siData[0] = Mdf.SourceBus;
            siData[1] = g.Message.IsLin ? Mdf.BusLin : Mdf.BusCan;
            MdfBlock si = new("##SI", 3, siData);
            MdfBlock siName = MdfBlock.Text(string.Create(CultureInfo.InvariantCulture, $"{(g.Message.IsLin ? "LIN" : "CAN")} {g.Channel}"));
            si.Links[0] = siName;
            si.Links[1] = siName;
            cg.Links[3] = si;
            blocks.AddRange([cg, acqName, si, siName]);

            MdfBlock time = Channel(blocks, "t", Mdf.Master, 0, "s", sync: true);
            cg.Links[1] = time;
            MdfBlock prevChannel = time;
            for (int i = 0; i < g.Signals.Length; i++)
            {
                MdfBlock cn = Channel(blocks, g.Signals[i].Name, Mdf.FixedLength, 8 + 8 * i, g.Signals[i].Unit);
                prevChannel.Links[0] = cn;
                prevChannel = cn;
            }

            g.CgBlock = cg;
            if (previous is null) dg.Links[1] = cg;
            else previous.Links[0] = cg;
            previous = cg;
        }

        long position = origin + Mdf.IdBlockSize;
        foreach (MdfBlock block in blocks)
        {
            block.Position = position;
            position += (block.Size + 7) / 8 * 8;
        }

        long dataBlock = position;
        dg.Links[2] = new MdfBlock("##DT", 0, []) { Position = dataBlock };
        stream.Position = origin;
        stream.Write(IdBlock());
        foreach (MdfBlock block in blocks)
        {
            Pad(stream, block.Position);
            block.WriteTo(stream);
        }

        Pad(stream, dataBlock);
        Span<byte> dtHeader = stackalloc byte[Mdf.HeaderSize];
        dtHeader.Clear();
        "##DT"u8.CopyTo(dtHeader);
        stream.Write(dtHeader); // length filled in at the end

        long read = 0;
        long rows = 0;
        byte[] record = new byte[2 + 8 + 8 * Math.Max(1, c.Order.Count == 0 ? 0 : c.Order.Max(g => g.Signals.Length))];
        // Not disposed: disposing a BufferedStream closes the stream under it, which is patched below.
        var buffered = new BufferedStream(stream, 1 << 16);
        {
            foreach (CanFrame frame in c.Frames())
            {
                c.Token.ThrowIfCancellationRequested();
                read++;
                if (!Decodable(frame, c.Dbc, out DbcMessage? message) || !c.Groups.TryGetValue((frame.Channel, message), out Group? g)) continue;
                Dictionary<DbcSignal, double> values = Values(message, frame);
                BinaryPrimitives.WriteUInt16LittleEndian(record, g.RecordId);
                BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(2), (frame.TimestampNs - c.TimeBase) / 1e9);
                for (int i = 0; i < g.Signals.Length; i++)
                {
                    double v = values.TryGetValue(g.Signals[i], out double x) ? x : double.NaN;
                    BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(10 + 8 * i), v);
                }

                buffered.Write(record, 0, 10 + 8 * g.Signals.Length);
                g.Count++;
                rows++;
            }

            buffered.Flush();
        }

        long end = stream.Position;
        WriteUInt64At(stream, dataBlock + 8, (ulong)(end - dataBlock));
        foreach (Group g in c.Order)
        {
            // cg_cycle_count follows the header, 6 links and the 8-byte record ID.
            WriteUInt64At(stream, g.CgBlock!.Position + Mdf.HeaderSize + 6 * 8 + 8, (ulong)g.Count);
        }

        stream.Position = end;
        stream.Flush();
        return new SignalExportResult(read, rows, c.Order.Sum(g => g.Signals.Length));
    }

    private static Dictionary<DbcSignal, double> Values(DbcMessage message, CanFrame frame)
    {
        var values = new Dictionary<DbcSignal, double>();
        foreach (DecodedSignal d in message.Decode(frame.Data.Span)) values[d.Signal] = d.Value;
        return values;
    }

    private static MdfBlock Channel(List<MdfBlock> blocks, string name, byte type, int byteOffset, string unit, bool sync = false)
    {
        byte[] data = new byte[72];
        data[0] = type;
        data[1] = sync ? (byte)1 : (byte)0;
        data[2] = Mdf.FloatLe;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)byteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 64);
        MdfBlock cn = new("##CN", 8, data);
        MdfBlock tx = MdfBlock.Text(name);
        cn.Links[2] = tx;
        blocks.AddRange([cn, tx]);
        if (unit.Length > 0)
        {
            MdfBlock md = MdfBlock.Text(unit);
            cn.Links[6] = md;
            blocks.Add(md);
        }

        return cn;
    }

    private static string Seconds(long ns) => (ns / 1e9).ToString("0.000000", CultureInfo.InvariantCulture);

    private static string Number(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string Quote(string text, char sep) =>
        text.IndexOfAny([sep, '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;

    private static byte[] IdBlock()
    {
        byte[] id = new byte[Mdf.IdBlockSize];
        Encoding.ASCII.GetBytes("MDF     ", id.AsSpan(0, 8));
        Encoding.ASCII.GetBytes("4.10    ", id.AsSpan(8, 8));
        Encoding.ASCII.GetBytes("CTBox   ", id.AsSpan(16, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(28), 410);
        return id;
    }

    private static byte[] HeaderData(DateTimeOffset start)
    {
        byte[] data = new byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(data, (start.UtcTicks - DateTime.UnixEpoch.Ticks) * 100);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(8), (short)start.Offset.TotalMinutes);
        data[12] = 0x02; // time zone and DST offsets are valid
        return data;
    }

    private static byte[] HistoryData(DateTimeOffset when)
    {
        byte[] data = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(data, (when.UtcTicks - DateTime.UnixEpoch.Ticks) * 100);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(8), (short)when.Offset.TotalMinutes);
        data[12] = 0x02;
        return data;
    }

    private static void Pad(Stream stream, long position)
    {
        if (stream.Position < position) stream.Write(new byte[position - stream.Position]);
        stream.Position = position;
    }

    private static void WriteUInt64At(Stream stream, long position, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        stream.Position = position;
        stream.Write(buffer);
    }

    private sealed class Group(int channel, DbcMessage message, DbcSignal[] signals)
    {
        public int Channel { get; } = channel;
        public DbcMessage Message { get; } = message;
        public DbcSignal[] Signals { get; } = signals;
        public int Column { get; set; }
        public ushort RecordId { get; set; }
        public long Count { get; set; }
        public MdfBlock? CgBlock { get; set; }
    }

    private sealed record Context(
        Func<IEnumerable<CanFrame>> Frames,
        DbcSet Dbc,
        Dictionary<(int Channel, DbcMessage Message), Group> Groups,
        List<Group> Order,
        bool SeveralChannels,
        long TimeBase,
        SignalExportOptions Options,
        CancellationToken Token);
}
