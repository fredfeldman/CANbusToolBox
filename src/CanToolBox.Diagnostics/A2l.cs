using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CanToolBox.Diagnostics;

/// <summary>The ECU data types of ASAM MCD-2 MC (A2L).</summary>
public enum A2lDataType
{
    UByte,
    SByte,
    UWord,
    SWord,
    ULong,
    SLong,
    UInt64,
    Int64,
    Float32,
    Float64,
}

/// <summary>Turns the ECU's numbers into physical values and back (COMPU_METHOD).</summary>
public sealed class A2lCompuMethod
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    /// <summary>IDENTICAL, LINEAR, RAT_FUNC, TAB_VERB … as in the file.</summary>
    public string Kind { get; init; } = "IDENTICAL";

    public string Format { get; init; } = string.Empty;

    public string Unit { get; init; } = string.Empty;

    /// <summary>RAT_FUNC coefficients a–f: internal = (a·p² + b·p + c) / (d·p² + e·p + f). LINEAR a, b is p = a·i + b.</summary>
    public double[] Coefficients { get; init; } = [];

    /// <summary>TAB_VERB: the texts of internal values.</summary>
    public IReadOnlyDictionary<long, string> Texts { get; init; } = new Dictionary<long, string>();

    public static A2lCompuMethod Identical { get; } = new() { Name = "NO_COMPU_METHOD" };

    /// <summary>The physical value of an internal one.</summary>
    public double ToPhysical(double internalValue)
    {
        double[] k = Coefficients;
        switch (Kind)
        {
            case "LINEAR" when k.Length >= 2:
                return (k[0] * internalValue) + k[1];
            case "RAT_FUNC" when k.Length >= 6:
                // Only the linear form (a = d = 0) can be inverted in general: p = (c − f·i) / (e·i − b).
                double denominator = (k[4] * internalValue) - k[1];
                if (k[0] == 0 && k[3] == 0 && denominator != 0) return (k[2] - (k[5] * internalValue)) / denominator;
                return internalValue;
            default:
                return internalValue;
        }
    }

    /// <summary>The internal value of a physical one (not rounded).</summary>
    public double ToInternal(double physical)
    {
        double[] k = Coefficients;
        switch (Kind)
        {
            case "LINEAR" when k.Length >= 2 && k[0] != 0:
                return (physical - k[1]) / k[0];
            case "RAT_FUNC" when k.Length >= 6:
                double num = (k[0] * physical * physical) + (k[1] * physical) + k[2];
                double den = (k[3] * physical * physical) + (k[4] * physical) + k[5];
                return den == 0 ? physical : num / den;
            default:
                return physical;
        }
    }

    /// <summary>The value as the A2L's format ("%8.2") asks, with its text when TAB_VERB has one.</summary>
    public string FormatValue(double internalValue)
    {
        if (Texts.Count > 0 && internalValue == Math.Floor(internalValue) && Texts.TryGetValue((long)internalValue, out string? text)) return text;
        double p = ToPhysical(internalValue);
        int dot = Format.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0 && int.TryParse(Format.AsSpan(dot + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int decimals))
        {
            return p.ToString("F" + Math.Clamp(decimals, 0, 15), CultureInfo.InvariantCulture);
        }

        return p.ToString("G10", CultureInfo.InvariantCulture);
    }
}

/// <summary>Something in the ECU's memory: a measurement or a characteristic.</summary>
public abstract class A2lObject
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public uint Address { get; init; }

    public byte AddressExtension { get; init; }

    public A2lDataType DataType { get; init; }

    public A2lCompuMethod Conversion { get; init; } = A2lCompuMethod.Identical;

    /// <summary>Physical limits.</summary>
    public double LowerLimit { get; init; }

    public double UpperLimit { get; init; }

    /// <summary>How many values (1, or more for an array, a block, a curve or a map).</summary>
    public int Count { get; init; } = 1;

    /// <summary>Big endian (MSB_FIRST); A2L calls little endian MSB_LAST.</summary>
    public bool BigEndian { get; init; }

    public int ElementSize => A2l.SizeOf(DataType);

    /// <summary>Bytes in the ECU.</summary>
    public int Size => ElementSize * Count;

    public string Unit => Conversion.Unit;

    /// <summary>The physical values in <paramref name="bytes"/>.</summary>
    public double[] Decode(ReadOnlySpan<byte> bytes)
    {
        var values = new double[Count];
        for (int i = 0; i < Count; i++) values[i] = Conversion.ToPhysical(A2l.Read(bytes[(i * ElementSize)..], DataType, BigEndian));
        return values;
    }

    /// <summary>The bytes of physical <paramref name="values"/>, rounded and limited to what the type holds.</summary>
    public byte[] Encode(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != Count) throw new ArgumentException($"{Name} holds {Count} value{(Count == 1 ? string.Empty : "s")}, not {values.Count}.", nameof(values));
        byte[] bytes = new byte[Size];
        for (int i = 0; i < Count; i++)
        {
            if (values[i] < LowerLimit - 1e-9 || values[i] > UpperLimit + 1e-9)
            {
                throw new ArgumentOutOfRangeException(nameof(values), string.Create(CultureInfo.InvariantCulture, $"{values[i]} is outside {Name}'s limits {LowerLimit} … {UpperLimit}."));
            }

            A2l.Write(bytes.AsSpan(i * ElementSize), DataType, BigEndian, Conversion.ToInternal(values[i]));
        }

        return bytes;
    }

    /// <summary>The value (the first, for several) as text with its unit.</summary>
    public string FormatValue(ReadOnlySpan<byte> bytes)
    {
        var parts = new List<string>();
        for (int i = 0; i < Count && i < 16; i++) parts.Add(Conversion.FormatValue(A2l.Read(bytes[(i * ElementSize)..], DataType, BigEndian)));
        string text = string.Join(" ", parts) + (Count > 16 ? " …" : string.Empty);
        return Unit.Length > 0 ? $"{text} {Unit}" : text;
    }
}

/// <summary>A value the ECU computes (MEASUREMENT): read it, or have the ECU send it by DAQ.</summary>
public sealed class A2lMeasurement : A2lObject
{
    /// <summary>Whether a calibration tool may write it (READ_WRITE).</summary>
    public bool Writable { get; init; }
}

/// <summary>A value the ECU is tuned with (CHARACTERISTIC): a VALUE, VAL_BLK, CURVE, MAP or ASCII string.</summary>
public sealed class A2lCharacteristic : A2lObject
{
    /// <summary>VALUE, VAL_BLK, CURVE, MAP, ASCII …</summary>
    public string Kind { get; init; } = "VALUE";

    /// <summary>Why it cannot be read or written, or null when it can.</summary>
    public string? Unsupported { get; init; }

    public bool ReadOnly { get; init; }

    /// <summary>CURVE and MAP: points on each axis.</summary>
    public IReadOnlyList<int> Dimensions { get; init; } = [];

    public bool IsText => Kind == "ASCII";
}

/// <summary>XCP on CAN settings from IF_DATA XCP.</summary>
public sealed record A2lXcpOnCan(uint MasterId, uint SlaveId, uint? Bitrate, bool MasterExtended, bool SlaveExtended);

/// <summary>CCP settings from IF_DATA ASAP1B_CCP.</summary>
public sealed record A2lCcp(uint CroId, uint DtoId, ushort StationAddress, bool CroExtended, bool DtoExtended);

/// <summary>An event channel the ECU can send DAQ lists on (XCP EVENT, CCP RASTER).</summary>
public sealed record A2lEvent(int Number, string Name, double PeriodMs);

/// <summary>
/// An ASAM MCD-2 MC (ASAP2, A2L) file: the measurements and characteristics of an ECU, their addresses, data types
/// and conversions, and the XCP-on-CAN or CCP connection. The subset a measurement and calibration tool needs is
/// read; the rest of the file is skipped.
/// </summary>
public sealed class A2lFile
{
    public string ProjectName { get; init; } = string.Empty;

    public string ModuleName { get; init; } = string.Empty;

    public IReadOnlyList<A2lMeasurement> Measurements { get; init; } = [];

    public IReadOnlyList<A2lCharacteristic> Characteristics { get; init; } = [];

    public IReadOnlyDictionary<string, A2lCompuMethod> CompuMethods { get; init; } = new Dictionary<string, A2lCompuMethod>();

    public A2lXcpOnCan? Xcp { get; init; }

    public A2lCcp? Ccp { get; init; }

    public IReadOnlyList<A2lEvent> Events { get; init; } = [];

    /// <summary>Things in the file that were skipped or could not be read.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public A2lObject? Find(string name) =>
        (A2lObject?)Measurements.FirstOrDefault(m => m.Name.Equals(name, StringComparison.Ordinal))
        ?? Characteristics.FirstOrDefault(c => c.Name.Equals(name, StringComparison.Ordinal))
        ?? (A2lObject?)Measurements.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? Characteristics.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Reads A2L files.</summary>
public static class A2l
{
    public static A2lFile Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] bytes = File.ReadAllBytes(path);

        // A2L files are often Latin-1; UTF-8 when they say so with a BOM or decode cleanly.
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.Latin1.GetString(bytes);
        }

        return Parse(text.TrimStart('﻿'));
    }

    public static int SizeOf(A2lDataType type) => type switch
    {
        A2lDataType.UByte or A2lDataType.SByte => 1,
        A2lDataType.UWord or A2lDataType.SWord => 2,
        A2lDataType.ULong or A2lDataType.SLong or A2lDataType.Float32 => 4,
        _ => 8,
    };

    public static A2lDataType? ParseDataType(string text) => text switch
    {
        "UBYTE" => A2lDataType.UByte,
        "SBYTE" => A2lDataType.SByte,
        "UWORD" => A2lDataType.UWord,
        "SWORD" => A2lDataType.SWord,
        "ULONG" => A2lDataType.ULong,
        "SLONG" => A2lDataType.SLong,
        "A_UINT64" => A2lDataType.UInt64,
        "A_INT64" => A2lDataType.Int64,
        "FLOAT32_IEEE" => A2lDataType.Float32,
        "FLOAT64_IEEE" => A2lDataType.Float64,
        _ => null,
    };

    /// <summary>The internal value at the start of <paramref name="bytes"/>.</summary>
    public static double Read(ReadOnlySpan<byte> bytes, A2lDataType type, bool bigEndian) => type switch
    {
        A2lDataType.UByte => bytes[0],
        A2lDataType.SByte => (sbyte)bytes[0],
        A2lDataType.UWord => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        A2lDataType.SWord => bigEndian ? BinaryPrimitives.ReadInt16BigEndian(bytes) : BinaryPrimitives.ReadInt16LittleEndian(bytes),
        A2lDataType.ULong => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        A2lDataType.SLong => bigEndian ? BinaryPrimitives.ReadInt32BigEndian(bytes) : BinaryPrimitives.ReadInt32LittleEndian(bytes),
        A2lDataType.UInt64 => bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        A2lDataType.Int64 => bigEndian ? BinaryPrimitives.ReadInt64BigEndian(bytes) : BinaryPrimitives.ReadInt64LittleEndian(bytes),
        A2lDataType.Float32 => bigEndian ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadSingleLittleEndian(bytes),
        _ => bigEndian ? BinaryPrimitives.ReadDoubleBigEndian(bytes) : BinaryPrimitives.ReadDoubleLittleEndian(bytes),
    };

    /// <summary>Writes an internal value, rounded and limited to the type's range for integers.</summary>
    public static void Write(Span<byte> bytes, A2lDataType type, bool bigEndian, double value)
    {
        double Int(double lo, double hi) => Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), lo, hi);
        switch (type)
        {
            case A2lDataType.UByte: bytes[0] = (byte)Int(0, byte.MaxValue); break;
            case A2lDataType.SByte: bytes[0] = (byte)(sbyte)Int(sbyte.MinValue, sbyte.MaxValue); break;
            case A2lDataType.UWord:
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)Int(0, ushort.MaxValue));
                else BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)Int(0, ushort.MaxValue));
                break;
            case A2lDataType.SWord:
                if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(bytes, (short)Int(short.MinValue, short.MaxValue));
                else BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)Int(short.MinValue, short.MaxValue));
                break;
            case A2lDataType.ULong:
                if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)Int(0, uint.MaxValue));
                else BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)Int(0, uint.MaxValue));
                break;
            case A2lDataType.SLong:
                if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(bytes, (int)Int(int.MinValue, int.MaxValue));
                else BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)Int(int.MinValue, int.MaxValue));
                break;
            case A2lDataType.UInt64:
                if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(bytes, (ulong)Int(0, ulong.MaxValue));
                else BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)Int(0, ulong.MaxValue));
                break;
            case A2lDataType.Int64:
                if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(bytes, (long)Int(long.MinValue, long.MaxValue));
                else BinaryPrimitives.WriteInt64LittleEndian(bytes, (long)Int(long.MinValue, long.MaxValue));
                break;
            case A2lDataType.Float32:
                if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(bytes, (float)value);
                else BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)value);
                break;
            default:
                if (bigEndian) BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
                else BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
                break;
        }
    }

    public static A2lFile Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        A2lBlock root = A2lBlock.Read(Tokenize(text));
        var warnings = new List<string>();
        A2lBlock? project = root.Child("PROJECT");
        A2lBlock module = project?.Child("MODULE") ?? root.Child("MODULE") ?? throw new FormatException("The file has no MODULE: it is not an A2L file.");

        bool bigEndian = false;
        if (module.Child("MOD_COMMON") is { } common && common.Keyword("BYTE_ORDER") is { } order) bigEndian = order.Count > 0 && order[0] == "MSB_FIRST";

        // Conversion tables, record layouts, conversions.
        var vtabs = new Dictionary<string, Dictionary<long, string>>(StringComparer.Ordinal);
        foreach (A2lBlock vtab in module.Children("COMPU_VTAB"))
        {
            // name "desc" TAB_VERB count (in "out")*
            var texts = new Dictionary<long, string>();
            for (int i = 4; i + 1 < vtab.Values.Count; i += 2)
            {
                if (TryNumber(vtab.Values[i], out double key)) texts[(long)key] = vtab.Values[i + 1];
            }

            if (vtab.Values.Count > 0) vtabs[vtab.Values[0]] = texts;
        }

        var layouts = new Dictionary<string, (A2lDataType Type, bool OnlyValues, string? Problem)>(StringComparer.Ordinal);
        foreach (A2lBlock layout in module.Children("RECORD_LAYOUT"))
        {
            if (layout.Values.Count == 0) continue;
            IReadOnlyList<string>? fnc = layout.Keyword("FNC_VALUES");
            A2lDataType? type = fnc is { Count: >= 2 } ? ParseDataType(fnc[1]) : null;
            string? problem = type is null ? "its record layout has no FNC_VALUES this tool reads" : null;
            bool onlyValues = !layout.Lines.Any(l => l.Count > 0 && l[0] is "AXIS_PTS_X" or "AXIS_PTS_Y" or "NO_AXIS_PTS_X" or "NO_AXIS_PTS_Y" or "SRC_ADDR_X" or "SRC_ADDR_Y");
            layouts[layout.Values[0]] = (type ?? A2lDataType.UByte, onlyValues, problem);
        }

        var compu = new Dictionary<string, A2lCompuMethod>(StringComparer.Ordinal);
        foreach (A2lBlock c in module.Children("COMPU_METHOD"))
        {
            if (c.Values.Count < 5) continue;
            string kind = c.Values[2];
            double[] coefficients = [];
            if (c.Keyword("COEFFS") is { Count: >= 6 } coeffs) coefficients = [.. coeffs.Take(6).Select(Number)];
            else if (c.Keyword("COEFFS_LINEAR") is { Count: >= 2 } lin) coefficients = [.. lin.Take(2).Select(Number)];
            IReadOnlyDictionary<long, string> texts = new Dictionary<long, string>();
            if (kind == "TAB_VERB" && c.Keyword("COMPU_TAB_REF") is { Count: >= 1 } tabRef && vtabs.TryGetValue(tabRef[0], out Dictionary<long, string>? t)) texts = t;
            if (kind is not ("IDENTICAL" or "LINEAR" or "RAT_FUNC" or "TAB_VERB")) warnings.Add($"COMPU_METHOD {c.Values[0]}: {kind} is shown as the internal value");
            compu[c.Values[0]] = new A2lCompuMethod
            {
                Name = c.Values[0],
                Description = c.Values[1],
                Kind = kind,
                Format = c.Values[3],
                Unit = c.Values[4],
                Coefficients = coefficients,
                Texts = texts,
            };
        }

        A2lCompuMethod Conversion(string name) => compu.GetValueOrDefault(name) ?? A2lCompuMethod.Identical;

        bool ByteOrder(A2lBlock b) => b.Keyword("BYTE_ORDER") is { Count: >= 1 } bo ? bo[0] == "MSB_FIRST" : bigEndian;

        var measurements = new List<A2lMeasurement>();
        foreach (A2lBlock m in module.Children("MEASUREMENT"))
        {
            // name "desc" datatype conversion resolution accuracy lower upper
            if (m.Values.Count < 8 || ParseDataType(m.Values[2]) is not { } type)
            {
                warnings.Add($"MEASUREMENT {(m.Values.Count > 0 ? m.Values[0] : "?")}: not read (its data type)");
                continue;
            }

            if (m.Keyword("ECU_ADDRESS") is not { Count: >= 1 } address)
            {
                warnings.Add($"MEASUREMENT {m.Values[0]}: no ECU_ADDRESS");
                continue;
            }

            int count = m.Keyword("ARRAY_SIZE") is { Count: >= 1 } a ? (int)Number(a[0])
                : m.Keyword("MATRIX_DIM") is { Count: >= 1 } dims ? dims.Select(d => (int)Number(d)).Where(d => d > 0).Aggregate(1, (x, y) => x * y)
                : 1;
            measurements.Add(new A2lMeasurement
            {
                Name = m.Values[0],
                Description = m.Values[1],
                DataType = type,
                Conversion = Conversion(m.Values[3]),
                LowerLimit = Number(m.Values[6]),
                UpperLimit = Number(m.Values[7]),
                Address = (uint)Number(address[0]),
                AddressExtension = m.Keyword("ECU_ADDRESS_EXTENSION") is { Count: >= 1 } ext ? (byte)Number(ext[0]) : (byte)0,
                Count = Math.Max(1, count),
                BigEndian = ByteOrder(m),
                Writable = m.Lines.Any(l => l[0] == "READ_WRITE"),
            });
        }

        var characteristics = new List<A2lCharacteristic>();
        foreach (A2lBlock c in module.Children("CHARACTERISTIC"))
        {
            // name "desc" type address deposit maxdiff conversion lower upper
            if (c.Values.Count < 9)
            {
                warnings.Add($"CHARACTERISTIC {(c.Values.Count > 0 ? c.Values[0] : "?")}: too short");
                continue;
            }

            string kind = c.Values[2];
            (A2lDataType Type, bool OnlyValues, string? Problem) layout = layouts.GetValueOrDefault(c.Values[4], (A2lDataType.UByte, false, $"no RECORD_LAYOUT {c.Values[4]}"));
            string? unsupported = layout.Problem;
            var dimensions = new List<int>();
            int count = 1;
            switch (kind)
            {
                case "VALUE":
                    break;
                case "VAL_BLK":
                    count = c.Keyword("NUMBER") is { Count: >= 1 } n ? (int)Number(n[0])
                        : c.Keyword("MATRIX_DIM") is { Count: >= 1 } dims ? dims.Select(d => (int)Number(d)).Where(d => d > 0).Aggregate(1, (x, y) => x * y)
                        : 1;
                    break;
                case "ASCII":
                    count = c.Keyword("NUMBER") is { Count: >= 1 } chars ? (int)Number(chars[0]) : c.Keyword("MATRIX_DIM") is { Count: >= 1 } md ? (int)Number(md[0]) : 1;
                    layout.Type = A2lDataType.UByte;
                    unsupported = null;
                    break;
                case "CURVE" or "MAP":
                    foreach (A2lBlock axis in c.Children("AXIS_DESCR"))
                    {
                        // attribute input conversion maxAxisPoints lower upper
                        if (axis.Values.Count >= 4) dimensions.Add((int)Number(axis.Values[3]));
                        if (axis.Values.Count > 0 && axis.Values[0] is "STD_AXIS") unsupported ??= "its axis points are stored with the values";
                    }

                    if (!layout.OnlyValues) unsupported ??= "its axis points are stored with the values";
                    count = dimensions.Count > 0 ? dimensions.Aggregate(1, (x, y) => x * y) : 1;
                    break;
                default:
                    unsupported ??= $"{kind} is not read";
                    break;
            }

            characteristics.Add(new A2lCharacteristic
            {
                Name = c.Values[0],
                Description = c.Values[1],
                Kind = kind,
                Address = (uint)Number(c.Values[3]),
                AddressExtension = c.Keyword("ECU_ADDRESS_EXTENSION") is { Count: >= 1 } ext ? (byte)Number(ext[0]) : (byte)0,
                DataType = layout.Type,
                Conversion = kind == "ASCII" ? A2lCompuMethod.Identical : Conversion(c.Values[6]),
                LowerLimit = kind == "ASCII" ? 0 : Number(c.Values[7]),
                UpperLimit = kind == "ASCII" ? 255 : Number(c.Values[8]),
                Count = Math.Max(1, count),
                Dimensions = dimensions,
                BigEndian = ByteOrder(c),
                ReadOnly = c.Lines.Any(l => l[0] == "READ_ONLY"),
                Unsupported = unsupported,
            });
        }

        // Connections.
        A2lXcpOnCan? xcp = null;
        A2lCcp? ccp = null;
        var events = new List<A2lEvent>();
        foreach (A2lBlock ifData in module.Children("IF_DATA"))
        {
            string kind = ifData.Values.Count > 0 ? ifData.Values[0] : string.Empty;
            if (kind == "XCP" || kind == "XCPplus")
            {
                foreach (A2lBlock e in ifData.Descendants("EVENT"))
                {
                    // "name" "short" channel type maxDaqList cycle unit priority
                    if (e.Values.Count >= 7 && TryNumber(e.Values[2], out double channel))
                    {
                        events.Add(new A2lEvent((int)channel, e.Values[0], Period(Number(e.Values[5]), Number(e.Values[6]))));
                    }
                }

                if (ifData.Descendants("XCP_ON_CAN").FirstOrDefault() is { } can && can.Keyword("CAN_ID_MASTER") is { Count: >= 1 } master && can.Keyword("CAN_ID_SLAVE") is { Count: >= 1 } slave)
                {
                    uint m = (uint)Number(master[0]);
                    uint s = (uint)Number(slave[0]);
                    xcp = new A2lXcpOnCan(
                        m & 0x1FFFFFFF,
                        s & 0x1FFFFFFF,
                        can.Keyword("BAUDRATE") is { Count: >= 1 } baud ? (uint)Number(baud[0]) : null,
                        (m & 0x8000_0000) != 0 || (m & 0x1FFFFFFF) > 0x7FF,
                        (s & 0x8000_0000) != 0 || (s & 0x1FFFFFFF) > 0x7FF);
                }
            }
            else if (kind == "ASAP1B_CCP")
            {
                // TP_BLOB: CCP version, blob version, CRO id, DTO id, station address, byte order …
                if (ifData.Descendants("TP_BLOB").FirstOrDefault() is { Values.Count: >= 5 } blob)
                {
                    uint cro = (uint)Number(blob.Values[2]);
                    uint dto = (uint)Number(blob.Values[3]);
                    ccp = new A2lCcp(cro & 0x1FFFFFFF, dto & 0x1FFFFFFF, (ushort)Number(blob.Values[4]), (cro & 0x8000_0000) != 0 || (cro & 0x1FFFFFFF) > 0x7FF, (dto & 0x8000_0000) != 0 || (dto & 0x1FFFFFFF) > 0x7FF);
                }

                foreach (A2lBlock raster in ifData.Descendants("RASTER"))
                {
                    // "name" "short" channel timeUnit rate
                    if (raster.Values.Count >= 5 && TryNumber(raster.Values[2], out double channel) && events.All(e => e.Number != (int)channel))
                    {
                        events.Add(new A2lEvent((int)channel, raster.Values[0], Period(Number(raster.Values[4]), Number(raster.Values[3]) + 3))); // CCP: 0 = 1 µs … 3 = 1 ms
                    }
                }
            }
        }

        return new A2lFile
        {
            ProjectName = project?.Values.FirstOrDefault() ?? string.Empty,
            ModuleName = module.Values.FirstOrDefault() ?? string.Empty,
            Measurements = measurements,
            Characteristics = characteristics,
            CompuMethods = compu,
            Xcp = xcp,
            Ccp = ccp,
            Events = events,
            Warnings = warnings,
        };
    }

    /// <summary>A cycle in the A2L's time units (XCP: 0 = 1 ns … 3 = 1 µs, 6 = 1 ms, 9 = 1 s) in milliseconds.</summary>
    private static double Period(double cycle, double unit)
    {
        double ns = Math.Pow(10, Math.Clamp(unit, 0, 9)); // 0 = 1 ns, 3 = 1 µs, 6 = 1 ms, 9 = 1 s
        return cycle * ns / 1e6;
    }

    private static double Number(string text) => TryNumber(text, out double v) ? v : throw new FormatException($"'{text}' is not a number.");

    private static bool TryNumber(string text, out double value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            bool ok = ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex);
            value = hex;
            return ok;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Words, numbers and quoted strings, without comments. Strings keep their quotes off; a marker tells them apart.</summary>
    internal static List<(string Text, bool Quoted)> Tokenize(string text)
    {
        var tokens = new List<(string, bool)>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                int end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        sb.Append(text[i + 1] switch { 'n' => '\n', 't' => '\t', _ => text[i + 1] });
                        i += 2;
                    }
                    else if (text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                    }
                    else if (text[i] == '"')
                    {
                        i++;
                        break;
                    }
                    else
                    {
                        sb.Append(text[i++]);
                    }
                }

                tokens.Add((sb.ToString(), true));
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '"') i++;
                tokens.Add((text[start..i], false));
            }
        }

        return tokens;
    }
}

/// <summary>A /begin … /end block: its name, the values after the name, its keyword lines and its blocks.</summary>
internal sealed class A2lBlock
{
    private readonly List<A2lBlock> _children = [];

    public string Name { get; private init; } = string.Empty;

    /// <summary>Every token after the name and before /end that is not in a child block.</summary>
    public List<string> Values { get; } = [];

    /// <summary>The values split into lines that start with an upper-case keyword (ECU_ADDRESS 0x…).</summary>
    public List<List<string>> Lines { get; } = [];

    public IEnumerable<A2lBlock> Children(string name) => _children.Where(c => c.Name == name);

    public A2lBlock? Child(string name) => _children.FirstOrDefault(c => c.Name == name);

    public IEnumerable<A2lBlock> Descendants(string name)
    {
        foreach (A2lBlock c in _children)
        {
            if (c.Name == name) yield return c;
            foreach (A2lBlock d in c.Descendants(name)) yield return d;
        }
    }

    /// <summary>The values after a keyword, such as ECU_ADDRESS; null when the block does not have it.</summary>
    public IReadOnlyList<string>? Keyword(string keyword)
    {
        foreach (List<string> line in Lines)
        {
            if (line.Count > 0 && line[0] == keyword) return line.GetRange(1, line.Count - 1);
        }

        return null;
    }

    public static A2lBlock Read(List<(string Text, bool Quoted)> tokens)
    {
        var root = new A2lBlock { Name = "(root)" };
        var stack = new Stack<A2lBlock>();
        stack.Push(root);
        List<string>? line = null;
        for (int i = 0; i < tokens.Count; i++)
        {
            (string text, bool quoted) = tokens[i];
            if (!quoted && text == "/begin" && i + 1 < tokens.Count)
            {
                var block = new A2lBlock { Name = tokens[++i].Text };
                stack.Peek()._children.Add(block);
                stack.Push(block);
                line = null;
            }
            else if (!quoted && text == "/end")
            {
                if (i + 1 < tokens.Count) i++;
                if (stack.Count > 1) stack.Pop();
                line = null;
            }
            else
            {
                A2lBlock current = stack.Peek();
                current.Values.Add(text);
                if (!quoted && IsKeyword(text))
                {
                    line = [text];
                    current.Lines.Add(line);
                }
                else
                {
                    line?.Add(text);
                }
            }
        }

        return root;
    }

    /// <summary>Keywords that start an optional parameter line; the values after them run to the next one.</summary>
    private static readonly HashSet<string> LineKeywords = new(StringComparer.Ordinal)
    {
        "ECU_ADDRESS", "ECU_ADDRESS_EXTENSION", "ARRAY_SIZE", "MATRIX_DIM", "BYTE_ORDER", "READ_WRITE", "READ_ONLY", "NUMBER",
        "FNC_VALUES", "AXIS_PTS_X", "AXIS_PTS_Y", "AXIS_PTS_Z", "NO_AXIS_PTS_X", "NO_AXIS_PTS_Y", "NO_AXIS_PTS_Z", "SRC_ADDR_X", "SRC_ADDR_Y",
        "RIP_ADDR_X", "RIP_ADDR_Y", "RIP_ADDR_W", "OFFSET_X", "SHIFT_OP_X", "DIST_OP_X", "IDENTIFICATION", "RESERVED", "STATIC_RECORD_LAYOUT",
        "ALIGNMENT_BYTE", "ALIGNMENT_WORD", "ALIGNMENT_LONG", "ALIGNMENT_INT64", "ALIGNMENT_FLOAT16_IEEE", "ALIGNMENT_FLOAT32_IEEE", "ALIGNMENT_FLOAT64_IEEE",
        "COEFFS", "COEFFS_LINEAR", "COMPU_TAB_REF", "FORMULA", "FORMULA_INV", "REF_UNIT", "STATUS_STRING_REF", "DEFAULT_VALUE", "DEFAULT_VALUE_NUMERIC",
        "CAN_ID_MASTER", "CAN_ID_SLAVE", "CAN_ID_BROADCAST", "BAUDRATE", "SAMPLE_POINT", "SAMPLE_RATE", "BTL_CYCLES", "SJW", "SYNC_EDGE", "MAX_DLC",
        "MAX_DLC_REQUIRED", "MAX_BUS_LOAD", "CAN_FD", "BIT_MASK", "BIT_OPERATION", "FORMAT", "PHYS_UNIT", "DISPLAY_IDENTIFIER", "DEPOSIT",
        "EXTENDED_LIMITS", "SYMBOL_LINK", "MONOTONY", "FIX_AXIS_PAR", "FIX_AXIS_PAR_DIST", "AXIS_PTS_REF", "CURVE_AXIS_REF", "MAX_GRAD",
        "STEP_SIZE", "CALIBRATION_ACCESS", "COMPARISON_QUANTITY", "GUARD_RAILS", "DISCRETE", "LAYOUT", "MAX_REFRESH", "ERROR_MASK",
        "ADDRESS_TYPE", "MODEL_LINK", "ECU_ADDRESS_EXTENSION", "VIRTUAL", "ALIAS", "NO_RESCALE_X", "NO_RESCALE_Y",
    };

    private static bool IsKeyword(string text) => LineKeywords.Contains(text);
}
