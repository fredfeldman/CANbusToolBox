using System.Buffers.Binary;
using System.IO.Compression;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>Layout constants of Vector's binary log format (BLF).</summary>
internal static class Blf
{
    public const int FileHeaderSize = 144;
    public const int ObjectHeaderBaseSize = 16;
    public const int ObjectHeaderV1Size = 16;
    public const int ObjectHeaderV2Size = 24;
    public const int ContainerHeaderSize = 16;
    public const int MaxContainerSize = 128 * 1024;

    /// <summary>Largest object (or inflated container) the reader accepts; anything bigger is taken as corruption.</summary>
    public const int MaxObjectSize = 16 << 20;

    public const uint CanMessage = 1;
    public const uint LogContainer = 10;
    public const uint CanErrorExt = 73;
    public const uint CanMessage2 = 86;
    public const uint CanFdMessage = 100;
    public const uint CanFdMessage64 = 101;

    public const ushort NoCompression = 0;
    public const ushort ZlibDeflate = 2;

    public const uint TimeTenMicroseconds = 1;
    public const uint TimeOneNanosecond = 2;

    public const uint ExtendedIdFlag = 0x8000_0000;
    public const byte DirTx = 0x01;     // CAN_MESSAGE / CAN_FD_MESSAGE flags
    public const byte Remote = 0x80;
    public const byte Edl = 0x01;       // CAN_FD_MESSAGE fd_flags
    public const byte Brs = 0x02;
    public const byte Esi = 0x04;
    public const uint Remote64 = 0x0010; // CAN_FD_MESSAGE_64 flags
    public const uint Edl64 = 0x1000;
    public const uint Brs64 = 0x2000;
    public const uint Esi64 = 0x4000;

    public static ReadOnlySpan<byte> FileSignature => "LOGG"u8;
    public static ReadOnlySpan<byte> ObjectSignature => "LOBJ"u8;

    /// <summary>A Windows SYSTEMTIME (8 × 16-bit) in local time, as Vector tools write it.</summary>
    public static void WriteSystemTime(Span<byte> dest, DateTimeOffset time)
    {
        DateTime t = time.LocalDateTime;
        ReadOnlySpan<ushort> parts =
        [
            (ushort)t.Year, (ushort)t.Month, (ushort)t.DayOfWeek, (ushort)t.Day,
            (ushort)t.Hour, (ushort)t.Minute, (ushort)t.Second, (ushort)t.Millisecond,
        ];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt16LittleEndian(dest[(i * 2)..], parts[i]);
    }

    public static DateTimeOffset? ReadSystemTime(ReadOnlySpan<byte> src)
    {
        Span<ushort> u = stackalloc ushort[8];
        for (int i = 0; i < 8; i++) u[i] = BinaryPrimitives.ReadUInt16LittleEndian(src[(i * 2)..]);
        if (u[0] < 1980 || u[1] is < 1 or > 12 || u[3] is < 1 or > 31) return null;
        try
        {
            return new DateTimeOffset(new DateTime(u[0], u[1], u[3], u[4], u[5], u[6], u[7], DateTimeKind.Local));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>
/// Writes Vector BLF: zlib-compressed containers of up to 128 KiB, CAN_MESSAGE objects for classic frames,
/// CAN_FD_MESSAGE objects for CAN FD, CAN_ERROR_EXT for error frames, nanosecond timestamps relative to the
/// start time in the file header. CAN XL frames are left out. The stream must be seekable (the header is
/// completed on close). A valid header is written straight away and pending objects go to the file about once
/// a second, so a recording cut short by a crash is still readable up to its last second.
/// </summary>
public sealed class BlfLogWriter : ILogWriter
{
    private readonly Stream _stream;
    private readonly LogWriterOptions _options;
    private readonly MemoryStream _pending = new();
    private long _uncompressedSize = Blf.FileHeaderSize;
    private long _objectCount;
    private long _lastOffsetNs;
    private long _lastFlushMs = Environment.TickCount64;
    private bool _disposed;

    public BlfLogWriter(Stream stream, LogWriterOptions options)
    {
        if (!stream.CanSeek) throw new ArgumentException("BLF needs a seekable stream.", nameof(stream));
        _stream = stream;
        _options = options;
        WriteHeader(fileSize: 0, objectCount: 0); // provisional: size and count unknown; completed on close
        _stream.Flush();
    }

    public long Written { get; private set; }

    public long Skipped { get; private set; }

    /// <summary>How long objects may wait in memory before they are written as a container.</summary>
    internal TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Writes the objects waiting in memory to the file as a container.</summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (_pending.Length > 0) FlushContainer();
        _stream.Flush();
        _lastFlushMs = Environment.TickCount64;
    }

    public void Write(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame.Format is FrameFormat.Xl or FrameFormat.Lin)
        {
            Skipped++;
            return;
        }

        long ns = _options.OffsetNs(frame);
        _lastOffsetNs = Math.Max(_lastOffsetNs, ns);
        ushort channel = (ushort)Math.Max(1, frame.Channel);

        if (frame.IsError)
        {
            // CAN_ERROR_EXT: channel, length, flags, ecc, position, dlc, pad, frame length ns, id, ext flags, pad, data[8]
            Span<byte> body = stackalloc byte[32];
            body.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(body, channel);
            body[10] = (byte)frame.Dlc;
            frame.Data.Span[..Math.Min(8, frame.Length)].CopyTo(body[24..]);
            AddObject(Blf.CanErrorExt, ns, body);
        }
        else if (frame.Format == FrameFormat.Fd)
        {
            // CAN_FD_MESSAGE: channel, flags, dlc, id, frame length, bit count, fd flags, valid bytes, 5 pad, data[64]
            Span<byte> body = stackalloc byte[84];
            body.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(body, channel);
            body[2] = frame.Direction == FrameDirection.Rx ? (byte)0 : Blf.DirTx;
            body[3] = (byte)frame.Dlc;
            BinaryPrimitives.WriteUInt32LittleEndian(body[4..], frame.Id | (frame.IsExtended ? Blf.ExtendedIdFlag : 0));
            body[13] = (byte)(Blf.Edl | (frame.BitRateSwitch ? Blf.Brs : 0) | (frame.ErrorStateIndicator ? Blf.Esi : 0));
            body[14] = (byte)frame.Length;
            frame.Data.Span.CopyTo(body[20..]);
            AddObject(Blf.CanFdMessage, ns, body);
        }
        else
        {
            // CAN_MESSAGE: channel, flags, dlc, id, data[8]
            Span<byte> body = stackalloc byte[16];
            body.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(body, channel);
            body[2] = (byte)((frame.Direction == FrameDirection.Rx ? 0 : Blf.DirTx) | (frame.IsRemote ? Blf.Remote : 0));
            body[3] = (byte)frame.Dlc;
            BinaryPrimitives.WriteUInt32LittleEndian(body[4..], frame.Id | (frame.IsExtended ? Blf.ExtendedIdFlag : 0));
            frame.Data.Span.CopyTo(body[8..]);
            AddObject(Blf.CanMessage, ns, body);
        }

        Written++;
        if (_pending.Length > 0 && Environment.TickCount64 - _lastFlushMs >= (long)FlushInterval.TotalMilliseconds) Flush();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            while (_pending.Length > 0) FlushContainer();
            long fileSize = _stream.Position;
            WriteHeader(fileSize, _objectCount);
            _stream.Flush();
        }
        finally
        {
            _stream.Dispose();
            _pending.Dispose();
        }
    }

    /// <summary>Writes the file header at the start of the stream and returns to where the stream was.</summary>
    private void WriteHeader(long fileSize, long objectCount)
    {
        Span<byte> header = stackalloc byte[Blf.FileHeaderSize];
        header.Clear();
        Blf.FileSignature.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], Blf.FileHeaderSize);
        header[8] = 5;                                  // application ID, as python-can writes
        header[12] = 2; header[13] = 6; header[14] = 8; header[15] = 1; // binlog version 2.6.8.1
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], (ulong)fileSize);
        BinaryPrimitives.WriteUInt64LittleEndian(header[24..], fileSize == 0 ? 0 : (ulong)_uncompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], (uint)objectCount);
        Blf.WriteSystemTime(header[40..], _options.StartTime);
        Blf.WriteSystemTime(header[56..], _options.StartTime.AddTicks(_lastOffsetNs / 100));

        long end = Math.Max(_stream.Position, Blf.FileHeaderSize);
        _stream.Position = 0;
        _stream.Write(header);
        _stream.Position = end;
    }

    private void AddObject(uint type, long timestampNs, ReadOnlySpan<byte> body)
    {
        int headerSize = Blf.ObjectHeaderBaseSize + Blf.ObjectHeaderV1Size;
        Span<byte> h = stackalloc byte[headerSize];
        h.Clear();
        Blf.ObjectSignature.CopyTo(h);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], (ushort)headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], 1);                        // header version
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)(headerSize + body.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], Blf.TimeOneNanosecond);   // flags
        BinaryPrimitives.WriteUInt64LittleEndian(h[24..], (ulong)timestampNs);
        _pending.Write(h);
        _pending.Write(body);
        int padding = body.Length % 4;
        for (int i = 0; i < padding; i++) _pending.WriteByte(0);
        _objectCount++;

        while (_pending.Length >= Blf.MaxContainerSize) FlushContainer();
    }

    /// <summary>Compresses up to 128 KiB of pending objects into one container. An object may continue in the next container.</summary>
    private void FlushContainer()
    {
        byte[] all = _pending.GetBuffer();
        int take = (int)Math.Min(_pending.Length, Blf.MaxContainerSize);

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(all, 0, take);
        }

        int objSize = Blf.ObjectHeaderBaseSize + Blf.ObjectHeaderV1Size + Blf.ContainerHeaderSize + (int)compressed.Length;
        Span<byte> h = stackalloc byte[Blf.ObjectHeaderBaseSize + Blf.ObjectHeaderV1Size + Blf.ContainerHeaderSize];
        h.Clear();
        Blf.ObjectSignature.CopyTo(h);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], Blf.ObjectHeaderBaseSize);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)objSize);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], Blf.LogContainer);
        // V1 part: flags 0, client 0, object version 0, timestamp 0.
        BinaryPrimitives.WriteUInt16LittleEndian(h[32..], Blf.ZlibDeflate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[40..], (uint)take);
        _stream.Write(h);
        compressed.Position = 0;
        compressed.CopyTo(_stream);
        for (int i = 0; i < objSize % 4; i++) _stream.WriteByte(0);
        _uncompressedSize += Blf.ObjectHeaderBaseSize + Blf.ObjectHeaderV1Size + take;

        // Keep whatever did not fit for the next container.
        int rest = (int)_pending.Length - take;
        if (rest > 0) Buffer.BlockCopy(all, take, all, 0, rest);
        _pending.SetLength(rest);
        _pending.Position = rest;
    }
}

/// <summary>
/// Reads Vector BLF: compressed or plain containers, objects split across containers, header versions 1 and 2,
/// and the object types CAN_MESSAGE, CAN_MESSAGE2, CAN_FD_MESSAGE, CAN_FD_MESSAGE_64 and CAN_ERROR_EXT.
/// Other objects are skipped.
/// </summary>
public sealed class BlfLogReader : ILogReader
{
    private const int FixedHeaderPart = 72;
    private const int MaxFileHeaderSize = 1 << 20;

    private readonly Stream _stream;

    /// <exception cref="InvalidDataException">The stream does not start with a BLF file header.</exception>
    public BlfLogReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        byte[] header = new byte[FixedHeaderPart];
        if (ReadFully(header, 0, header.Length) < header.Length) throw new InvalidDataException("Not a BLF file (too short).");
        if (!header.AsSpan(0, 4).SequenceEqual(Blf.FileSignature)) throw new InvalidDataException("Not a BLF file (no LOGG signature).");
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (headerSize > MaxFileHeaderSize) throw new InvalidDataException($"Not a BLF file (header size {headerSize}).");
        HeaderSize = (int)headerSize;
        ObjectCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32));
        StartTime = Blf.ReadSystemTime(header.AsSpan(40));
        if (HeaderSize > FixedHeaderPart) Skip(HeaderSize - FixedHeaderPart);
    }

    public DateTimeOffset? StartTime { get; }

    /// <summary>
    /// The object count the header claims (not checked). Zero when the writer did not close the file;
    /// the objects are then read to the end of the file.
    /// </summary>
    public long ObjectCount { get; }

    private int HeaderSize { get; }

    public IEnumerable<CanFrame> ReadFrames()
    {
        var carry = new Carry();
        byte[] baseHeader = new byte[Blf.ObjectHeaderBaseSize];
        while (TryReadTopLevel(baseHeader, out uint type, out byte[] body))
        {
            if (type != Blf.LogContainer) continue;
            byte[]? data = Unpack(body);
            if (data is null)
            {
                // A damaged container: the object it ended in is lost; the next container resynchronises.
                carry.Clear();
                continue;
            }

            carry.Append(data);
            foreach (CanFrame frame in ParseObjects(carry)) yield return frame;
        }
    }

    public void Dispose() => _stream.Dispose();

    /// <summary>
    /// Reads the next top-level object. Damaged objects are skipped by searching on for the next LOBJ;
    /// false at the end of the file, including one that ends inside an object (a recording cut short).
    /// </summary>
    private bool TryReadTopLevel(byte[] baseHeader, out uint type, out byte[] body)
    {
        type = 0;
        body = [];
        while (true)
        {
            if (!SeekSignature(baseHeader)) return false;
            if (ReadFully(baseHeader, 4, 12) < 12) return false;
            int headerSize = BinaryPrimitives.ReadUInt16LittleEndian(baseHeader.AsSpan(4));
            uint objSize = BinaryPrimitives.ReadUInt32LittleEndian(baseHeader.AsSpan(8));
            type = BinaryPrimitives.ReadUInt32LittleEndian(baseHeader.AsSpan(12));
            if (objSize < Blf.ObjectHeaderBaseSize || objSize > Blf.MaxObjectSize || headerSize > objSize)
            {
                // Not a real object: look for the next signature right after this one.
                if (_stream.CanSeek) _stream.Seek(-12, SeekOrigin.Current);
                continue;
            }

            body = new byte[objSize - Blf.ObjectHeaderBaseSize];
            return ReadFully(body, 0, body.Length) == body.Length;
        }
    }

    /// <summary>Reads on until the last four bytes read are LOBJ (top-level objects are normally padded to 4 bytes).</summary>
    private bool SeekSignature(byte[] baseHeader)
    {
        if (ReadFully(baseHeader, 0, 4) < 4) return false;
        while (!baseHeader.AsSpan(0, 4).SequenceEqual(Blf.ObjectSignature))
        {
            Buffer.BlockCopy(baseHeader, 1, baseHeader, 0, 3);
            if (ReadFully(baseHeader, 3, 1) < 1) return false;
        }

        return true;
    }

    /// <summary>
    /// Returns the container's uncompressed objects, or null when the container is damaged or uses an unknown
    /// compression. The body starts with the V1 header part.
    /// </summary>
    private static byte[]? Unpack(byte[] body)
    {
        int at = Blf.ObjectHeaderV1Size;
        if (body.Length < at + Blf.ContainerHeaderSize) return null;
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 8));
        int dataStart = at + Blf.ContainerHeaderSize;
        if (method == Blf.NoCompression) return body[dataStart..];
        if (method != Blf.ZlibDeflate || size > Blf.MaxObjectSize) return null;

        try
        {
            using var input = new MemoryStream(body, dataStart, body.Length - dataStart);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            // Never more than the container says (or the cap, when it does not say).
            int limit = size == 0 ? Blf.MaxObjectSize : (int)size;
            using var output = new MemoryStream(Math.Min(limit, Blf.MaxContainerSize));
            byte[] chunk = new byte[16 * 1024];
            while (output.Length < limit)
            {
                int n = z.Read(chunk, 0, (int)Math.Min(chunk.Length, limit - output.Length));
                if (n == 0) break;
                output.Write(chunk, 0, n);
            }

            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Decodes the complete objects in <paramref name="carry"/> and keeps the bytes of an object that continues
    /// in the next container. A damaged object is skipped by searching for the next LOBJ.
    /// </summary>
    private static IEnumerable<CanFrame> ParseObjects(Carry carry)
    {
        byte[] buf = carry.Buffer;
        int length = carry.Length;
        int pos = 0;
        while (true)
        {
            // Inner objects are normally padded to 4 bytes, but some writers differ: take the next LOBJ.
            int found = buf.AsSpan(pos, length - pos).IndexOf(Blf.ObjectSignature);
            if (found < 0)
            {
                pos = Math.Max(pos, length - 3); // keep what may be the start of a signature
                break;
            }

            int start = pos + found;
            if (length - start < Blf.ObjectHeaderBaseSize)
            {
                pos = start;
                break;
            }

            int headerSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(start + 4));
            int headerVersion = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(start + 6));
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(start + 8));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(start + 12));
            if (rawSize < Blf.ObjectHeaderBaseSize || rawSize > Blf.MaxObjectSize || headerSize > rawSize)
            {
                pos = start + 4; // not a real object
                continue;
            }

            int objSize = (int)rawSize;
            if ((long)start + objSize > length)
            {
                pos = start; // continues in the next container
                break;
            }

            CanFrame? frame = null;
            if (headerVersion is 1 or 2 && headerSize >= Blf.ObjectHeaderBaseSize + (headerVersion == 1 ? Blf.ObjectHeaderV1Size : Blf.ObjectHeaderV2Size))
            {
                ReadOnlySpan<byte> h = buf.AsSpan(start + Blf.ObjectHeaderBaseSize);
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(h);
                ulong ts = BinaryPrimitives.ReadUInt64LittleEndian(h[8..]);
                long ns = flags == Blf.TimeTenMicroseconds ? (long)ts * 10_000 : (long)ts;
                ReadOnlySpan<byte> body = buf.AsSpan(start + headerSize, objSize - headerSize);
                frame = Decode(type, body, objSize, headerSize);
                if (frame is not null) frame = frame with { TimestampNs = ns };
            }

            pos = start + objSize;
            if (frame is not null) yield return frame;
        }

        carry.Consume(pos);
    }

    private static CanFrame? Decode(uint type, ReadOnlySpan<byte> b, int objSize, int headerSize)
    {
        try
        {
            switch (type)
            {
                case Blf.CanMessage or Blf.CanMessage2 when b.Length >= 16:
                {
                    int channel = BinaryPrimitives.ReadUInt16LittleEndian(b);
                    byte flags = b[2];
                    int dlc = b[3] & 0x0F;
                    uint rawId = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
                    bool ext = (rawId & Blf.ExtendedIdFlag) != 0;
                    uint id = rawId & CanFrame.MaxExtendedId;
                    CanFrame f = (flags & Blf.Remote) != 0
                        ? CanFrame.Remote(id, dlc, ext)
                        : CanFrame.Classic(id, b.Slice(8, Math.Min(dlc, 8)).ToArray(), ext, dlc > 8 ? dlc : null);
                    return f with { Channel = channel, Direction = Dir(flags & Blf.DirTx) };
                }

                case Blf.CanFdMessage when b.Length >= 84:
                {
                    int channel = BinaryPrimitives.ReadUInt16LittleEndian(b);
                    byte flags = b[2];
                    int dlc = b[3] & 0x0F;
                    uint rawId = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
                    byte fdFlags = b[13];
                    int valid = Math.Min((int)b[14], 64);
                    bool ext = (rawId & Blf.ExtendedIdFlag) != 0;
                    uint id = rawId & CanFrame.MaxExtendedId;
                    CanFrame f;
                    if ((fdFlags & Blf.Edl) != 0)
                    {
                        byte[] data = b.Slice(20, Dlc.ToLength(dlc, FrameFormat.Fd)).ToArray();
                        f = CanFrame.Fd(id, data, ext, (fdFlags & Blf.Brs) != 0, (fdFlags & Blf.Esi) != 0);
                    }
                    else if ((flags & Blf.Remote) != 0)
                    {
                        f = CanFrame.Remote(id, dlc, ext);
                    }
                    else
                    {
                        f = CanFrame.Classic(id, b.Slice(20, Math.Min(valid, 8)).ToArray(), ext);
                    }

                    return f with { Channel = channel, Direction = Dir(flags & Blf.DirTx) };
                }

                case Blf.CanFdMessage64 when b.Length >= 40:
                {
                    int channel = b[0];
                    int dlc = b[1] & 0x0F;
                    int valid = b[2];
                    uint rawId = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
                    uint flags = BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
                    byte dir = b[34];
                    int extDataOffset = b[35];
                    bool ext = (rawId & Blf.ExtendedIdFlag) != 0;
                    uint id = rawId & CanFrame.MaxExtendedId;

                    int available = (extDataOffset != 0 ? extDataOffset : objSize) - headerSize - 40;
                    int take = Math.Clamp(Math.Min(valid, available), 0, b.Length - 40);
                    byte[] payload = new byte[valid]; // zero-filled when the file holds fewer bytes, as CANoe does
                    b.Slice(40, take).CopyTo(payload);

                    CanFrame f;
                    if ((flags & Blf.Edl64) != 0)
                    {
                        int length = Dlc.ToLength(dlc, FrameFormat.Fd);
                        if (payload.Length != length) Array.Resize(ref payload, length);
                        f = CanFrame.Fd(id, payload, ext, (flags & Blf.Brs64) != 0, (flags & Blf.Esi64) != 0);
                    }
                    else if ((flags & Blf.Remote64) != 0)
                    {
                        f = CanFrame.Remote(id, dlc, ext);
                    }
                    else
                    {
                        f = CanFrame.Classic(id, payload.AsMemory(0, Math.Min(payload.Length, 8)), ext);
                    }

                    return f with { Channel = channel, Direction = Dir(dir) };
                }

                case Blf.CanErrorExt when b.Length >= 32:
                {
                    int channel = BinaryPrimitives.ReadUInt16LittleEndian(b);
                    int dlc = Math.Min(b[10] & 0x0F, 8);
                    return CanFrame.ErrorFrame(b.Slice(24, dlc).ToArray()) with { Channel = channel };
                }

                default:
                    return null;
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static FrameDirection Dir(int txBit) => txBit != 0 ? FrameDirection.TxEcho : FrameDirection.Rx;

    private int ReadFully(byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = _stream.Read(buffer, offset + total, count - total);
            if (n == 0) break;
            total += n;
        }

        return total;
    }

    private void Skip(int count)
    {
        if (_stream.CanSeek)
        {
            _stream.Seek(count, SeekOrigin.Current);
            return;
        }

        byte[] scratch = new byte[Math.Min(count, 4096)];
        while (count > 0)
        {
            int n = _stream.Read(scratch, 0, Math.Min(count, scratch.Length));
            if (n == 0) break;
            count -= n;
        }
    }

    /// <summary>Uncompressed bytes waiting to be parsed: the current container plus an object begun in the one before.</summary>
    private sealed class Carry
    {
        private byte[] _buffer = new byte[Blf.MaxContainerSize * 2];

        public byte[] Buffer => _buffer;

        public int Length { get; private set; }

        public void Append(ReadOnlySpan<byte> data)
        {
            if (Length + data.Length > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + data.Length));
            data.CopyTo(_buffer.AsSpan(Length));
            Length += data.Length;
        }

        /// <summary>Drops the first <paramref name="count"/> bytes.</summary>
        public void Consume(int count)
        {
            if (count <= 0) return;
            _buffer.AsSpan(count, Length - count).CopyTo(_buffer);
            Length -= count;
        }

        public void Clear() => Length = 0;
    }
}
