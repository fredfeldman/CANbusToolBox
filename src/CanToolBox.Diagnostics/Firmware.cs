using System.Globalization;

namespace CanToolBox.Diagnostics;

/// <summary>One continuous piece of a firmware image.</summary>
public sealed record FirmwareSegment(uint Address, byte[] Data)
{
    public uint End => Address + (uint)Data.Length;

    public override string ToString() => $"{Address:X8}–{End - 1:X8} ({Data.Length:N0} bytes)";
}

/// <summary>
/// A firmware image to flash: one or more segments, each a start address and its bytes. Reads Intel HEX
/// (.hex, .ihex), Motorola S-records (.s19, .s28, .s37, .srec, .mot) and raw binaries placed at an address.
/// </summary>
public sealed class FirmwareImage
{
    private FirmwareImage(IReadOnlyList<FirmwareSegment> segments, string? path)
    {
        Segments = segments;
        Path = path;
    }

    /// <summary>The segments in address order; adjacent pieces are joined.</summary>
    public IReadOnlyList<FirmwareSegment> Segments { get; }

    /// <summary>The file it came from, if any.</summary>
    public string? Path { get; }

    public long TotalBytes => Segments.Sum(s => (long)s.Data.Length);

    /// <summary>File types the reader knows, for an open dialog.</summary>
    public const string DialogFilter =
        "Firmware (*.hex;*.ihex;*.s19;*.s28;*.s37;*.srec;*.mot;*.bin)|*.hex;*.ihex;*.s19;*.s28;*.s37;*.srec;*.mot;*.bin|All files (*.*)|*.*";

    /// <summary>An image of one segment.</summary>
    public static FirmwareImage FromBytes(uint address, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) throw new ArgumentException("A firmware image needs at least one byte.", nameof(data));
        return new FirmwareImage([new FirmwareSegment(address, data)], null);
    }

    /// <summary>Reads a file; the extension picks the format. A binary is placed at <paramref name="binaryAddress"/>.</summary>
    public static FirmwareImage Load(string path, uint binaryAddress = 0)
    {
        ArgumentNullException.ThrowIfNull(path);
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        FirmwareImage image = ext switch
        {
            ".hex" or ".ihex" or ".ihx" => ParseIntelHex(File.ReadAllText(path)),
            ".s19" or ".s28" or ".s37" or ".srec" or ".mot" or ".s" => ParseSRecord(File.ReadAllText(path)),
            _ => FromBytes(binaryAddress, File.ReadAllBytes(path)),
        };
        return new FirmwareImage(image.Segments, path);
    }

    private const string CutOff = "The file ends without an end-of-file record: it may be cut off.";

    /// <summary>
    /// Intel HEX: data (00), end (01), segment addresses (02, 03) and linear addresses (04, 05).
    /// A file without its end record is refused, since it may have been cut off.
    /// </summary>
    public static FirmwareImage ParseIntelHex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var pieces = new List<(uint Address, byte[] Data)>();
        uint upper = 0;
        int lineNumber = 0;
        bool ended = false;
        foreach (string raw in text.Split('\n'))
        {
            lineNumber++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (ended) break;
            if (line[0] != ':') throw new FormatException($"Line {lineNumber}: an Intel HEX record starts with ':'.");
            byte[] r = HexBytes(line.AsSpan(1), lineNumber);
            if (r.Length < 5 || r.Length != r[0] + 5) throw new FormatException($"Line {lineNumber}: the record length does not match its byte count.");
            byte sum = 0;
            foreach (byte b in r) sum += b;
            if (sum != 0) throw new FormatException($"Line {lineNumber}: checksum error.");
            int count = r[0];
            uint offset = (uint)((r[1] << 8) | r[2]);
            switch (r[3])
            {
                case 0x00:
                    pieces.Add((upper + offset, r[4..(4 + count)]));
                    break;
                case 0x01:
                    ended = true;
                    break;
                case 0x02 when count == 2:
                    upper = (uint)(((r[4] << 8) | r[5]) << 4);
                    break;
                case 0x04 when count == 2:
                    upper = (uint)(((r[4] << 8) | r[5]) << 16);
                    break;
                case 0x03 or 0x05:
                    break; // start address: not needed for flashing
                default:
                    throw new FormatException($"Line {lineNumber}: unknown record type {r[3]:X2}.");
            }
        }

        FirmwareImage image = Build(pieces);
        if (!ended) throw new FormatException(CutOff);
        return image;
    }

    /// <summary>
    /// Motorola S-records: S1/S2/S3 data with 16/24/32-bit addresses, ended by S7/S8/S9; S0 is skipped.
    /// A file without its terminator is refused, and an S5/S6 record count must match the data records.
    /// </summary>
    public static FirmwareImage ParseSRecord(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var pieces = new List<(uint Address, byte[] Data)>();
        int lineNumber = 0;
        int dataRecords = 0;
        bool ended = false;
        foreach (string raw in text.Split('\n'))
        {
            lineNumber++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (ended) break;
            if (line.Length < 4 || line[0] is not ('S' or 's')) throw new FormatException($"Line {lineNumber}: an S-record starts with 'S'.");
            char type = line[1];
            byte[] r = HexBytes(line.AsSpan(2), lineNumber);
            if (r.Length < 1 || r.Length != r[0] + 1) throw new FormatException($"Line {lineNumber}: the record length does not match its byte count.");
            byte sum = 0;
            foreach (byte b in r) sum += b;
            if (sum != 0xFF) throw new FormatException($"Line {lineNumber}: checksum error.");
            int addressLength = type switch
            {
                '1' or '5' or '9' => 2,
                '2' or '6' or '8' => 3,
                '3' or '7' => 4,
                '0' => 0,
                _ => throw new FormatException($"Line {lineNumber}: unknown record type S{type}."),
            };
            if (addressLength == 0) continue;
            if (r.Length < 2 + addressLength) throw new FormatException($"Line {lineNumber}: the record is too short.");
            uint address = 0;
            for (int i = 0; i < addressLength; i++) address = (address << 8) | r[1 + i];
            switch (type)
            {
                case '1' or '2' or '3':
                    dataRecords++;
                    pieces.Add((address, r[(1 + addressLength)..^1]));
                    break;
                case '5' or '6':
                    // The address field holds the number of S1–S3 records before it.
                    if (address != dataRecords) throw new FormatException($"Line {lineNumber}: the count record says {address} data records, but there are {dataRecords}.");
                    break;
                default:
                    ended = true; // S7, S8, S9: the start address, and the end of the file
                    break;
            }
        }

        FirmwareImage image = Build(pieces);
        if (!ended) throw new FormatException(CutOff);
        return image;
    }

    /// <summary>CRC-32 (IEEE 802.3, as zip uses), the common check value for flash blocks.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data, uint crc = 0)
    {
        crc = ~crc;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }

        return ~crc;
    }

    public override string ToString() =>
        $"{Segments.Count} segment{(Segments.Count == 1 ? string.Empty : "s")}, {TotalBytes:N0} bytes: "
        + string.Join(", ", Segments.Take(4).Select(seg => $"{seg.Address:X8}–{seg.End - 1:X8}")) + (Segments.Count > 4 ? ", …" : string.Empty);

    private static byte[] HexBytes(ReadOnlySpan<char> hex, int lineNumber)
    {
        if (hex.Length % 2 != 0) throw new FormatException($"Line {lineNumber}: an odd number of hex digits.");
        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(hex.Slice(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                throw new FormatException($"Line {lineNumber}: '{hex.Slice(i * 2, 2)}' is not a hex byte.");
            }
        }

        return bytes;
    }

    /// <summary>Sorts the pieces, refuses overlaps and joins pieces that touch.</summary>
    private static FirmwareImage Build(List<(uint Address, byte[] Data)> pieces)
    {
        var sorted = pieces.Where(p => p.Data.Length > 0).OrderBy(p => p.Address).ToList();
        if (sorted.Count == 0) throw new FormatException("The file holds no data.");
        var segments = new List<FirmwareSegment>();
        uint start = sorted[0].Address;
        var current = new List<byte>(sorted[0].Data);
        for (int i = 1; i < sorted.Count; i++)
        {
            (uint address, byte[] data) = sorted[i];
            ulong end = start + (ulong)current.Count;
            if (address < end) throw new FormatException($"Data at {address:X8} overlaps data already at {start:X8}–{end - 1:X8}.");
            if (address == end)
            {
                current.AddRange(data);
                continue;
            }

            segments.Add(new FirmwareSegment(start, current.ToArray()));
            start = address;
            current = new List<byte>(data);
        }

        segments.Add(new FirmwareSegment(start, current.ToArray()));
        return new FirmwareImage(segments, null);
    }
}
