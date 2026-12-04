using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>
/// ASAM MDF 4.1 bus logging (.mf4), the layout CANape, CANoe, asammdf and most data loggers use:
/// one data group whose channel groups are named after the frame type (CAN_DataFrame, CAN_RemoteFrame,
/// CAN_ErrorFrame, LIN_Frame, LIN errors), each with a time master channel and a composed channel whose
/// children are named <c>CAN_DataFrame.ID</c>, <c>CAN_DataFrame.DataBytes</c> and so on.
/// </summary>
internal static class Mdf
{
    public const int IdBlockSize = 64;
    public const int HeaderSize = 24;

    // cn_type
    public const byte FixedLength = 0;
    public const byte VariableLength = 1;
    public const byte Master = 2;
    public const byte VirtualMaster = 3;

    // cn_data_type
    public const byte UIntLe = 0;
    public const byte UIntBe = 1;
    public const byte IntLe = 2;
    public const byte IntBe = 3;
    public const byte FloatLe = 4;
    public const byte FloatBe = 5;
    public const byte ByteArray = 10;

    // cg_flags
    public const ushort VlsdGroup = 0x0001;
    public const ushort BusEvent = 0x0002;
    public const ushort PlainBusEvent = 0x0004;

    // si_type / si_bus_type
    public const byte SourceBus = 2;
    public const byte BusCan = 2;
    public const byte BusLin = 3;

    public static string ReadId(ReadOnlySpan<byte> header) => Encoding.ASCII.GetString(header[..4]);
}

/// <summary>A block to write: links to other blocks are resolved to file offsets when the file is laid out.</summary>
internal sealed class MdfBlock(string id, int linkCount, byte[] data)
{
    public string Id { get; } = id;
    public MdfBlock?[] Links { get; } = new MdfBlock?[linkCount];
    public byte[] Data { get; } = data;
    public long Position { get; set; }
    public long Size => Mdf.HeaderSize + 8L * Links.Length + Data.Length;

    public static MdfBlock Text(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        byte[] data = new byte[(utf8.Length + 1 + 7) / 8 * 8]; // zero-terminated, padded to 8 bytes
        utf8.CopyTo(data, 0);
        return new MdfBlock("##TX", 0, data);
    }

    public static MdfBlock Xml(string xml)
    {
        MdfBlock block = Text(xml);
        return new MdfBlock("##MD", 0, block.Data);
    }

    public void WriteTo(Stream stream)
    {
        Span<byte> header = stackalloc byte[Mdf.HeaderSize];
        header.Clear();
        Encoding.ASCII.GetBytes(Id, header);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)Size);
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], (ulong)Links.Length);
        stream.Write(header);
        Span<byte> link = stackalloc byte[8];
        foreach (MdfBlock? target in Links)
        {
            BinaryPrimitives.WriteInt64LittleEndian(link, target?.Position ?? 0);
            stream.Write(link);
        }

        stream.Write(Data);
    }
}

/// <summary>
/// Writes MF4 bus logging for CAN, CAN FD and LIN. Every frame type has its own channel group in one data
/// group (records carry a 1-byte record ID), timestamps are seconds since the start time in the header as
/// 64-bit floats, and CAN data bytes are a fixed 64-byte array with <c>DataLength</c> giving the valid count.
/// The file is marked unfinished while it is written, so a reader can still recover it after a crash.
/// CAN XL frames and bare LIN headers are left out. The stream must be seekable.
/// </summary>
public sealed class Mf4LogWriter : ILogWriter
{
    private readonly Stream _stream;
    private readonly LogWriterOptions _options;
    private readonly Dictionary<Mf4Group.Kind, Mf4Group> _groups;
    private readonly long _dataBlockPosition;
    private readonly byte[] _record = new byte[1 + Mf4Group.MaxRecordSize];
    private bool _disposed;

    public Mf4LogWriter(Stream stream, LogWriterOptions options)
    {
        if (!stream.CanSeek) throw new ArgumentException("MF4 needs a seekable stream.", nameof(stream));
        _stream = stream;
        _options = options;
        IReadOnlyList<Mf4Group> groups = Mf4Group.CreateAll();
        _groups = groups.ToDictionary(g => g.Type);

        var blocks = new List<MdfBlock>();
        MdfBlock hd = new("##HD", 6, HeaderData(options.StartTime));
        MdfBlock fh = new("##FH", 2, HistoryData(DateTimeOffset.Now));
        MdfBlock fhComment = MdfBlock.Xml(
            "<FHcomment><TX>Recorded by CANbus Tool Box</TX><tool_id>CANbus Tool Box</tool_id>" +
            "<tool_vendor>CANbus Tool Box</tool_vendor><tool_version>0.1</tool_version></FHcomment>");
        fh.Links[1] = fhComment;
        hd.Links[1] = fh;
        byte[] dgData = new byte[8];
        dgData[0] = 1; // 1-byte record IDs: the groups share one data block
        MdfBlock dg = new("##DG", 4, dgData);
        hd.Links[0] = dg;
        blocks.AddRange([hd, fh, fhComment, dg]);

        MdfBlock? previousGroup = null;
        foreach (Mf4Group group in groups)
        {
            MdfBlock cg = group.BuildBlocks(blocks);
            if (previousGroup is null) dg.Links[1] = cg;
            else previousGroup.Links[0] = cg;
            previousGroup = cg;
        }

        // Lay out: ID block, then every block in order, 8-byte aligned; the data block comes last and grows.
        long position = Mdf.IdBlockSize;
        foreach (MdfBlock block in blocks)
        {
            block.Position = position;
            position += (block.Size + 7) / 8 * 8;
        }

        _dataBlockPosition = position;
        foreach (Mf4Group group in groups) group.Locate();
        dg.Links[2] = new MdfBlock("##DT", 0, []) { Position = _dataBlockPosition };

        _stream.Write(IdBlock(finished: false));
        foreach (MdfBlock block in blocks)
        {
            _stream.Position = block.Position;
            block.WriteTo(_stream);
        }

        Pad(_stream, _dataBlockPosition);
        _stream.Position = _dataBlockPosition;
        Span<byte> dt = stackalloc byte[Mdf.HeaderSize];
        dt.Clear();
        "##DT"u8.CopyTo(dt);
        BinaryPrimitives.WriteUInt64LittleEndian(dt[8..], Mdf.HeaderSize); // completed on close
        _stream.Write(dt);
    }

    public long Written { get; private set; }

    public long Skipped { get; private set; }

    public void Write(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Mf4Group.Kind? kind = Mf4Group.KindOf(frame);
        if (kind is null)
        {
            Skipped++;
            return;
        }

        Mf4Group group = _groups[kind.Value];
        Span<byte> record = _record.AsSpan(0, 1 + group.RecordSize);
        record.Clear();
        record[0] = group.RecordId;
        BinaryPrimitives.WriteDoubleLittleEndian(record[1..], _options.OffsetNs(frame) / 1e9);
        group.Encode(frame, record[(1 + Mf4Group.TimeSize)..]);
        _stream.Write(record);
        group.Count++;
        Written++;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        long end = _stream.Position;
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, (ulong)(end - _dataBlockPosition));
        _stream.Position = _dataBlockPosition + 8;
        _stream.Write(buffer);
        foreach (Mf4Group group in _groups.Values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, (ulong)group.Count);
            _stream.Position = group.CycleCountPosition;
            _stream.Write(buffer);
        }

        _stream.Position = 0;
        _stream.Write(IdBlock(finished: true));
        _stream.Position = end;
        _stream.Flush();
        _stream.Dispose();
    }

    private static byte[] IdBlock(bool finished)
    {
        byte[] id = new byte[Mdf.IdBlockSize];
        Encoding.ASCII.GetBytes(finished ? "MDF     " : "UnFinMF ", id.AsSpan(0, 8));
        Encoding.ASCII.GetBytes("4.10    ", id.AsSpan(8, 8));
        Encoding.ASCII.GetBytes("CTBox   ", id.AsSpan(16, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(28), 410);
        // Unfinished: cycle counters (bit 0) and the length of the last DT block (bit 2) need fixing.
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(60), finished ? (ushort)0 : (ushort)0x0005);
        return id;
    }

    private static byte[] HeaderData(DateTimeOffset start)
    {
        byte[] data = new byte[32];
        long ns = (start.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;
        BinaryPrimitives.WriteInt64LittleEndian(data, ns);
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
        if (stream.Length < position) stream.SetLength(position);
    }
}

/// <summary>One channel group of the bus logging layout: its record and its channels.</summary>
internal sealed class Mf4Group
{
    public const int TimeSize = 8;
    public const int MaxRecordSize = TimeSize + 16 + CanFrame.MaxFdLength;

    public enum Kind : byte
    {
        CanData = 1,
        CanRemote = 2,
        CanError = 3,
        LinFrame = 4,
        LinChecksumError = 5,
        LinTransmissionError = 6,
        LinReceiveError = 7,
    }

    private readonly List<Field> _fields;

    private Mf4Group(Kind type, string name, bool lin, int payloadSize, List<Field> fields)
    {
        Type = type;
        Name = name;
        IsLin = lin;
        PayloadSize = payloadSize;
        _fields = fields;
    }

    public Kind Type { get; }
    public string Name { get; }
    public bool IsLin { get; }
    public byte RecordId => (byte)Type;

    /// <summary>Bytes after the timestamp.</summary>
    public int PayloadSize { get; }
    public int RecordSize => TimeSize + PayloadSize;
    public long Count { get; set; }
    public long CycleCountPosition { get; private set; }

    private sealed record Field(string Name, byte DataType, int ByteOffset, int BitOffset, int BitCount);

    // Byte offsets are within the payload (after the 8-byte timestamp).
    private static List<Field> CanFields(bool data, int dataBytes) =>
    [
        new("BusChannel", Mdf.UIntLe, 0, 0, 8),
        new("ID", Mdf.UIntLe, 1, 0, 29),
        new("IDE", Mdf.UIntLe, 4, 7, 1),
        new("DLC", Mdf.UIntLe, 5, 0, 4),
        new("DataLength", Mdf.UIntLe, 6, 0, 8),
        new("Dir", Mdf.UIntLe, 7, 0, 1),
        .. data ? (List<Field>)
        [
            new("EDL", Mdf.UIntLe, 7, 2, 1),
            new("BRS", Mdf.UIntLe, 7, 3, 1),
            new("ESI", Mdf.UIntLe, 7, 4, 1),
        ] : [],
        .. dataBytes > 0 ? (List<Field>)[new("DataBytes", Mdf.ByteArray, 8, 0, dataBytes * 8)] : [],
    ];

    private static List<Field> LinFields(bool frame) =>
    [
        new("BusChannel", Mdf.UIntLe, 0, 0, 8),
        new("ID", Mdf.UIntLe, 1, 0, 6),
        new("Dir", Mdf.UIntLe, 2, 0, 1),
        .. frame ? (List<Field>)
        [
            new("DataLength", Mdf.UIntLe, 3, 0, 8),
            new("ChecksumModel", Mdf.UIntLe, 4, 0, 8),
            new("Checksum", Mdf.UIntLe, 5, 0, 8),
            new("DataBytes", Mdf.ByteArray, 8, 0, 64),
        ] : [],
    ];

    /// <summary>A fresh set of groups for one file (each counts its own records).</summary>
    public static IReadOnlyList<Mf4Group> CreateAll() =>
    [
        new(Kind.CanData, "CAN_DataFrame", false, 8 + CanFrame.MaxFdLength, CanFields(true, CanFrame.MaxFdLength)),
        new(Kind.CanRemote, "CAN_RemoteFrame", false, 8, CanFields(false, 0)),
        new(Kind.CanError, "CAN_ErrorFrame", false, 16, CanFields(false, 8)),
        new(Kind.LinFrame, "LIN_Frame", true, 16, LinFields(true)),
        new(Kind.LinChecksumError, "LIN_ChecksumError", true, 8, LinFields(false)),
        new(Kind.LinTransmissionError, "LIN_TransmissionError", true, 8, LinFields(false)),
        new(Kind.LinReceiveError, "LIN_ReceiveError", true, 8, LinFields(false)),
    ];

    public static Kind? KindOf(CanFrame f) => f.Format switch
    {
        FrameFormat.Lin when f.IsError => f.LinErrorKind switch
        {
            LinError.Checksum => Kind.LinChecksumError,
            LinError.NoResponse => Kind.LinTransmissionError,
            _ => Kind.LinReceiveError,
        },
        FrameFormat.Lin when f.IsRemote => null, // a bare header the tool sent; the answer (or its error) is logged
        FrameFormat.Lin => Kind.LinFrame,
        FrameFormat.Xl => null,
        _ when f.IsError => Kind.CanError,
        _ when f.IsRemote => Kind.CanRemote,
        _ => Kind.CanData,
    };

    public void Encode(CanFrame f, Span<byte> p)
    {
        p[0] = (byte)Math.Clamp(f.Channel, 0, 255);
        bool tx = f.Direction != FrameDirection.Rx;
        if (IsLin)
        {
            p[1] = (byte)f.Id;
            p[2] = tx ? (byte)1 : (byte)0;
            if (Type == Kind.LinFrame)
            {
                p[3] = (byte)f.Length;
                p[4] = f.Flags.HasFlag(FrameFlags.LinClassicChecksum) ? (byte)0 : (byte)1; // 0 classic, 1 enhanced
                p[5] = LinBus.Checksum(f);
                f.Data.Span.CopyTo(p[8..]);
            }

            return;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(p[1..], f.Id | (f.IsExtended ? 0x8000_0000u : 0));
        p[5] = (byte)f.Dlc;
        p[6] = (byte)f.Length;
        p[7] = (byte)((tx ? 1 : 0)
            | (f.Format == FrameFormat.Fd ? 1 << 2 : 0)
            | (f.BitRateSwitch ? 1 << 3 : 0)
            | (f.ErrorStateIndicator ? 1 << 4 : 0));
        if (Type != Kind.CanRemote) f.Data.Span[..Math.Min(f.Length, PayloadSize - 8)].CopyTo(p[8..]);
    }

    /// <summary>Makes this group's CG block and everything it links to, adding them to <paramref name="blocks"/>.</summary>
    public MdfBlock BuildBlocks(List<MdfBlock> blocks)
    {
        byte[] cgData = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(cgData, RecordId);
        BinaryPrimitives.WriteUInt16LittleEndian(cgData.AsSpan(16), Mdf.BusEvent | Mdf.PlainBusEvent);
        BinaryPrimitives.WriteUInt16LittleEndian(cgData.AsSpan(18), '.');
        BinaryPrimitives.WriteUInt32LittleEndian(cgData.AsSpan(24), (uint)RecordSize);
        MdfBlock cg = new("##CG", 6, cgData);
        MdfBlock acqName = MdfBlock.Text(Name);
        cg.Links[2] = acqName;

        byte[] siData = new byte[8];
        siData[0] = Mdf.SourceBus;
        siData[1] = IsLin ? Mdf.BusLin : Mdf.BusCan;
        MdfBlock si = new("##SI", 3, siData);
        MdfBlock siName = MdfBlock.Text(IsLin ? "LIN" : "CAN");
        si.Links[0] = siName;
        si.Links[1] = siName;
        cg.Links[3] = si;

        blocks.AddRange([cg, acqName, si, siName]);

        MdfBlock time = Channel(blocks, "Timestamp", Mdf.Master, Mdf.FloatLe, 0, 0, 64, sync: true, unit: "s");
        cg.Links[1] = time;
        MdfBlock composed = Channel(blocks, Name, Mdf.FixedLength, Mdf.ByteArray, TimeSize, 0, PayloadSize * 8);
        time.Links[0] = composed;
        MdfBlock? previous = null;
        foreach (Field field in _fields)
        {
            MdfBlock child = Channel(blocks, $"{Name}.{field.Name}", Mdf.FixedLength, field.DataType, TimeSize + field.ByteOffset, field.BitOffset, field.BitCount);
            if (previous is null) composed.Links[1] = child;
            else previous.Links[0] = child;
            previous = child;
        }

        _cgBlock = cg;
        return cg;
    }

    private MdfBlock? _cgBlock;

    /// <summary>Called after layout, when block positions are known: cg_cycle_count follows the header, 6 links and the record ID.</summary>
    public void Locate() => CycleCountPosition = _cgBlock!.Position + Mdf.HeaderSize + 6 * 8 + 8;

    private static MdfBlock Channel(List<MdfBlock> blocks, string name, byte type, byte dataType, int byteOffset, int bitOffset, int bitCount, bool sync = false, string? unit = null)
    {
        byte[] data = new byte[72];
        data[0] = type;
        data[1] = sync ? (byte)1 : (byte)0;
        data[2] = dataType;
        data[3] = (byte)bitOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)byteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)bitCount);
        MdfBlock cn = new("##CN", 8, data);
        MdfBlock tx = MdfBlock.Text(name);
        cn.Links[2] = tx;
        blocks.AddRange([cn, tx]);
        if (unit is not null)
        {
            MdfBlock md = MdfBlock.Text(unit);
            cn.Links[6] = md;
            blocks.Add(md);
        }

        return cn;
    }
}

/// <summary>
/// Reads MF4 bus logging: CAN_DataFrame, CAN_RemoteFrame, CAN_ErrorFrame and LIN_Frame groups (plus LIN error
/// groups), sorted or unsorted, in DT, DZ (deflate, also transposed) or DL/HL lists, with data bytes either in
/// the record or variable-length in an SD block or a VLSD channel group. Groups of other kinds are skipped.
/// </summary>
public sealed class Mf4LogReader : ILogReader
{
    private readonly Stream _stream;

    public Mf4LogReader(Stream stream)
    {
        if (!stream.CanSeek) throw new ArgumentException("MF4 needs a seekable stream.", nameof(stream));
        _stream = stream;
        Span<byte> id = stackalloc byte[Mdf.IdBlockSize];
        _stream.Position = 0;
        _stream.ReadExactly(id);
        string file = Encoding.ASCII.GetString(id[..8]);
        if (file is not ("MDF     " or "UnFinMF ")) throw new InvalidDataException("This is not an MDF file.");
        Version = BinaryPrimitives.ReadUInt16LittleEndian(id[28..]);
        if (Version < 400) throw new InvalidDataException($"MDF version {Version / 100.0:0.00} is not supported; only MDF 4.");
        Unfinished = file == "UnFinMF ";
    }

    public int Version { get; }

    /// <summary>The writer did not close the file (for example, it crashed); frames are read as far as they go.</summary>
    public bool Unfinished { get; }

    public DateTimeOffset? StartTime { get; private set; }

    public void Dispose() => _stream.Dispose();

    public IEnumerable<CanFrame> ReadFrames()
    {
        Block hd = ReadBlock(Mdf.IdBlockSize);
        if (hd.Id != "##HD") throw new InvalidDataException("The MDF header block is missing.");
        StartTime = ReadStartTime(hd.Data);

        var frames = new List<CanFrame>();
        for (long dgAt = hd.Link(0); dgAt != 0;)
        {
            Block dg = ReadBlock(dgAt);
            frames.AddRange(ReadDataGroup(dg));
            dgAt = dg.Link(0);
        }

        // Each data group is in time order already; several need a merge. OrderBy keeps equal times in file order.
        return frames.OrderBy(f => f.TimestampNs).ToList();
    }

    private static DateTimeOffset? ReadStartTime(byte[] hd)
    {
        if (hd.Length < 13) return null;
        long ns = BinaryPrimitives.ReadInt64LittleEndian(hd);
        if (ns <= 0) return null;
        var utc = new DateTimeOffset(DateTime.UnixEpoch.AddTicks(ns / 100), TimeSpan.Zero);
        bool offsetsValid = (hd[12] & 0x02) != 0;
        if (!offsetsValid) return utc.ToLocalTime();
        int minutes = BinaryPrimitives.ReadInt16LittleEndian(hd.AsSpan(8)) + BinaryPrimitives.ReadInt16LittleEndian(hd.AsSpan(10));
        return minutes is > -900 and < 900 ? utc.ToOffset(TimeSpan.FromMinutes(minutes)) : utc;
    }

    private IEnumerable<CanFrame> ReadDataGroup(Block dg)
    {
        int recordIdSize = dg.Data[0];
        var groups = new List<GroupReader>();
        for (long cgAt = dg.Link(1); cgAt != 0;)
        {
            Block cg = ReadBlock(cgAt);
            groups.Add(new GroupReader(this, cg));
            cgAt = cg.Link(0);
        }

        byte[] data = ReadDataChain(dg.Link(2));
        var byRecordId = groups.ToDictionary(g => g.RecordId);
        foreach (GroupReader group in groups) group.Bind(byRecordId);
        var result = new List<CanFrame>();

        // VLSD groups first: their records hold the bytes other groups point at by offset.
        if (recordIdSize == 0)
        {
            GroupReader? only = groups.FirstOrDefault();
            if (only is null || only.IsVlsd) return result;
            for (int pos = 0; pos + only.RecordSize <= data.Length; pos += only.RecordSize)
            {
                if (only.Decode(data.AsSpan(pos, only.RecordSize)) is CanFrame f) result.Add(f);
            }

            return result;
        }

        var fixedRecords = new List<(GroupReader Group, int Offset)>();
        for (int pos = 0; pos + recordIdSize <= data.Length;)
        {
            ulong id = ReadUInt(data.AsSpan(pos, recordIdSize));
            pos += recordIdSize;
            if (!byRecordId.TryGetValue(id, out GroupReader? group)) break; // unknown record: the layout cannot be followed further
            if (group.IsVlsd)
            {
                if (pos + 4 > data.Length) break;
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                if (pos + 4 + length > data.Length) break;
                group.AddVlsd(data.AsSpan(pos, 4 + length));
                pos += 4 + length;
            }
            else
            {
                if (pos + group.RecordSize > data.Length) break;
                fixedRecords.Add((group, pos));
                pos += group.RecordSize;
            }
        }

        foreach ((GroupReader group, int offset) in fixedRecords)
        {
            if (group.Decode(data.AsSpan(offset, group.RecordSize)) is CanFrame f) result.Add(f);
        }

        return result;
    }

    private static ulong ReadUInt(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        for (int i = bytes.Length - 1; i >= 0; i--) v = (v << 8) | bytes[i];
        return v;
    }

    /// <summary>The bytes of a data link: DT/SD/RD, DZ, DL list or HL header, concatenated.</summary>
    internal byte[] ReadDataChain(long at)
    {
        if (at == 0) return [];
        using var all = new MemoryStream();
        AppendData(at, all);
        return all.ToArray();
    }

    private void AppendData(long at, MemoryStream output)
    {
        Block block = ReadBlock(at);
        switch (block.Id)
        {
            case "##DT" or "##SD" or "##RD" or "##DV":
                output.Write(block.Data);
                break;
            case "##DZ":
                output.Write(Inflate(block.Data));
                break;
            case "##HL":
                for (long dl = block.Link(0); dl != 0;)
                {
                    dl = AppendList(dl, output);
                }

                break;
            case "##DL":
                for (long dl = at; dl != 0;)
                {
                    dl = AppendList(dl, output);
                }

                break;
            default:
                throw new InvalidDataException($"Unexpected {block.Id} block where data was expected.");
        }
    }

    private long AppendList(long at, MemoryStream output)
    {
        Block dl = ReadBlock(at);
        for (int i = 1; i < dl.LinkCount; i++)
        {
            long item = dl.Link(i);
            if (item != 0) AppendData(item, output);
        }

        return dl.Link(0);
    }

    /// <summary>A DZ block: original block type, zip type (0 deflate, 1 transposition + deflate), parameter, sizes, data.</summary>
    private static byte[] Inflate(byte[] dz)
    {
        byte zipType = dz[2];
        uint parameter = BinaryPrimitives.ReadUInt32LittleEndian(dz.AsSpan(4));
        long originalSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(dz.AsSpan(8));
        long compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(dz.AsSpan(16));
        using var input = new MemoryStream(dz, 24, (int)Math.Min(compressedSize, dz.Length - 24));
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        byte[] plain = new byte[originalSize];
        zlib.ReadExactly(plain);
        if (zipType != 1 || parameter <= 1) return plain;

        // Transposed: the bytes of each column of 'parameter'-byte records were stored one after another.
        int columns = (int)parameter;
        int rows = (int)(originalSize / columns);
        byte[] result = new byte[originalSize];
        for (int c = 0; c < columns; c++)
        {
            for (int r = 0; r < rows; r++) result[r * columns + c] = plain[c * rows + r];
        }

        Array.Copy(plain, rows * columns, result, rows * columns, originalSize - rows * columns);
        return result;
    }

    internal string ReadText(long at)
    {
        if (at == 0) return string.Empty;
        Block block = ReadBlock(at);
        int end = Array.IndexOf(block.Data, (byte)0);
        return Encoding.UTF8.GetString(block.Data, 0, end < 0 ? block.Data.Length : end).Trim();
    }

    internal Block ReadBlock(long at)
    {
        if (at <= 0 || at + Mdf.HeaderSize > _stream.Length) throw new InvalidDataException($"Link to 0x{at:X} points outside the file.");
        Span<byte> header = stackalloc byte[Mdf.HeaderSize];
        _stream.Position = at;
        _stream.ReadExactly(header);
        string id = Mdf.ReadId(header);
        if (!id.StartsWith("##", StringComparison.Ordinal)) throw new InvalidDataException($"No MDF block at 0x{at:X}.");
        long length = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
        long linkCount = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[16..]);

        // An unfinished file may still say its last DT block is empty; take what is there.
        if (id == "##DT" && Unfinished) length = Math.Max(length, _stream.Length - at);
        length = Math.Min(length, _stream.Length - at);
        if (length < Mdf.HeaderSize + linkCount * 8 || length > int.MaxValue) throw new InvalidDataException($"Bad {id} block at 0x{at:X}.");
        byte[] body = new byte[length - Mdf.HeaderSize];
        _stream.ReadExactly(body);
        long[] links = new long[linkCount];
        for (int i = 0; i < linkCount; i++) links[i] = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(i * 8));
        return new Block(id, links, body[(int)(linkCount * 8)..]);
    }

    internal sealed record Block(string Id, long[] Links, byte[] Data)
    {
        public int LinkCount => Links.Length;
        public long Link(int index) => index < Links.Length ? Links[index] : 0;
    }

    internal sealed record Channel(string Name, byte Type, byte DataType, int ByteOffset, int BitOffset, int BitCount, long DataLink, double? Offset, double? Factor)
    {
        /// <summary>The raw value as an unsigned integer (little- or big-endian bit field).</summary>
        public ulong ReadUInt(ReadOnlySpan<byte> record)
        {
            int bytes = (BitOffset + BitCount + 7) / 8;
            if (ByteOffset + bytes > record.Length || bytes > 8) return 0;
            ReadOnlySpan<byte> raw = record.Slice(ByteOffset, bytes);
            ulong v = 0;
            if (DataType is Mdf.UIntBe or Mdf.IntBe)
            {
                foreach (byte b in raw) v = (v << 8) | b;
                v >>= (bytes * 8) - BitOffset - BitCount; // big-endian bit offsets count from the last byte's LSB
            }
            else
            {
                for (int i = bytes - 1; i >= 0; i--) v = (v << 8) | raw[i];
                v >>= BitOffset;
            }

            return BitCount >= 64 ? v : v & ((1UL << BitCount) - 1);
        }

        public double ReadNumber(ReadOnlySpan<byte> record)
        {
            double value;
            if (DataType is Mdf.FloatLe or Mdf.FloatBe && BitCount is 32 or 64)
            {
                ReadOnlySpan<byte> raw = record.Slice(ByteOffset, BitCount / 8);
                value = (DataType, BitCount) switch
                {
                    (Mdf.FloatLe, 64) => BinaryPrimitives.ReadDoubleLittleEndian(raw),
                    (Mdf.FloatBe, 64) => BinaryPrimitives.ReadDoubleBigEndian(raw),
                    (Mdf.FloatLe, _) => BinaryPrimitives.ReadSingleLittleEndian(raw),
                    _ => BinaryPrimitives.ReadSingleBigEndian(raw),
                };
            }
            else if (DataType is Mdf.IntLe or Mdf.IntBe)
            {
                ulong u = ReadUInt(record);
                int shift = 64 - BitCount;
                value = (long)(u << shift) >> shift;
            }
            else
            {
                value = ReadUInt(record);
            }

            return (Offset ?? 0) + (Factor ?? 1) * value;
        }
    }

    /// <summary>One channel group: finds the bus-logging channels by name and turns records into frames.</summary>
    private sealed class GroupReader
    {
        private readonly Mf4LogReader _reader;
        private readonly string _name = string.Empty;
        private readonly Channel? _time;
        private readonly Dictionary<string, Channel> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<long, byte[]> _sdCache = [];
        private readonly List<long>? _vlsdOffsets;
        private readonly MemoryStream? _vlsdStream;
        private GroupReader? _vlsdTarget;

        public GroupReader(Mf4LogReader reader, Block cg)
        {
            _reader = reader;
            RecordId = BinaryPrimitives.ReadUInt64LittleEndian(cg.Data);
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cg.Data.AsSpan(16));
            IsVlsd = (flags & Mdf.VlsdGroup) != 0;
            uint dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(cg.Data.AsSpan(24));
            uint invalBytes = BinaryPrimitives.ReadUInt32LittleEndian(cg.Data.AsSpan(28));
            RecordSize = (int)(dataBytes + invalBytes);
            if (IsVlsd)
            {
                _vlsdStream = new MemoryStream();
                _vlsdOffsets = [];
                return;
            }

            // The frame type comes from the channel names (CAN_DataFrame.ID …); the acquisition name is only a fallback.
            string? fromChannels = null;
            foreach (Channel channel in ReadChannels(cg.Link(1)))
            {
                if (channel.Type is Mdf.Master or Mdf.VirtualMaster && _time is null)
                {
                    _time = channel;
                    continue;
                }

                int dot = channel.Name.LastIndexOf('.');
                if (dot < 0)
                {
                    if (IsFrameTypeName(channel.Name)) fromChannels ??= channel.Name;
                    continue;
                }

                if (IsFrameTypeName(channel.Name[..dot])) fromChannels ??= channel.Name[..dot];
                _byName.TryAdd(channel.Name[(dot + 1)..], channel);
            }

            _name = fromChannels ?? reader.ReadText(cg.Link(2));

            if (_byName.TryGetValue("DataBytes", out Channel? bytes) && bytes.Type == Mdf.VariableLength && bytes.DataLink != 0)
            {
                Block target = reader.ReadBlock(bytes.DataLink);
                if (target.Id == "##CG") VlsdRecordId = BinaryPrimitives.ReadUInt64LittleEndian(target.Data);
            }
        }

        public ulong RecordId { get; }
        public bool IsVlsd { get; }
        public int RecordSize { get; }
        public ulong? VlsdRecordId { get; }

        public void AddVlsd(ReadOnlySpan<byte> lengthAndBytes)
        {
            _vlsdOffsets!.Add(_vlsdStream!.Position);
            _vlsdStream.Write(lengthAndBytes);
        }

        public byte[]? VlsdAt(ulong offset)
        {
            if (_vlsdStream is null || (long)offset + 4 > _vlsdStream.Length) return null;
            byte[] buffer = _vlsdStream.GetBuffer();
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan((int)offset));
            if ((long)offset + 4 + length > _vlsdStream.Length) return null;
            return buffer.AsSpan((int)offset + 4, length).ToArray();
        }

        private static bool IsFrameTypeName(string name) =>
            name.StartsWith("CAN_", StringComparison.Ordinal) || name.StartsWith("CANFD_", StringComparison.Ordinal) || name.StartsWith("LIN_", StringComparison.Ordinal);

        private IEnumerable<Channel> ReadChannels(long at)
        {
            for (long cnAt = at; cnAt != 0;)
            {
                Block cn = _reader.ReadBlock(cnAt);
                yield return ToChannel(cn);
                // Composed channels: the children follow the composition link.
                long composition = cn.Link(1);
                if (composition != 0)
                {
                    Block child = _reader.ReadBlock(composition);
                    if (child.Id == "##CN")
                    {
                        foreach (Channel c in ReadChannels(composition)) yield return c;
                    }
                }

                cnAt = cn.Link(0);
            }
        }

        private Channel ToChannel(Block cn)
        {
            byte[] d = cn.Data;
            string name = _reader.ReadText(cn.Link(2));
            (double? offset, double? factor) = ReadLinearConversion(cn.Link(4));
            return new Channel(name, d[0], d[2], (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4)), d[3],
                (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8)), cn.Link(5), offset, factor);
        }

        /// <summary>A CC block of type 1 (linear: phys = a + b·raw) as offset and factor; other conversions are ignored.</summary>
        private (double?, double?) ReadLinearConversion(long at)
        {
            if (at == 0) return (null, null);
            Block cc = _reader.ReadBlock(at);
            if (cc.Id != "##CC" || cc.Data.Length < 24 || cc.Data[0] != 1) return (null, null);
            // cc_type, precision, flags(2), ref count(2), val count(2), phy min, phy max, then values.
            int valuesAt = 24;
            if (cc.Data.Length < valuesAt + 16) return (null, null);
            return (BinaryPrimitives.ReadDoubleLittleEndian(cc.Data.AsSpan(valuesAt)), BinaryPrimitives.ReadDoubleLittleEndian(cc.Data.AsSpan(valuesAt + 8)));
        }

        private ulong Get(string name, ReadOnlySpan<byte> record, ulong fallback = 0) =>
            _byName.TryGetValue(name, out Channel? c) ? c.ReadUInt(record) : fallback;

        private byte[] Bytes(ReadOnlySpan<byte> record, int length)
        {
            if (!_byName.TryGetValue("DataBytes", out Channel? c)) return [];
            if (c.Type == Mdf.VariableLength)
            {
                ulong offset = c.ReadUInt(record);
                byte[]? vlsd = null;
                if (VlsdRecordId is not null) vlsd = _vlsdTarget?.VlsdAt(offset);
                else if (c.DataLink != 0) vlsd = SdAt(c.DataLink, offset);
                return vlsd is null ? [] : vlsd[..Math.Min(length < 0 ? vlsd.Length : length, vlsd.Length)];
            }

            int available = Math.Min(c.BitCount / 8, record.Length - c.ByteOffset);
            if (available <= 0) return [];
            int n = length < 0 ? available : Math.Min(length, available);
            return record.Slice(c.ByteOffset, n).ToArray();
        }

        private byte[]? SdAt(long link, ulong offset)
        {
            if (!_sdCache.TryGetValue(link, out byte[]? sd))
            {
                sd = _reader.ReadDataChain(link);
                _sdCache[link] = sd;
            }

            if ((long)offset + 4 > sd.Length) return null;
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan((int)offset));
            return (long)offset + 4 + length > sd.Length ? null : sd.AsSpan((int)offset + 4, length).ToArray();
        }

        public void Bind(IReadOnlyDictionary<ulong, GroupReader> groups)
        {
            if (VlsdRecordId is ulong id) _vlsdTarget = groups.GetValueOrDefault(id);
        }

        public CanFrame? Decode(ReadOnlySpan<byte> record)
        {
            if (_time is null || _name.Length == 0) return null;
            double seconds = _time.ReadNumber(record);
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return null;
            int channel = (int)Get("BusChannel", record, 1);
            FrameDirection dir = Get("Dir", record) != 0 ? FrameDirection.TxEcho : FrameDirection.Rx;
            CanFrame? frame;
            try
            {
                frame = Build(record);
            }
            catch (ArgumentException)
            {
                return null; // a record with impossible values
            }

            return frame is null ? null : frame with
            {
                TimestampNs = (long)Math.Round(seconds * 1e9),
                Channel = channel == 0 ? 1 : channel,
                Direction = dir,
            };
        }

        private CanFrame? Build(ReadOnlySpan<byte> r)
        {
            string kind = _name;
            int busEnd = kind.IndexOf('_');
            string bus = busEnd > 0 ? kind[..busEnd] : kind;
            string type = busEnd > 0 ? kind[(busEnd + 1)..] : string.Empty;
            if (bus is "CAN" or "CANFD")
            {
                ulong rawId = Get("ID", r);
                bool extended = Get("IDE", r) != 0 || (rawId & 0x8000_0000) != 0 || (rawId & 0x1FFF_FFFF) > CanFrame.MaxStandardId;
                uint id = (uint)(rawId & (extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId));
                int dlc = (int)Get("DLC", r);
                bool fd = Get("EDL", r) != 0 || Get("FDF", r) != 0 || bus == "CANFD";
                int length = _byName.ContainsKey("DataLength") ? (int)Get("DataLength", r) : Dlc.ToLength(Math.Clamp(dlc, 0, 15), fd ? FrameFormat.Fd : FrameFormat.Classic);
                switch (type)
                {
                    case "RemoteFrame":
                        return CanFrame.Remote(id, Math.Clamp(dlc, 0, 15), extended);
                    case "ErrorFrame":
                        return CanFrame.ErrorFrame(Bytes(r, Math.Min(length, 8)));
                    case "DataFrame":
                        byte[] data = Bytes(r, length);
                        return fd
                            ? CanFrame.Fd(id, Dlc.IsValidFdLength(data.Length) ? data : CanFrame.PadFd(data), extended, Get("BRS", r) != 0, Get("ESI", r) != 0)
                            : CanFrame.Classic(id, data.Length > 8 ? data[..8] : data, extended, dlc > 8 && data.Length == 8 ? dlc : null);
                    default:
                        return null;
                }
            }

            if (bus == "LIN")
            {
                uint id = (uint)(Get("ID", r) & 0x3F);
                return type switch
                {
                    "Frame" => CanFrame.Lin(id, Bytes(r, (int)Math.Min(Get("DataLength", r, 8), 8)), _byName.ContainsKey("ChecksumModel") && Get("ChecksumModel", r) == 0),
                    "ChecksumError" => CanFrame.LinErrorFrame(id, LinError.Checksum),
                    "TransmissionError" => CanFrame.LinErrorFrame(id, LinError.NoResponse),
                    "ReceiveError" or "SyncError" => CanFrame.LinErrorFrame(id, type == "SyncError" ? LinError.Sync : LinError.Other),
                    _ => null,
                };
            }

            return null;
        }
    }
}
