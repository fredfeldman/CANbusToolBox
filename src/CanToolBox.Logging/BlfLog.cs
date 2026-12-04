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
/// completed on close).
/// </summary>
public sealed class BlfLogWriter : ILogWriter
{
    private readonly Stream _stream;
    private readonly LogWriterOptions _options;
    private readonly MemoryStream _pending = new();
    private long _uncompressedSize = Blf.FileHeaderSize;
    private long _objectCount;
    private long _lastOffsetNs;
    private bool _disposed;

    public BlfLogWriter(Stream stream, LogWriterOptions options)
    {
        if (!stream.CanSeek) throw new ArgumentException("BLF needs a seekable stream.", nameof(stream));
        _stream = stream;
        _options = options;
        _stream.Write(new byte[Blf.FileHeaderSize]); // placeholder, completed on close
    }

    public long Written { get; private set; }

    public long Skipped { get; private set; }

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
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        while (_pending.Length > 0) FlushContainer();
        long fileSize = _stream.Position;

        Span<byte> header = stackalloc byte[Blf.FileHeaderSize];
        header.Clear();
        Blf.FileSignature.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], Blf.FileHeaderSize);
        header[8] = 5;                                  // application ID, as python-can writes
        header[12] = 2; header[13] = 6; header[14] = 8; header[15] = 1; // binlog version 2.6.8.1
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], (ulong)fileSize);
        BinaryPrimitives.WriteUInt64LittleEndian(header[24..], (ulong)_uncompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], (uint)_objectCount);
        Blf.WriteSystemTime(header[40..], _options.StartTime);
        Blf.WriteSystemTime(header[56..], _options.StartTime.AddTicks(_lastOffsetNs / 100));

        _stream.Position = 0;
        _stream.Write(header);
        _stream.Flush();
        _stream.Dispose();
        _pending.Dispose();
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
    private readonly Stream _stream;

    public BlfLogReader(Stream stream)
    {
        _stream = stream;
        Span<byte> header = stackalloc byte[72];
        _stream.ReadExactly(header);
        if (!header[..4].SequenceEqual(Blf.FileSignature)) throw new InvalidDataException("Not a BLF file (no LOGG signature).");
        HeaderSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        ObjectCount = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]);
        StartTime = Blf.ReadSystemTime(header[40..]);
        if (HeaderSize > 72) _stream.Seek(HeaderSize - 72, SeekOrigin.Current);
    }

    public DateTimeOffset? StartTime { get; }

    /// <summary>The object count the header claims (not checked).</summary>
    public long ObjectCount { get; }

    private int HeaderSize { get; }

    public IEnumerable<CanFrame> ReadFrames()
    {
        byte[] tail = [];
        byte[] baseHeader = new byte[Blf.ObjectHeaderBaseSize];
        while (TryReadTopLevel(baseHeader, out uint type, out byte[] body))
        {
            if (type != Blf.LogContainer) continue;
            byte[]? data = Unpack(body);
            if (data is null) continue;

            byte[] buffer = tail.Length == 0 ? data : [.. tail, .. data];
            int consumed = 0;
            foreach ((CanFrame? frame, int next) in ParseObjects(buffer))
            {
                consumed = next;
                if (frame is not null) yield return frame;
            }

            tail = buffer[consumed..];
        }
    }

    public void Dispose() => _stream.Dispose();

    private bool TryReadTopLevel(byte[] baseHeader, out uint type, out byte[] body)
    {
        type = 0;
        body = [];
        // Find the next LOBJ; top-level objects are padded to 4 bytes.
        int got = ReadFully(baseHeader, 0, 4);
        if (got < 4) return false;
        for (int skipped = 0; !baseHeader.AsSpan(0, 4).SequenceEqual(Blf.ObjectSignature); skipped++)
        {
            if (skipped > 8) return false; // lost sync; stop rather than read garbage
            Buffer.BlockCopy(baseHeader, 1, baseHeader, 0, 3);
            if (ReadFully(baseHeader, 3, 1) < 1) return false;
        }

        if (ReadFully(baseHeader, 4, 12) < 12) return false;
        uint objSize = BinaryPrimitives.ReadUInt32LittleEndian(baseHeader.AsSpan(8));
        type = BinaryPrimitives.ReadUInt32LittleEndian(baseHeader.AsSpan(12));
        if (objSize < Blf.ObjectHeaderBaseSize) return false;
        body = new byte[objSize - Blf.ObjectHeaderBaseSize];
        if (ReadFully(body, 0, body.Length) < body.Length) return false;
        return true;
    }

    /// <summary>Returns the container's uncompressed objects. The body starts with the V1 header part.</summary>
    private static byte[]? Unpack(byte[] body)
    {
        int at = Blf.ObjectHeaderV1Size;
        if (body.Length < at + Blf.ContainerHeaderSize) return null;
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 8));
        int dataStart = at + Blf.ContainerHeaderSize;
        if (method == Blf.NoCompression) return body[dataStart..];
        if (method != Blf.ZlibDeflate) return null;

        try
        {
            using var input = new MemoryStream(body, dataStart, body.Length - dataStart);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream((int)Math.Min(size, 16u << 20));
            z.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Walks the objects in <paramref name="buf"/>; each result says where parsing may resume.</summary>
    private IEnumerable<(CanFrame? Frame, int Next)> ParseObjects(byte[] buf)
    {
        int pos = 0;
        while (true)
        {
            // Inner objects are normally padded to 4 bytes, but some writers differ: look for LOBJ nearby.
            int start = FindSignature(buf, pos, 8);
            if (start < 0) yield break;
            if (start + Blf.ObjectHeaderBaseSize > buf.Length) yield break;
            int headerSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(start + 4));
            int headerVersion = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(start + 6));
            int objSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(start + 8));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(start + 12));
            if (objSize < Blf.ObjectHeaderBaseSize) yield break;
            if (start + objSize > buf.Length) yield break; // continues in the next container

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
            yield return (frame, pos);
        }
    }

    private static int FindSignature(byte[] buf, int from, int window)
    {
        int last = Math.Min(buf.Length - 4, from + window);
        for (int i = from; i <= last; i++)
        {
            if (buf.AsSpan(i, 4).SequenceEqual(Blf.ObjectSignature)) return i;
        }

        return -1;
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
}
