using System.Globalization;
using System.Text;

namespace CanToolBox.Diagnostics;

/// <summary>How a field of a data identifier holds its value.</summary>
public enum DiagnosticFieldKind
{
    Unsigned,
    Signed,
    Float,
    Ascii,
    Bcd,
    Hex,
}

/// <summary>One value inside a data identifier's record.</summary>
public sealed record DiagnosticField
{
    /// <summary>Empty when the data identifier holds only this value.</summary>
    public string Name { get; init; } = string.Empty;

    public DiagnosticFieldKind Kind { get; init; }

    /// <summary>The first (most significant) bit, counted from bit 7 of byte 0.</summary>
    public int StartBit { get; init; }

    /// <summary>0 for text, BCD or hex that runs to the end of the record.</summary>
    public int BitLength { get; init; }

    public bool LittleEndian { get; init; }

    public double Factor { get; init; } = 1;

    public double Offset { get; init; }

    public string Unit { get; init; } = string.Empty;

    /// <summary>Texts for raw values.</summary>
    public IReadOnlyDictionary<long, string> Values { get; init; } = new Dictionary<long, string>();

    /// <summary>True when the value is the raw integer itself.</summary>
    public bool IsPlainInteger => Kind is DiagnosticFieldKind.Unsigned or DiagnosticFieldKind.Signed && Factor == 1 && Offset == 0;
}

/// <summary>A data identifier (DID) and what its record holds.</summary>
/// <param name="Fields">Empty when only the name is known.</param>
public sealed record DiagnosticDid(ushort Id, string Name, IReadOnlyList<DiagnosticField> Fields);

/// <summary>A decoded value, or a line of a decoded answer.</summary>
/// <param name="Value">The number, for numeric fields.</param>
/// <param name="Text">The value as shown, with its unit.</param>
public sealed record DiagnosticValue(string Name, string Text, double? Value = null, string Unit = "");

/// <summary>
/// Names for one ECU's diagnostics: data identifiers with their values, trouble codes and routines, from a text
/// file (<c>.diag</c>):
/// <code>
/// ecu "Engine"
/// did 0100 "Engine speed" u16 factor 0.25 unit "rpm"
/// did 0300 "Variant coding"
///   field "Cruise control" u1 at 0.0 values 0="off" 1="on"
/// dtc P0301-00 "Cylinder 1 misfire"
/// routine 0202 "Self test"
/// </code>
/// Immutable, so it may be used from any thread.
/// </summary>
public sealed class DiagnosticDatabase
{
    public const string Extension = ".diag";

    public const string DialogFilter = "Diagnostic names (*.diag)|*.diag|All files (*.*)|*.*";

    private readonly SortedDictionary<ushort, DiagnosticDid> _dids = [];
    private readonly SortedDictionary<uint, string> _dtcs = [];
    private readonly SortedDictionary<ushort, string> _baseDtcs = [];
    private readonly SortedDictionary<ushort, string> _routines = [];

    private DiagnosticDatabase()
    {
    }

    /// <summary>No file: only the standard data identifiers' names.</summary>
    public static DiagnosticDatabase Empty { get; } = new();

    public string EcuName { get; private set; } = string.Empty;

    public IReadOnlyCollection<DiagnosticDid> Dids => _dids.Values;

    /// <summary>Trouble codes by their three bytes.</summary>
    public IReadOnlyDictionary<uint, string> Dtcs => _dtcs;

    /// <summary>Trouble codes given without a failure type (<c>P0301</c>), by their upper two bytes.</summary>
    public IReadOnlyDictionary<ushort, string> BaseDtcs => _baseDtcs;

    public IReadOnlyDictionary<ushort, string> Routines => _routines;

    public bool IsEmpty => _dids.Count + _dtcs.Count + _baseDtcs.Count + _routines.Count == 0;

    public override string ToString() =>
        $"{(EcuName.Length > 0 ? EcuName + ": " : string.Empty)}{_dids.Count} data identifiers, {_dtcs.Count + _baseDtcs.Count} trouble codes, {_routines.Count} routines";

    /// <summary>Reads a file; a <see cref="FormatException"/> names the line that is wrong.</summary>
    public static DiagnosticDatabase Load(string path) => Parse(File.ReadAllText(path));

    public static DiagnosticDatabase Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new Parser().Parse(text);
    }

    // ---------------------------------------------------------------- lookup

    public DiagnosticDid? FindDid(ushort id) => _dids.GetValueOrDefault(id);

    /// <summary>The file's name for a data identifier, or the standard one (ISO 14229-1 annex C), or null.</summary>
    public string? DidName(ushort id) => FindDid(id)?.Name ?? Uds.DataIdentifierName(id);

    /// <summary>"0100 Engine speed", or "0100" when it has no name.</summary>
    public string DidTitle(ushort id) => DidName(id) is { } name ? $"{id:X4} {name}" : $"{id:X4}";

    /// <summary>A data identifier from its name in this file, or from hex such as <c>F190</c>.</summary>
    public bool TryFindDid(string text, out ushort id)
    {
        ArgumentNullException.ThrowIfNull(text);
        string t = text.Trim();
        foreach (DiagnosticDid d in _dids.Values)
        {
            if (!d.Name.Equals(t, StringComparison.OrdinalIgnoreCase)) continue;
            id = d.Id;
            return true;
        }

        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        id = 0;
        return t.Length is > 0 and <= 4 && ushort.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>What a three-byte trouble code means: the exact code, or else its code without the failure type.</summary>
    public string? DtcText(uint code) => _dtcs.TryGetValue(code, out string? text) ? text : _baseDtcs.GetValueOrDefault((ushort)(code >> 8));

    /// <summary>What a code written as <c>P0301</c> (OBD-II) or <c>P0301-00</c> means, or null.</summary>
    public string? DtcText(string code)
    {
        if (!TryParseDtc(code, out uint full, out bool hasFailureType)) return null;
        return hasFailureType ? DtcText(full) : _baseDtcs.GetValueOrDefault((ushort)(full >> 8)) ?? _dtcs.GetValueOrDefault(full);
    }

    public string? RoutineName(ushort id) => _routines.GetValueOrDefault(id);

    // ---------------------------------------------------------------- decoding

    /// <summary>The values in a data identifier's record (without the echoed DID); text or hex when the file does not describe it.</summary>
    public IReadOnlyList<DiagnosticValue> Decode(ushort did, ReadOnlySpan<byte> data)
    {
        if (FindDid(did) is not { Fields.Count: > 0 } info) return [new DiagnosticValue(string.Empty, Raw(data))];
        var values = new List<DiagnosticValue>(info.Fields.Count);
        int covered = 0;
        foreach (DiagnosticField f in info.Fields)
        {
            int length = f.BitLength == 0 ? Math.Max(0, data.Length * 8 - f.StartBit) : f.BitLength;
            covered = Math.Max(covered, f.StartBit + length);
            values.Add(f.StartBit + length > data.Length * 8
                ? new DiagnosticValue(f.Name, "(not in the answer)")
                : DecodeField(f, data, length));
        }

        int used = (covered + 7) / 8;
        if (used < data.Length) values.Add(new DiagnosticValue("More bytes", UdsClient.Hex(data[used..])));
        return values;
    }

    /// <summary>
    /// What a positive answer says, for ReadDataByIdentifier with one DID, reportDTCByStatusMask and RoutineControl;
    /// empty for anything else. Names are complete: "0100 Engine speed", "P0301-00".
    /// </summary>
    public IReadOnlyList<DiagnosticValue> DescribeAnswer(ReadOnlySpan<byte> request, ReadOnlySpan<byte> answer)
    {
        if (request.Length < 2 || answer.Length < 2 || answer[0] != request[0] + 0x40) return [];
        switch (request[0])
        {
            case 0x22 when request.Length == 3 && answer.Length >= 3 && answer[1] == request[1] && answer[2] == request[2]:
                ushort did = (ushort)((answer[1] << 8) | answer[2]);
                string title = DidTitle(did);
                if (FindDid(did) is not { Fields.Count: > 0 })
                {
                    // Nothing says what the bytes are: show text as text, and leave the rest to the caller's hex.
                    return UdsClient.AsText(answer[3..]) is { Length: > 0 } plain ? [new DiagnosticValue(title, $"\"{plain}\"")]
                        : DidName(did) is not null ? [new DiagnosticValue(title, UdsClient.Hex(answer[3..]))]
                        : [];
                }

                return [.. Decode(did, answer[3..]).Select(v => v with { Name = v.Name.Length == 0 ? title : $"{title} · {v.Name}" })];
            case 0x19 when request[1] == 0x02 && answer[1] == 0x02:
                var dtcs = new List<DiagnosticValue>();
                for (int i = 3; i + 3 < answer.Length; i += 4)
                {
                    dtcs.Add(Describe(new UdsDtc((uint)((answer[i] << 16) | (answer[i + 1] << 8) | answer[i + 2]), answer[i + 3])));
                }

                return dtcs;
            case 0x31 when answer.Length >= 4:
                ushort routine = (ushort)((answer[2] << 8) | answer[3]);
                string status = answer.Length > 4 ? UdsClient.Hex(answer[4..]) : "no status";
                return RoutineName(routine) is { } name ? [new DiagnosticValue($"Routine {routine:X4} {name}", status)] : [];
            default:
                return [];
        }
    }

    /// <summary>A trouble code with its text and status.</summary>
    public DiagnosticValue Describe(UdsDtc dtc)
    {
        string status = $"status 0x{dtc.Status:X2}: {dtc.StatusText}";
        return new DiagnosticValue(dtc.Name, DtcText(dtc.Code) is { } text ? $"{text}  ({status})" : status);
    }

    private static string Raw(ReadOnlySpan<byte> data)
    {
        string hex = UdsClient.Hex(data);
        return UdsClient.AsText(data) is { Length: > 0 } text ? $"\"{text}\"  ({hex})" : $"{hex}  ({data.Length} bytes)";
    }

    private static DiagnosticValue DecodeField(DiagnosticField f, ReadOnlySpan<byte> data, int bits)
    {
        switch (f.Kind)
        {
            case DiagnosticFieldKind.Ascii:
                ReadOnlySpan<byte> text = data.Slice(f.StartBit / 8, bits / 8);
                return new DiagnosticValue(f.Name, UdsClient.AsText(text) is { } s ? $"\"{s}\"" : text.Length == 0 ? "\"\"" : UdsClient.Hex(text) + "  (not text)");
            case DiagnosticFieldKind.Bcd:
                return new DiagnosticValue(f.Name, Convert.ToHexString(data.Slice(f.StartBit / 8, bits / 8)));
            case DiagnosticFieldKind.Hex:
                return new DiagnosticValue(f.Name, UdsClient.Hex(data.Slice(f.StartBit / 8, bits / 8)));
        }

        ulong raw = ReadBits(data, f.StartBit, bits, f.LittleEndian);
        if (f.Kind == DiagnosticFieldKind.Float)
        {
            double real = bits == 32 ? BitConverter.UInt32BitsToSingle((uint)raw) : BitConverter.UInt64BitsToDouble(raw);
            return Number(f, real * f.Factor + f.Offset, null);
        }

        Int128 integer = f.Kind == DiagnosticFieldKind.Signed ? SignExtend(raw, bits) : raw;
        if (integer <= long.MaxValue && f.Values.TryGetValue((long)integer, out string? named))
        {
            return new DiagnosticValue(f.Name, $"{named}  ({integer.ToString(CultureInfo.InvariantCulture)})", (double)integer * f.Factor + f.Offset, f.Unit);
        }

        return Number(f, (double)integer * f.Factor + f.Offset, f.IsPlainInteger ? integer.ToString(CultureInfo.InvariantCulture) : null);
    }

    private static DiagnosticValue Number(DiagnosticField f, double value, string? exact)
    {
        string text = exact ?? value.ToString("G12", CultureInfo.InvariantCulture);
        return new DiagnosticValue(f.Name, f.Unit.Length > 0 ? $"{text} {f.Unit}" : text, value, f.Unit);
    }

    private static ulong ReadBits(ReadOnlySpan<byte> data, int start, int length, bool littleEndian)
    {
        ulong raw = 0;
        if (littleEndian)
        {
            for (int i = length / 8 - 1; i >= 0; i--) raw = (raw << 8) | data[start / 8 + i];
            return raw;
        }

        for (int bit = start; bit < start + length; bit++) raw = (raw << 1) | (uint)((data[bit / 8] >> (7 - bit % 8)) & 1);
        return raw;
    }

    private static long SignExtend(ulong raw, int bits) => (long)(raw << (64 - bits)) >> (64 - bits);

    // ---------------------------------------------------------------- encoding

    /// <summary>
    /// The record to write for a data identifier that holds one value, from that value as text: a number in its unit,
    /// a value's name, or the text itself. Throws <see cref="FormatException"/> when the value does not fit, or the
    /// identifier holds several values and has to be written as bytes.
    /// </summary>
    public byte[] Encode(ushort did, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (FindDid(did) is not { } info || info.Fields.Count == 0) throw new FormatException($"{DidTitle(did)} is not described in the diagnostic file; write its bytes.");
        if (info.Fields.Count > 1) throw new FormatException($"{DidTitle(did)} holds {info.Fields.Count} values; write its bytes.");
        DiagnosticField f = info.Fields[0];
        if (f.StartBit != 0 || f.BitLength % 8 != 0) throw new FormatException($"{DidTitle(did)} does not fill whole bytes; write its bytes.");
        string t = text.Trim();
        switch (f.Kind)
        {
            case DiagnosticFieldKind.Ascii:
                if (t.Length >= 2 && t[0] == '"' && t[^1] == '"') t = t[1..^1];
                if (t.Any(c => c is < ' ' or > '~')) throw new FormatException("Only plain ASCII text can be written.");
                return Fixed(Encoding.ASCII.GetBytes(t), "characters");
            case DiagnosticFieldKind.Bcd:
                if (t.Any(c => !char.IsAsciiDigit(c))) throw new FormatException($"'{text}' is not decimal digits.");
                return Fixed(UdsClient.ParseHex(t), "bytes");
            case DiagnosticFieldKind.Hex:
                return Fixed(UdsClient.ParseHex(t), "bytes");
        }

        ulong raw;
        if (f.Kind == DiagnosticFieldKind.Float)
        {
            double real = (ParseNumber(t) - f.Offset) / f.Factor;
            raw = f.BitLength == 32 ? BitConverter.SingleToUInt32Bits((float)real) : BitConverter.DoubleToUInt64Bits(real);
            if (f.BitLength == 32 && !float.IsFinite((float)real)) throw new FormatException($"{text} does not fit.");
        }
        else
        {
            raw = EncodeInteger(f, t);
        }

        byte[] bytes = new byte[f.BitLength / 8];
        for (int i = 0; i < bytes.Length; i++) bytes[f.LittleEndian ? i : bytes.Length - 1 - i] = (byte)(raw >> (8 * i));
        return bytes;

        byte[] Fixed(byte[] b, string what) => f.BitLength == 0 || b.Length == f.BitLength / 8
            ? b
            : throw new FormatException($"{DidTitle(did)} takes {f.BitLength / 8} {what}, not {b.Length}.");
    }

    private static ulong EncodeInteger(DiagnosticField f, string text)
    {
        Int128 value;
        KeyValuePair<long, string> named = f.Values.FirstOrDefault(v => v.Value.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (named.Value is not null)
        {
            value = named.Key;
        }
        else if (f.IsPlainInteger)
        {
            if (!Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) throw new FormatException($"'{text}' is not a whole number{(f.Values.Count > 0 ? " or one of: " + string.Join(", ", f.Values.Values) : string.Empty)}.");
        }
        else
        {
            double raw = Math.Round((ParseNumber(text) - f.Offset) / f.Factor);
            if (Math.Abs(raw) > 1e30) throw new FormatException($"{text} is out of range.");
            value = (Int128)raw;
        }

        Int128 span = (Int128)1 << f.BitLength;
        Int128 min = f.Kind == DiagnosticFieldKind.Signed ? -(span / 2) : 0;
        Int128 max = (f.Kind == DiagnosticFieldKind.Signed ? span / 2 : span) - 1;
        if (value < min || value > max)
        {
            string a = ((double)min * f.Factor + f.Offset).ToString("G12", CultureInfo.InvariantCulture);
            string b = ((double)max * f.Factor + f.Offset).ToString("G12", CultureInfo.InvariantCulture);
            throw new FormatException($"{text} is out of range: {(f.Factor < 0 ? b : a)} to {(f.Factor < 0 ? a : b)}{(f.Unit.Length > 0 ? " " + f.Unit : string.Empty)}.");
        }

        return unchecked((ulong)(UInt128)value);
    }

    private static double ParseNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : throw new FormatException($"'{text}' is not a number.");

    // ---------------------------------------------------------------- trouble codes

    /// <summary><c>P0301</c>, <c>P0301-00</c> or six hex digits (<c>030100</c>).</summary>
    internal static bool TryParseDtc(string text, out uint code, out bool hasFailureType)
    {
        code = 0;
        hasFailureType = true;
        string t = (text ?? string.Empty).Trim().ToUpperInvariant();
        if (t.StartsWith("0X", StringComparison.Ordinal)) t = t[2..];
        if (t.Length == 6 && uint.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)) return true;
        if (t.Length is not (5 or 8)) return false;
        int system = "PCBU".IndexOf(t[0], StringComparison.Ordinal);
        if (system < 0 || t[1] is < '0' or > '3') return false;
        if (!uint.TryParse(t.AsSpan(2, 3), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint low)) return false;
        uint type = 0;
        hasFailureType = t.Length == 8;
        if (hasFailureType && (t[5] != '-' || !uint.TryParse(t.AsSpan(6, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out type))) return false;
        code = (uint)(((system << 14) | ((t[1] - '0') << 12) | (int)low) << 8) | type;
        return true;
    }

    // ---------------------------------------------------------------- the file

    private readonly record struct Token(string Text, bool Quoted);

    private sealed class Parser
    {
        private readonly DiagnosticDatabase _db = new();
        private readonly Dictionary<string, ushort> _names = new(StringComparer.OrdinalIgnoreCase);
        private List<Token> _tokens = [];
        private int _at;
        private DiagnosticDid? _did;
        private List<DiagnosticField> _fields = [];
        private bool _single;
        private int _cursor; // where the next field starts; -1 after one that runs to the end

        public DiagnosticDatabase Parse(string text)
        {
            string[] lines = text.TrimStart('\uFEFF').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                try
                {
                    _tokens = Split(lines[i]);
                    _at = 0;
                    if (_tokens.Count > 0) Line();
                }
                catch (FormatException ex)
                {
                    throw new FormatException($"Line {i + 1}: {ex.Message}");
                }
            }

            EndDid();
            return _db;
        }

        private void Line()
        {
            string keyword = Word("ecu, did, field, dtc or routine").ToLowerInvariant();
            if (keyword != "field") EndDid();
            switch (keyword)
            {
                case "ecu":
                    _db.EcuName = Quoted("the ECU's name");
                    break;
                case "did":
                    Did();
                    break;
                case "field":
                    if (_did is null) throw new FormatException("A field belongs under a did line.");
                    if (_single) throw new FormatException("The did line already says what the identifier holds.");
                    Field(Quoted("the field's name"));
                    break;
                case "dtc":
                    string code = Word("the trouble code, such as P0301-00");
                    if (!TryParseDtc(code, out uint dtc, out bool full)) throw new FormatException($"'{code}' is not a trouble code such as P0301, P0301-00 or 030100.");
                    string meaning = Quoted("what the code means");
                    if (!(full ? _db._dtcs.TryAdd(dtc, meaning) : _db._baseDtcs.TryAdd((ushort)(dtc >> 8), meaning))) throw new FormatException($"{code} is given twice.");
                    break;
                case "routine":
                    ushort routine = Id("routine identifier");
                    if (!_db._routines.TryAdd(routine, Quoted("the routine's name"))) throw new FormatException($"Routine {routine:X4} is given twice.");
                    break;
                default:
                    throw new FormatException($"'{keyword}' is not ecu, did, field, dtc or routine.");
            }

            if (_at < _tokens.Count) throw new FormatException($"Unexpected '{_tokens[_at].Text}'.");
        }

        private void Did()
        {
            ushort id = Id("data identifier");
            string name = Quoted("the identifier's name");
            if (_db._dids.ContainsKey(id)) throw new FormatException($"DID {id:X4} is given twice.");
            if (!_names.TryAdd(name, id)) throw new FormatException($"DID {_names[name]:X4} is already called \"{name}\".");
            _did = new DiagnosticDid(id, name, []);
            _fields = [];
            _cursor = 0;
            _single = false;
            if (_at < _tokens.Count)
            {
                Field(string.Empty);
                _single = true;
            }

            _db._dids.Add(id, _did);
        }

        private void EndDid()
        {
            if (_did is null) return;
            _db._dids[_did.Id] = _did with { Fields = _fields };
            _did = null;
        }

        private void Field(string name)
        {
            if (_fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new FormatException($"The field \"{name}\" is given twice.");
            (DiagnosticFieldKind kind, int bits) = Type(Word("the type, such as u8, s16, f32, ascii or hex").ToLowerInvariant());
            bool numeric = kind is DiagnosticFieldKind.Unsigned or DiagnosticFieldKind.Signed or DiagnosticFieldKind.Float;
            if (!numeric && _at < _tokens.Count && !_tokens[_at].Quoted && char.IsAsciiDigit(_tokens[_at].Text[0]))
            {
                int bytes = Integer("number of bytes", 1, 4096);
                bits = bytes * 8;
            }

            int start = _cursor;
            bool littleEndian = false;
            double factor = 1, offset = 0;
            string unit = string.Empty;
            var values = new Dictionary<long, string>();
            var seen = new HashSet<string>();
            while (_at < _tokens.Count)
            {
                string option = Word("at, le, factor, offset, unit or values").ToLowerInvariant();
                if (!seen.Add(option)) throw new FormatException($"'{option}' is given twice.");
                if (!numeric && option != "at") throw new FormatException($"'{option}' is for numbers.");
                switch (option)
                {
                    case "at":
                        start = At(bits);
                        break;
                    case "le":
                        littleEndian = true;
                        break;
                    case "factor":
                        factor = ParseNumber(Word("the factor"));
                        if (factor == 0) throw new FormatException("The factor cannot be 0.");
                        break;
                    case "offset":
                        offset = ParseNumber(Word("the offset"));
                        break;
                    case "unit":
                        unit = Quoted("the unit");
                        break;
                    case "values":
                        if (kind == DiagnosticFieldKind.Float) throw new FormatException("'values' is for whole numbers.");
                        Values(values);
                        break;
                    default:
                        throw new FormatException($"'{option}' is not at, le, factor, offset, unit or values.");
                }
            }

            if (start < 0) throw new FormatException("The field before runs to the end of the record; give this one's place with 'at'.");
            if ((littleEndian || kind is not (DiagnosticFieldKind.Unsigned or DiagnosticFieldKind.Signed)) && (start % 8 != 0 || bits % 8 != 0))
            {
                throw new FormatException(littleEndian ? "Little-endian values have to fill whole bytes." : "This type has to start on a whole byte.");
            }

            _fields.Add(new DiagnosticField { Name = name, Kind = kind, StartBit = start, BitLength = bits, LittleEndian = littleEndian, Factor = factor, Offset = offset, Unit = unit, Values = values });
            _cursor = bits == 0 ? -1 : start + bits;
        }

        private static (DiagnosticFieldKind Kind, int Bits) Type(string type)
        {
            switch (type)
            {
                case "ascii":
                    return (DiagnosticFieldKind.Ascii, 0);
                case "bcd":
                    return (DiagnosticFieldKind.Bcd, 0);
                case "hex":
                    return (DiagnosticFieldKind.Hex, 0);
                case "f32":
                    return (DiagnosticFieldKind.Float, 32);
                case "f64":
                    return (DiagnosticFieldKind.Float, 64);
            }

            if (type[0] is 'u' or 's' && int.TryParse(type.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int bits) && bits is >= 1 and <= 64)
            {
                return (type[0] == 'u' ? DiagnosticFieldKind.Unsigned : DiagnosticFieldKind.Signed, bits);
            }

            throw new FormatException($"'{type}' is not a type: u1 to u64, s1 to s64, f32, f64, ascii, bcd or hex.");
        }

        /// <summary><c>at 2</c>: from byte 2 on. <c>at 2.3</c>: the lowest bit is bit 3 of byte 2 (bit 0 is the least significant).</summary>
        private int At(int bits)
        {
            string text = Word("the byte, or byte.bit");
            string[] parts = text.Split('.');
            if (parts.Length > 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int at) || at > 4095)
            {
                throw new FormatException($"'{text}' is not a place such as 2 (byte) or 2.3 (byte.bit).");
            }

            if (parts.Length == 1) return at * 8;
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int bit) || bit > 7) throw new FormatException($"'{text}': bits run from 0 to 7.");
            if (bits == 0 || bit + bits > 8) throw new FormatException($"'{text}': with a bit number the field has to fit in that byte.");
            return at * 8 + 8 - bit - bits;
        }

        private void Values(Dictionary<long, string> values)
        {
            while (_at + 1 < _tokens.Count && !_tokens[_at].Quoted && _tokens[_at].Text.EndsWith('='))
            {
                string number = _tokens[_at++].Text[..^1];
                bool ok = number.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? long.TryParse(number.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long value)
                    : long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
                if (!ok) throw new FormatException($"'{number}' is not a whole number.");
                if (!values.TryAdd(value, Quoted("the value's text"))) throw new FormatException($"The value {number} is given twice.");
            }

            if (values.Count == 0) throw new FormatException("After 'values' come pairs such as 0=\"off\" 1=\"on\".");
        }

        private ushort Id(string what)
        {
            string text = Word("the " + what);
            string t = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
            return t.Length is > 0 and <= 4 && ushort.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort id)
                ? id
                : throw new FormatException($"'{text}' is not a {what}: four hex digits, such as F190.");
        }

        private int Integer(string what, int min, int max)
        {
            string text = Word("the " + what);
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
                ? n
                : throw new FormatException($"'{text}' is not a {what} from {min} to {max}.");
        }

        private string Word(string what)
        {
            if (_at >= _tokens.Count || _tokens[_at].Quoted) throw new FormatException($"Expected {what}{(_at < _tokens.Count ? $", not \"{_tokens[_at].Text}\"" : string.Empty)}.");
            return _tokens[_at++].Text;
        }

        private string Quoted(string what)
        {
            if (_at >= _tokens.Count || !_tokens[_at].Quoted) throw new FormatException($"Expected {what} in \"quotes\"{(_at < _tokens.Count ? $", not '{_tokens[_at].Text}'" : string.Empty)}.");
            return _tokens[_at++].Text;
        }

        /// <summary>Words and "quoted texts" ("" is a quote inside one); # starts a comment.</summary>
        private static List<Token> Split(string line)
        {
            var tokens = new List<Token>();
            int i = 0;
            while (i < line.Length)
            {
                char c = line[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                }
                else if (c == '#')
                {
                    break;
                }
                else if (c == '"')
                {
                    var text = new StringBuilder();
                    i++;
                    while (true)
                    {
                        if (i >= line.Length) throw new FormatException("A quote is not closed.");
                        if (line[i] == '"')
                        {
                            if (i + 1 >= line.Length || line[i + 1] != '"') break;
                            i++;
                        }

                        text.Append(line[i++]);
                    }

                    i++;
                    tokens.Add(new Token(text.ToString().Trim(), true));
                }
                else
                {
                    int start = i;
                    while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] is not ('"' or '#')) i++;
                    tokens.Add(new Token(line[start..i], false));
                }
            }

            return tokens;
        }
    }
}
