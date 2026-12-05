using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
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
/// Records go to DT blocks of up to 64 MiB; once there is more than one, a DL list links them (rewritten each
/// time a block is added, so the file stays readable at any point). CAN XL frames and bare LIN headers are
/// left out. The stream must be seekable.
/// </summary>
public sealed class Mf4LogWriter : ILogWriter
{
    private readonly Stream _stream;
    private readonly LogWriterOptions _options;
    private readonly Dictionary<Mf4Group.Kind, Mf4Group> _groups;
    private readonly long _dataLinkPosition;
    private readonly List<(long Position, long DataLength)> _closedBlocks = [];
    private readonly byte[] _record = new byte[1 + Mf4Group.MaxRecordSize];
    private long _dataBlockPosition;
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
        _dataLinkPosition = dg.Position + Mdf.HeaderSize + 2 * 8;

        _stream.Write(IdBlock(finished: false));
        foreach (MdfBlock block in blocks)
        {
            _stream.Position = block.Position;
            block.WriteTo(_stream);
        }

        Pad(_stream, _dataBlockPosition);
        _stream.Position = _dataBlockPosition;
        WriteOpenDataBlockHeader();
    }

    public long Written { get; private set; }

    public long Skipped { get; private set; }

    /// <summary>The most record bytes one DT block holds before the next one is started.</summary>
    internal long DataBlockLimit { get; set; } = 64L << 20;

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
        long inBlock = _stream.Position - _dataBlockPosition - Mdf.HeaderSize;
        if (inBlock > 0 && inBlock + record.Length > DataBlockLimit) StartNextDataBlock();
        _stream.Write(record);
        group.Count++;
        Written++;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            long end = _stream.Position;
            WriteUInt64At(_dataBlockPosition + 8, (ulong)(end - _dataBlockPosition));
            foreach (Mf4Group group in _groups.Values) WriteUInt64At(group.CycleCountPosition, (ulong)group.Count);
            _stream.Position = 0;
            _stream.Write(IdBlock(finished: true));
            _stream.Position = end;
            _stream.Flush();
        }
        finally
        {
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Closes the open DT block and starts another after a new DL list of all of them, then points the data group
    /// at that list. Each step leaves a readable file: the data group links the new list only once it is complete.
    /// </summary>
    private void StartNextDataBlock()
    {
        long end = _stream.Position;
        WriteUInt64At(_dataBlockPosition + 8, (ulong)(end - _dataBlockPosition));
        _closedBlocks.Add((_dataBlockPosition, end - _dataBlockPosition - Mdf.HeaderSize));

        long listPosition = (end + 7) / 8 * 8;
        int count = _closedBlocks.Count + 1;
        byte[] listData = new byte[8 + 8 * count];
        BinaryPrimitives.WriteUInt32LittleEndian(listData.AsSpan(4), (uint)count); // flags 0: an offset per block
        var list = new MdfBlock("##DL", 1 + count, listData) { Position = listPosition };
        long nextBlock = listPosition + (list.Size + 7) / 8 * 8;
        long offset = 0;
        for (int i = 0; i < count; i++)
        {
            long position = i < _closedBlocks.Count ? _closedBlocks[i].Position : nextBlock;
            list.Links[1 + i] = new MdfBlock("##DT", 0, []) { Position = position };
            BinaryPrimitives.WriteInt64LittleEndian(listData.AsSpan(8 + 8 * i), offset);
            if (i < _closedBlocks.Count) offset += _closedBlocks[i].DataLength;
        }

        _stream.Position = end;
        _stream.Write(new byte[listPosition - end]);
        list.WriteTo(_stream);
        _stream.Write(new byte[nextBlock - _stream.Position]);
        _dataBlockPosition = nextBlock;
        WriteOpenDataBlockHeader();
        long recordsStart = _stream.Position;
        WriteUInt64At(_dataLinkPosition, (ulong)listPosition);
        _stream.Position = recordsStart;
    }

    /// <summary>A DT header at the current position whose length is just the header: it is completed when the block is closed.</summary>
    private void WriteOpenDataBlockHeader()
    {
        Span<byte> dt = stackalloc byte[Mdf.HeaderSize];
        dt.Clear();
        "##DT"u8.CopyTo(dt);
        BinaryPrimitives.WriteUInt64LittleEndian(dt[8..], Mdf.HeaderSize);
        _stream.Write(dt);
    }

    private void WriteUInt64At(long position, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        _stream.Position = position;
        _stream.Write(buffer);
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
/// Records are streamed block by block, so files larger than memory (or 2 GiB) can be read; several data groups
/// are merged by time. Broken links (loops, blocks outside the file) raise <see cref="InvalidDataException"/>.
/// </summary>
public sealed class Mf4LogReader : ILogReader
{
    /// <summary>How deep composed channels may nest.</summary>
    private const int MaxCompositionDepth = 16;

    /// <summary>Largest block read whole (anything but DT/SD/RD/DV data, which is streamed), and largest DZ contents.</summary>
    private const int MaxBlockSize = 256 << 20;

    /// <summary>Largest record or VLSD entry followed; anything bigger is taken as corruption.</summary>
    private const int MaxRecordSize = 16 << 20;

    /// <summary>Largest signal data (SD) chain, which is held in memory.</summary>
    private const long MaxSignalDataSize = 1L << 30;

    /// <summary>Frames of one data group held back to put slightly out-of-order records in time order.</summary>
    private const int ReorderWindow = 1 << 16;

    private readonly Stream _stream;

    /// <exception cref="InvalidDataException">The stream is not an MDF 4 file.</exception>
    public Mf4LogReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek) throw new ArgumentException("MF4 needs a seekable stream.", nameof(stream));
        _stream = stream;
        if (stream.Length < Mdf.IdBlockSize) throw new InvalidDataException("This is not an MDF file.");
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

    /// <summary>
    /// The frames in time order. The header and the data group chain are read straight away; records are read as
    /// the result is enumerated. Each data group is taken to be in time order (records out of order by less than a
    /// window of 65,536 frames are sorted), and the groups are merged.
    /// </summary>
    public IEnumerable<CanFrame> ReadFrames()
    {
        Block hd = ReadBlock(Mdf.IdBlockSize);
        if (hd.Id != "##HD") throw new InvalidDataException("The MDF header block is missing.");
        StartTime = ReadStartTime(hd.Data);

        var dataGroups = new List<Block>();
        var visited = new HashSet<long>();
        for (long dgAt = hd.Link(0); dgAt != 0;)
        {
            Visit(visited, dgAt, "data group");
            Block dg = ReadBlock(dgAt);
            if (dg.Id != "##DG" || dg.Data.Length < 1) throw new InvalidDataException($"No data group at 0x{dgAt:X}.");
            dataGroups.Add(dg);
            dgAt = dg.Link(0);
        }

        return Merge([.. dataGroups.Select(dg => InTimeOrder(ReadDataGroup(dg)))]);
    }

    private static void Visit(HashSet<long> visited, long at, string chain)
    {
        if (!visited.Add(at)) throw new InvalidDataException($"The {chain} chain loops back to 0x{at:X}.");
    }

    private static DateTimeOffset? ReadStartTime(byte[] hd)
    {
        if (hd.Length < 13) return null;
        long ns = BinaryPrimitives.ReadInt64LittleEndian(hd);
        if (ns <= 0) return null;
        DateTime clock = DateTime.UnixEpoch.AddTicks(ns / 100);
        byte flags = hd[12];
        if ((flags & 0x01) != 0)
        {
            // Local time: the stamp is the wall clock where it was recorded, its time zone not stored. Take this machine's.
            DateTime local = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

        var utc = new DateTimeOffset(clock, TimeSpan.Zero);
        bool offsetsValid = (flags & 0x02) != 0;
        if (!offsetsValid) return utc.ToLocalTime();
        int minutes = BinaryPrimitives.ReadInt16LittleEndian(hd.AsSpan(8)) + BinaryPrimitives.ReadInt16LittleEndian(hd.AsSpan(10));
        return minutes is > -900 and < 900 ? utc.ToOffset(TimeSpan.FromMinutes(minutes)) : utc;
    }

    private IEnumerable<CanFrame> ReadDataGroup(Block dg)
    {
        int recordIdSize = dg.Data[0];
        if (recordIdSize is not (0 or 1 or 2 or 4 or 8)) throw new InvalidDataException($"A data group has {recordIdSize}-byte record IDs.");
        var groups = new List<GroupReader>();
        var visited = new HashSet<long>();
        for (long cgAt = dg.Link(1); cgAt != 0;)
        {
            Visit(visited, cgAt, "channel group");
            Block cg = ReadBlock(cgAt);
            if (cg.Id != "##CG" || cg.Data.Length < 32) throw new InvalidDataException($"No channel group at 0x{cgAt:X}.");
            groups.Add(new GroupReader(this, cg));
            cgAt = cg.Link(0);
        }

        List<Segment> data = DataSegments(dg.Link(2));
        var byRecordId = new Dictionary<ulong, GroupReader>();
        foreach (GroupReader group in groups) byRecordId.TryAdd(group.RecordId, group);
        foreach (GroupReader group in groups) group.Bind(byRecordId);

        if (recordIdSize == 0)
        {
            GroupReader? only = groups.FirstOrDefault();
            if (only is null || only.IsVlsd || only.RecordSize <= 0) yield break;
            var records = new ChainReader(this, data);
            while (records.Fill(only.RecordSize))
            {
                CanFrame? f = only.Decode(records.Buffer.AsSpan(records.Offset, only.RecordSize));
                records.Skip(only.RecordSize);
                if (f is not null) yield return f;
            }

            yield break;
        }

        // VLSD records hold the bytes other records point at by offset, maybe further on: collect them in a first pass.
        if (groups.Any(g => g.IsVlsd))
        {
            var pass = new ChainReader(this, data);
            while (NextRecord(pass, recordIdSize, byRecordId, out GroupReader? group, out int length))
            {
                if (group.IsVlsd) group.AddVlsd(pass.Buffer.AsSpan(pass.Offset + recordIdSize, length - recordIdSize));
                pass.Skip(length);
            }
        }

        var reader = new ChainReader(this, data);
        while (NextRecord(reader, recordIdSize, byRecordId, out GroupReader? group, out int length))
        {
            CanFrame? f = group.IsVlsd ? null : group.Decode(reader.Buffer.AsSpan(reader.Offset + recordIdSize, group.RecordSize));
            reader.Skip(length);
            if (f is not null) yield return f;
        }
    }

    /// <summary>
    /// Makes the next whole record (ID included) available at the reader's offset. False at the end of the data,
    /// at a record cut short, or at an unknown record ID (the layout cannot be followed further).
    /// </summary>
    private static bool NextRecord(ChainReader reader, int idSize, Dictionary<ulong, GroupReader> groups, [NotNullWhen(true)] out GroupReader? group, out int length)
    {
        length = 0;
        group = null;
        if (!reader.Fill(idSize)) return false;
        ulong id = ReadUInt(reader.Buffer.AsSpan(reader.Offset, idSize));
        if (!groups.TryGetValue(id, out group)) return false;
        if (group.IsVlsd)
        {
            if (!reader.Fill(idSize + 4)) return false;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(reader.Buffer.AsSpan(reader.Offset + idSize));
            if (size > MaxRecordSize) return false;
            length = idSize + 4 + (int)size;
        }
        else
        {
            length = idSize + group.RecordSize;
        }

        return reader.Fill(length);
    }

    /// <summary>Sorts frames that are out of order by less than <see cref="ReorderWindow"/> frames; equal times keep their order.</summary>
    private static IEnumerable<CanFrame> InTimeOrder(IEnumerable<CanFrame> frames)
    {
        var window = new PriorityQueue<CanFrame, (long TimeNs, long Sequence)>();
        long sequence = 0;
        foreach (CanFrame f in frames)
        {
            window.Enqueue(f, (f.TimestampNs, sequence++));
            if (window.Count > ReorderWindow) yield return window.Dequeue();
        }

        while (window.Count > 0) yield return window.Dequeue();
    }

    /// <summary>Merges time-ordered sequences; on equal times the earlier sequence goes first.</summary>
    private static IEnumerable<CanFrame> Merge(List<IEnumerable<CanFrame>> sources)
    {
        var enumerators = new List<IEnumerator<CanFrame>>(sources.Count);
        try
        {
            var heads = new PriorityQueue<int, (long TimeNs, int Source)>();
            for (int i = 0; i < sources.Count; i++)
            {
                IEnumerator<CanFrame> e = sources[i].GetEnumerator();
                enumerators.Add(e);
                if (e.MoveNext()) heads.Enqueue(i, (e.Current.TimestampNs, i));
            }

            while (heads.TryDequeue(out int i, out _))
            {
                IEnumerator<CanFrame> e = enumerators[i];
                yield return e.Current;
                if (e.MoveNext()) heads.Enqueue(i, (e.Current.TimestampNs, i));
            }
        }
        finally
        {
            foreach (IEnumerator<CanFrame> e in enumerators) e.Dispose();
        }
    }

    private static ulong ReadUInt(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        for (int i = bytes.Length - 1; i >= 0; i--) v = (v << 8) | bytes[i];
        return v;
    }

    /// <summary>The bytes of a data link (DT/SD/RD, DZ, DL list or HL header) read whole; used for signal data.</summary>
    internal byte[] ReadDataChain(long at)
    {
        var reader = new ChainReader(this, DataSegments(at));
        using var all = new MemoryStream();
        byte[] chunk = new byte[1 << 16];
        int n;
        while ((n = reader.ReadRaw(chunk)) > 0)
        {
            if (all.Length + n > MaxSignalDataSize) throw new InvalidDataException("The signal data is too large to read.");
            all.Write(chunk, 0, n);
        }

        return all.ToArray();
    }

    /// <summary>Where the bytes of a data link are: stretches of the file, and DZ blocks to inflate.</summary>
    private List<Segment> DataSegments(long at)
    {
        var segments = new List<Segment>();
        if (at == 0) return segments;
        BlockHeader header = ReadHeader(at);
        switch (header.Id)
        {
            case "##HL":
                AddList(ReadBlock(at).Link(0), segments);
                break;
            case "##DL":
                AddList(at, segments);
                break;
            default:
                AddData(at, header, segments);
                break;
        }

        return segments;
    }

    private void AddList(long at, List<Segment> into)
    {
        var visited = new HashSet<long>();
        for (long dl = at; dl != 0;)
        {
            Visit(visited, dl, "data list");
            Block list = ReadBlock(dl);
            if (list.Id != "##DL") throw new InvalidDataException($"Unexpected {list.Id} block at 0x{dl:X} where a data list was expected.");
            for (int i = 1; i < list.LinkCount; i++)
            {
                long item = list.Link(i);
                if (item != 0) AddData(item, ReadHeader(item), into);
            }

            dl = list.Link(0);
        }
    }

    private static void AddData(long at, BlockHeader header, List<Segment> into)
    {
        switch (header.Id)
        {
            case "##DT" or "##SD" or "##RD" or "##DV":
                long linkBytes = 8 * header.LinkCount;
                into.Add(new Segment(at + Mdf.HeaderSize + linkBytes, header.Length - Mdf.HeaderSize - linkBytes, Compressed: false));
                break;
            case "##DZ":
                into.Add(new Segment(at, 0, Compressed: true));
                break;
            default:
                throw new InvalidDataException($"Unexpected {header.Id} block where data was expected.");
        }
    }

    private byte[] Inflate(long at)
    {
        Block dz = ReadBlock(at);
        if (dz.Id != "##DZ") throw new InvalidDataException($"No DZ block at 0x{at:X}.");
        return Inflate(dz.Data);
    }

    /// <summary>A DZ block: original block type, zip type (0 deflate, 1 transposition + deflate), parameter, sizes, data.</summary>
    private static byte[] Inflate(byte[] dz)
    {
        if (dz.Length < 24) throw new InvalidDataException("A DZ block is too short.");
        byte zipType = dz[2];
        uint parameter = BinaryPrimitives.ReadUInt32LittleEndian(dz.AsSpan(4));
        ulong originalSize = BinaryPrimitives.ReadUInt64LittleEndian(dz.AsSpan(8));
        ulong compressedSize = BinaryPrimitives.ReadUInt64LittleEndian(dz.AsSpan(16));
        if (originalSize > MaxBlockSize) throw new InvalidDataException($"A DZ block claims {originalSize} bytes; more than this reader accepts.");
        int size = (int)originalSize;
        int available = (int)Math.Min(compressedSize, (ulong)(dz.Length - 24));
        byte[] plain = new byte[size];
        try
        {
            using var input = new MemoryStream(dz, 24, available);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            zlib.ReadExactly(plain);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("A DZ block holds less data than it says.", ex);
        }

        if (zipType != 1 || parameter <= 1 || parameter > (uint)size) return plain;

        // Transposed: the bytes of each column of 'parameter'-byte records were stored one after another.
        int columns = (int)parameter;
        int rows = size / columns;
        byte[] result = new byte[size];
        for (int c = 0; c < columns; c++)
        {
            for (int r = 0; r < rows; r++) result[r * columns + c] = plain[c * rows + r];
        }

        Array.Copy(plain, rows * columns, result, rows * columns, size - rows * columns);
        return result;
    }

    internal string ReadText(long at)
    {
        if (at == 0) return string.Empty;
        Block block = ReadBlock(at);
        int end = Array.IndexOf(block.Data, (byte)0);
        return Encoding.UTF8.GetString(block.Data, 0, end < 0 ? block.Data.Length : end).Trim();
    }

    /// <summary>A block's header, its length and link count checked against the file. The stream is left after the header.</summary>
    private BlockHeader ReadHeader(long at)
    {
        if (at <= 0 || at > _stream.Length - Mdf.HeaderSize) throw new InvalidDataException($"Link to 0x{at:X} points outside the file.");
        Span<byte> header = stackalloc byte[Mdf.HeaderSize];
        _stream.Position = at;
        _stream.ReadExactly(header);
        string id = Mdf.ReadId(header);
        if (!id.StartsWith("##", StringComparison.Ordinal)) throw new InvalidDataException($"No MDF block at 0x{at:X}.");
        long length = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
        long linkCount = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[16..]);

        // In an unfinished file the DT block still being written says it is only a header; it runs to the end of the file.
        if (id == "##DT" && Unfinished && length == Mdf.HeaderSize) length = _stream.Length - at;
        length = Math.Min(length, _stream.Length - at);
        if (length < Mdf.HeaderSize || linkCount < 0 || linkCount > (length - Mdf.HeaderSize) / 8) throw new InvalidDataException($"Bad {id} block at 0x{at:X}.");
        return new BlockHeader(id, length, linkCount);
    }

    internal Block ReadBlock(long at)
    {
        BlockHeader header = ReadHeader(at);
        if (header.Length > MaxBlockSize) throw new InvalidDataException($"The {header.Id} block at 0x{at:X} is too large.");
        byte[] body = new byte[header.Length - Mdf.HeaderSize];
        _stream.ReadExactly(body);
        long[] links = new long[header.LinkCount];
        for (int i = 0; i < links.Length; i++) links[i] = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(i * 8));
        return new Block(header.Id, links, body[(int)(header.LinkCount * 8)..]);
    }

    private readonly record struct BlockHeader(string Id, long Length, long LinkCount);

    /// <summary>Record bytes: <c>Length</c> bytes of the file at <c>Position</c>, or (compressed) the DZ block at <c>Position</c>.</summary>
    private readonly record struct Segment(long Position, long Length, bool Compressed);

    /// <summary>Reads the bytes of a data chain front to back, holding no more than a buffer, a record and one inflated DZ block.</summary>
    private sealed class ChainReader(Mf4LogReader owner, List<Segment> segments)
    {
        private byte[] _buffer = new byte[1 << 16];
        private int _offset;
        private int _length;
        private int _segment;
        private long _segmentRead;
        private byte[]? _inflated;

        public byte[] Buffer => _buffer;

        public int Offset => _offset;

        /// <summary>Makes <paramref name="count"/> bytes available at <see cref="Offset"/>; false when the data ends first.</summary>
        public bool Fill(int count)
        {
            if (_length - _offset >= count) return true;
            if (_offset > 0)
            {
                _buffer.AsSpan(_offset, _length - _offset).CopyTo(_buffer);
                _length -= _offset;
                _offset = 0;
            }

            if (count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(count, _buffer.Length * 2));
            while (_length < count)
            {
                int n = ReadRaw(_buffer.AsSpan(_length));
                if (n == 0) return false;
                _length += n;
            }

            return true;
        }

        public void Skip(int count) => _offset += count;

        /// <summary>Reads past the buffer, straight from the blocks; do not mix with <see cref="Fill"/>.</summary>
        public int ReadRaw(Span<byte> into)
        {
            while (_segment < segments.Count)
            {
                Segment s = segments[_segment];
                if (s.Compressed) _inflated ??= owner.Inflate(s.Position);
                long left = (s.Compressed ? _inflated!.Length : s.Length) - _segmentRead;
                if (left > 0 && into.Length > 0)
                {
                    int n = (int)Math.Min(left, into.Length);
                    if (s.Compressed)
                    {
                        _inflated.AsSpan((int)_segmentRead, n).CopyTo(into);
                    }
                    else
                    {
                        owner._stream.Position = s.Position + _segmentRead;
                        n = owner._stream.Read(into[..n]);
                        if (n == 0) return 0;
                    }

                    _segmentRead += n;
                    return n;
                }

                if (into.Length == 0) return 0;
                _segment++;
                _segmentRead = 0;
                _inflated = null;
            }

            return 0;
        }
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
            long recordSize = (long)dataBytes + invalBytes;
            if (recordSize > MaxRecordSize) throw new InvalidDataException($"A channel group has {recordSize}-byte records.");
            RecordSize = (int)recordSize;
            if (IsVlsd)
            {
                _vlsdStream = new MemoryStream();
                _vlsdOffsets = [];
                return;
            }

            // The frame type comes from the channel names (CAN_DataFrame.ID …); the acquisition name is only a fallback.
            string? fromChannels = null;
            foreach (Channel channel in ReadChannels(cg.Link(1), [], 0))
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
                if (target.Id == "##CG" && target.Data.Length >= 8) VlsdRecordId = BinaryPrimitives.ReadUInt64LittleEndian(target.Data);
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
            if (_vlsdStream is null) return null;
            byte[] buffer = _vlsdStream.GetBuffer();
            return LengthPrefixedAt(buffer.AsSpan(0, (int)_vlsdStream.Length), offset);
        }

        /// <summary>The bytes after the 32-bit length at <paramref name="offset"/>, or null when they are not all there.</summary>
        private static byte[]? LengthPrefixedAt(ReadOnlySpan<byte> data, ulong offset)
        {
            if (offset > (ulong)data.Length || (ulong)data.Length - offset < 4) return null;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)offset..]);
            if (length > (ulong)data.Length - offset - 4) return null;
            return data.Slice((int)offset + 4, (int)length).ToArray();
        }

        private static bool IsFrameTypeName(string name) =>
            name.StartsWith("CAN_", StringComparison.Ordinal) || name.StartsWith("CANFD_", StringComparison.Ordinal) || name.StartsWith("LIN_", StringComparison.Ordinal);

        /// <summary>The channels from <paramref name="at"/> on, composed children after their parent. Every CN is read once.</summary>
        private IEnumerable<Channel> ReadChannels(long at, HashSet<long> visited, int depth)
        {
            if (depth > MaxCompositionDepth) throw new InvalidDataException($"Composed channels nest deeper than {MaxCompositionDepth} levels.");
            for (long cnAt = at; cnAt != 0;)
            {
                Visit(visited, cnAt, "channel");
                Block cn = _reader.ReadBlock(cnAt);
                yield return ToChannel(cnAt, cn);
                // Composed channels: the children follow the composition link.
                long composition = cn.Link(1);
                if (composition != 0)
                {
                    Block child = _reader.ReadBlock(composition);
                    if (child.Id == "##CN")
                    {
                        foreach (Channel c in ReadChannels(composition, visited, depth + 1)) yield return c;
                    }
                }

                cnAt = cn.Link(0);
            }
        }

        private Channel ToChannel(long at, Block cn)
        {
            byte[] d = cn.Data;
            if (cn.Id != "##CN" || d.Length < 12) throw new InvalidDataException($"No channel at 0x{at:X}.");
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

            return LengthPrefixedAt(sd, offset);
        }

        public void Bind(IReadOnlyDictionary<ulong, GroupReader> groups)
        {
            if (VlsdRecordId is ulong id) _vlsdTarget = groups.GetValueOrDefault(id);
        }

        public CanFrame? Decode(ReadOnlySpan<byte> record)
        {
            if (_time is null || _name.Length == 0) return null;
            double seconds;
            int channel;
            FrameDirection dir;
            CanFrame? frame;
            try
            {
                seconds = _time.ReadNumber(record);
                if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return null;
                channel = (int)Get("BusChannel", record, 1);
                dir = Get("Dir", record) != 0 ? FrameDirection.TxEcho : FrameDirection.Rx;
                frame = Build(record);
            }
            catch (ArgumentException)
            {
                return null; // a record with impossible values, or channels that lie outside it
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
