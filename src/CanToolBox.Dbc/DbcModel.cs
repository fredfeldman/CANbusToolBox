using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>Bit order of a signal: Intel (<c>@1</c>) or Motorola (<c>@0</c>).</summary>
public enum SignalByteOrder
{
    LittleEndian,
    BigEndian,
}

/// <summary>How the raw bits are read: an integer, or an IEEE float (<c>SIG_VALTYPE_</c>).</summary>
public enum SignalValueType
{
    Integer,
    Float32,
    Float64,
}

/// <summary>Something a DBC file can attach a comment and attributes to.</summary>
public abstract class DbcObject
{
    public string Comment { get; internal set; } = string.Empty;

    /// <summary>Attribute values, defaults included: a <see cref="double"/> for INT, HEX and FLOAT, a string for STRING and ENUM.</summary>
    public IReadOnlyDictionary<string, object> Attributes => MutableAttributes;

    internal Dictionary<string, object> MutableAttributes { get; } = new(StringComparer.Ordinal);

    public double? NumberAttribute(string name) => Attributes.TryGetValue(name, out object? v) && v is double d ? d : null;

    public string? TextAttribute(string name) => Attributes.TryGetValue(name, out object? v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
}

public sealed class DbcNode : DbcObject
{
    public required string Name { get; init; }
}

/// <summary>One signal of a message.</summary>
public sealed class DbcSignal : DbcObject
{
    public required string Name { get; init; }

    /// <summary>For Intel the lowest bit; for Motorola the highest bit, in DBC (sawtooth) bit numbering.</summary>
    public int StartBit { get; init; }

    public int Length { get; init; }

    public SignalByteOrder ByteOrder { get; init; }

    public bool IsSigned { get; init; }

    public double Factor { get; init; } = 1;

    public double Offset { get; init; }

    public double Minimum { get; init; }

    public double Maximum { get; init; }

    public string Unit { get; init; } = string.Empty;

    public IReadOnlyList<string> Receivers { get; init; } = [];

    public SignalValueType ValueType { get; internal set; }

    /// <summary>This signal selects which multiplexed signals are present (<c>M</c>, or <c>mNM</c> for extended multiplexing).</summary>
    public bool IsMultiplexor { get; init; }

    /// <summary>The multiplexor value from <c>mN</c>; null when the signal is not multiplexed.</summary>
    public long? MultiplexValue { get; init; }

    /// <summary>The signal that switches this one in and out; null when it is always present.</summary>
    public DbcSignal? MultiplexorSignal { get; internal set; }

    /// <summary>Multiplexor values for which this signal is present.</summary>
    public IReadOnlyList<(long Low, long High)> MultiplexRanges { get; internal set; } = [];

    public bool IsMultiplexed => MultiplexorSignal is not null || MultiplexValue is not null;

    /// <summary>Texts for raw values, from <c>VAL_</c>.</summary>
    public IReadOnlyDictionary<long, string> ValueDescriptions { get; internal set; } = new Dictionary<long, string>();

    /// <summary>The raw value to start from when building a frame (<c>GenSigStartValue</c>), or 0.</summary>
    public ulong InitialRaw { get; internal set; }

    /// <summary>Decimal places the factor needs, used to round displayed values; -1 for float signals.</summary>
    public int Decimals
    {
        get
        {
            if (ValueType != SignalValueType.Integer) return -1;
            double f = Math.Abs(Factor);
            for (int d = 0; d <= 9; d++)
            {
                if (Math.Abs(f * Math.Pow(10, d) - Math.Round(f * Math.Pow(10, d))) < 1e-9) return d;
            }

            return 9;
        }
    }

    /// <summary>Reads the raw bits. False when the signal does not fit in <paramref name="data"/>.</summary>
    public bool TryGetRaw(ReadOnlySpan<byte> data, out ulong raw)
    {
        raw = 0;
        if (Length is < 1 or > 64 || StartBit < 0) return false;
        if (ByteOrder == SignalByteOrder.LittleEndian)
        {
            if ((StartBit + Length - 1) >> 3 >= data.Length) return false;
            for (int i = Length - 1; i >= 0; i--)
            {
                int pos = StartBit + i;
                raw = (raw << 1) | (uint)((data[pos >> 3] >> (pos & 7)) & 1);
            }

            return true;
        }

        int bit = StartBit;
        for (int i = 0; i < Length; i++)
        {
            if (bit < 0 || bit >> 3 >= data.Length) return false;
            raw = (raw << 1) | (uint)((data[bit >> 3] >> (bit & 7)) & 1);
            bit = NextMotorolaBit(bit);
        }

        return true;
    }

    /// <summary>Writes the raw bits. False (and nothing written) when the signal does not fit in <paramref name="data"/>.</summary>
    public bool TrySetRaw(Span<byte> data, ulong raw)
    {
        if (!Fits(data.Length)) return false;
        if (ByteOrder == SignalByteOrder.LittleEndian)
        {
            for (int i = 0; i < Length; i++)
            {
                SetBit(data, StartBit + i, ((raw >> i) & 1) != 0);
            }

            return true;
        }

        int bit = StartBit;
        for (int i = Length - 1; i >= 0; i--)
        {
            SetBit(data, bit, ((raw >> i) & 1) != 0);
            bit = NextMotorolaBit(bit);
        }

        return true;
    }

    /// <summary>Whether the signal fits in a payload of this many bytes.</summary>
    public bool Fits(int length)
    {
        if (Length is < 1 or > 64 || StartBit < 0) return false;
        if (ByteOrder == SignalByteOrder.LittleEndian) return (StartBit + Length - 1) >> 3 < length;
        int bit = StartBit;
        for (int i = 0; i < Length; i++)
        {
            if (bit < 0 || bit >> 3 >= length) return false;
            bit = NextMotorolaBit(bit);
        }

        return true;
    }

    /// <summary>The raw value as a number: sign-extended when signed. Floats give their bit pattern as an integer.</summary>
    public long RawAsInteger(ulong raw)
    {
        if (!IsSigned || ValueType != SignalValueType.Integer || Length >= 64) return (long)raw;
        ulong sign = 1UL << (Length - 1);
        return (raw & sign) != 0 ? (long)(raw | ~((sign << 1) - 1)) : (long)raw;
    }

    public double ToPhysical(ulong raw) => ValueType switch
    {
        SignalValueType.Float32 => (BitConverter.Int32BitsToSingle((int)(uint)raw) * Factor) + Offset,
        SignalValueType.Float64 => (BitConverter.Int64BitsToDouble((long)raw) * Factor) + Offset,
        _ => ((IsSigned ? RawAsInteger(raw) : (double)raw) * Factor) + Offset,
    };

    /// <summary>The raw value nearest to <paramref name="physical"/>, limited to what the bits can hold.</summary>
    public ulong ToRaw(double physical)
    {
        double scaled = Factor == 0 ? 0 : (physical - Offset) / Factor;
        switch (ValueType)
        {
            case SignalValueType.Float32:
                return (uint)BitConverter.SingleToInt32Bits((float)scaled);
            case SignalValueType.Float64:
                return (ulong)BitConverter.DoubleToInt64Bits(scaled);
        }

        double r = Math.Round(scaled, MidpointRounding.AwayFromZero);
        ulong mask = Length >= 64 ? ulong.MaxValue : (1UL << Length) - 1;
        if (IsSigned)
        {
            double lo = -Math.Pow(2, Length - 1);
            double hi = Math.Pow(2, Length - 1) - 1;
            long v = (long)Math.Clamp(r, lo, hi);
            return (ulong)v & mask;
        }

        return (ulong)Math.Clamp(r, 0, (double)mask) & mask;
    }

    /// <summary>The value-table text for a raw value, if there is one.</summary>
    public string? Describe(ulong raw) => ValueDescriptions.TryGetValue(RawAsInteger(raw), out string? text) ? text : null;

    /// <summary>The physical value as text, rounded to the factor's resolution.</summary>
    public string FormatValue(double physical)
    {
        int decimals = Decimals;
        if (decimals < 0) return physical.ToString("G7", CultureInfo.InvariantCulture);
        return Math.Round(physical, decimals).ToString("0." + new string('#', Math.Max(decimals, 0)), CultureInfo.InvariantCulture);
    }

    /// <summary>Whether this signal is present, given the payload's multiplexor values.</summary>
    public bool IsActive(ReadOnlySpan<byte> data) => IsActive(data, 0);

    /// <summary>Whether this signal is present when its multiplexor has <paramref name="multiplexorRaw"/>.</summary>
    public bool IsSelectedBy(long multiplexorRaw)
    {
        if (MultiplexRanges.Count == 0) return MultiplexValue == multiplexorRaw;
        foreach ((long low, long high) in MultiplexRanges)
        {
            if (multiplexorRaw >= low && multiplexorRaw <= high) return true;
        }

        return false;
    }

    /// <summary>
    /// The payload bits this signal covers, as DBC bit numbers (byte × 8 + bit, bit 0 the lowest), from the
    /// least significant bit of the value up. Empty when the signal is malformed.
    /// </summary>
    public IReadOnlyList<int> BitPositions()
    {
        if (Length is < 1 or > 64 || StartBit < 0) return [];
        var bits = new int[Length];
        if (ByteOrder == SignalByteOrder.LittleEndian)
        {
            for (int i = 0; i < Length; i++) bits[i] = StartBit + i;
            return bits;
        }

        // Motorola: StartBit is the most significant bit; walk down to the least.
        int bit = StartBit;
        for (int i = Length - 1; i >= 0; i--)
        {
            bits[i] = bit;
            bit = NextMotorolaBit(bit);
        }

        return bits;
    }

    public override string ToString() => Name;

    private bool IsActive(ReadOnlySpan<byte> data, int depth)
    {
        if (!IsMultiplexed) return true;
        if (MultiplexorSignal is not { } mux || depth > 16) return false;
        if (!mux.IsActive(data, depth + 1) || !mux.TryGetRaw(data, out ulong raw)) return false;
        return IsSelectedBy(mux.RawAsInteger(raw));
    }

    private static int NextMotorolaBit(int bit) => (bit & 7) == 0 ? bit + 15 : bit - 1;

    private static void SetBit(Span<byte> data, int pos, bool value)
    {
        byte m = (byte)(1 << (pos & 7));
        if (value) data[pos >> 3] |= m;
        else data[pos >> 3] &= (byte)~m;
    }
}

/// <summary>A signal value read from a frame.</summary>
public readonly record struct DecodedSignal(DbcSignal Signal, ulong Raw, double Value)
{
    public string? Description => Signal.Describe(Raw);

    /// <summary>The value with its unit, and the value-table text when there is one.</summary>
    public string Text
    {
        get
        {
            string text = Signal.FormatValue(Value);
            if (Signal.Unit.Length > 0) text += " " + Signal.Unit;
            return Description is { } d ? $"{text} ({d})" : text;
        }
    }
}

/// <summary>One message (<c>BO_</c>).</summary>
public sealed class DbcMessage : DbcObject
{
    private readonly List<DbcSignal> _signals = [];

    /// <summary>The identifier without the DBC's extended-ID flag.</summary>
    public required uint Id { get; init; }

    public required bool IsExtended { get; init; }

    public required string Name { get; init; }

    /// <summary>Payload length in bytes, as the DBC gives it.</summary>
    public int Size { get; init; }

    public string Transmitter { get; init; } = string.Empty;

    /// <summary>Further senders from <c>BO_TX_BU_</c>.</summary>
    public IReadOnlyList<string> Senders { get; internal set; } = [];

    public IReadOnlyList<DbcSignal> Signals => _signals;

    /// <summary>A CAN FD message (<c>VFrameFormat</c> StandardCAN_FD / ExtendedCAN_FD, or more than 8 bytes).</summary>
    public bool IsFd { get; internal set; }

    /// <summary>Sent with bit-rate switch when it is an FD message (<c>CANFD_BRS</c>, on unless the DBC says otherwise).</summary>
    public bool BitRateSwitch { get; internal set; } = true;

    /// <summary>A J1939 parameter group: matched by PGN whatever the source address and priority.</summary>
    public bool IsJ1939 { get; internal set; }

    public uint Pgn => J1939Id.Pgn(Id);

    /// <summary>A LIN frame from an LDF file: matched only by LIN frames, and built as one.</summary>
    public bool IsLin { get; internal set; }

    /// <summary>A LIN frame sent with the classic checksum (LIN 1.x clusters, and the diagnostic frames 3C/3D).</summary>
    public bool LinClassicChecksum { get; internal set; }

    /// <summary>Cycle time from <c>GenMsgCycleTime</c>, in milliseconds.</summary>
    public double? CycleTimeMs { get; internal set; }

    /// <summary>The ID as shown: "123", "18FEF100", or "LIN 10" for a LIN frame.</summary>
    public string IdText => IsLin
        ? "LIN " + Id.ToString("X2", CultureInfo.InvariantCulture)
        : Id.ToString(IsExtended ? "X8" : "X3", CultureInfo.InvariantCulture);

    /// <summary>The DBC's own identifier, with bit 31 set for 29-bit IDs.</summary>
    public uint DbcId => IsExtended ? Id | 0x8000_0000u : Id;

    public DbcSignal? FindSignal(string name) => _signals.Find(s => s.Name == name);

    internal void AddSignal(DbcSignal signal) => _signals.Add(signal);

    internal void InsertSignal(int index, DbcSignal signal) => _signals.Insert(index, signal);

    internal int RemoveSignal(DbcSignal signal)
    {
        int at = _signals.IndexOf(signal);
        if (at >= 0) _signals.RemoveAt(at);
        return at;
    }

    /// <summary>Whether this message is the same frame as <paramref name="other"/>: same ID, same ID length, same bus type.</summary>
    internal bool SameFrame(DbcMessage other) => other.Id == Id && other.IsExtended == IsExtended && other.IsLin == IsLin;

    /// <summary>Every signal present in this payload, in DBC order. Signals that do not fit are left out.</summary>
    public List<DecodedSignal> Decode(ReadOnlySpan<byte> data)
    {
        var result = new List<DecodedSignal>(_signals.Count);
        foreach (DbcSignal s in _signals)
        {
            if (!s.TryGetRaw(data, out ulong raw) || !s.IsActive(data)) continue;
            result.Add(new DecodedSignal(s, raw, s.ToPhysical(raw)));
        }

        return result;
    }

    /// <summary>
    /// Builds a payload. It starts from <paramref name="start"/> (or the signals' start values), sets
    /// multiplexors first, then every other given value whose signal is present for those multiplexor values.
    /// </summary>
    /// <param name="values">Physical values by signal name; unknown names are ignored.</param>
    public byte[] Encode(IReadOnlyDictionary<string, double>? values = null, ReadOnlySpan<byte> start = default)
    {
        byte[] data = new byte[Math.Max(Size, start.Length)];
        if (start.IsEmpty)
        {
            foreach (DbcSignal s in _signals.Where(s => s.InitialRaw != 0 && !s.IsMultiplexed)) s.TrySetRaw(data, s.InitialRaw);
        }
        else
        {
            start.CopyTo(data);
        }

        if (values is null) return data;

        // Multiplexors before what they select; an extended multiplexor may itself be selected by another.
        foreach (DbcSignal s in _signals.Where(s => s.IsMultiplexor).OrderBy(Depth))
        {
            if (values.TryGetValue(s.Name, out double v) && s.IsActive(data)) s.TrySetRaw(data, s.ToRaw(v));
        }

        foreach (DbcSignal s in _signals.Where(s => !s.IsMultiplexor))
        {
            if (values.TryGetValue(s.Name, out double v) && s.IsActive(data)) s.TrySetRaw(data, s.ToRaw(v));
        }

        return data;
    }

    /// <summary>A frame of this message carrying <paramref name="data"/>: Classic or FD, 11- or 29-bit as the DBC says.</summary>
    public CanFrame ToFrame(ReadOnlyMemory<byte> data)
    {
        if (IsLin) return CanFrame.Lin(Id, data[..Math.Min(data.Length, CanFrame.MaxLinLength)], LinClassicChecksum);
        if (IsFd || data.Length > CanFrame.MaxClassicLength)
        {
            ReadOnlyMemory<byte> payload = Core.Dlc.IsValidFdLength(data.Length) ? data : CanFrame.PadFd(data.Span[..Math.Min(data.Length, CanFrame.MaxFdLength)]);
            return CanFrame.Fd(Id, payload, IsExtended, BitRateSwitch);
        }

        return CanFrame.Classic(Id, data, IsExtended);
    }

    public override string ToString() => Name;

    private static int Depth(DbcSignal s)
    {
        int depth = 0;
        for (DbcSignal? m = s.MultiplexorSignal; m is not null && depth < 16; m = m.MultiplexorSignal) depth++;
        return depth;
    }
}

/// <summary>A whole DBC file.</summary>
public sealed class DbcDatabase : DbcObject
{
    private readonly Dictionary<ulong, DbcMessage> _byId = [];
    private readonly Dictionary<uint, DbcMessage> _byPgn = [];
    private readonly Dictionary<uint, DbcMessage> _byLinId = [];
    private readonly Dictionary<string, DbcMessage> _byName = new(StringComparer.Ordinal);

    internal DbcDatabase(string? fileName) => FileName = fileName;

    public string? FileName { get; }

    /// <summary>The kind of file this was read from. Only DBC files are edited and saved as they are; the others are converted.</summary>
    public DatabaseFormat Format { get; internal set; } = DatabaseFormat.Dbc;

    public string Version { get; internal set; } = string.Empty;

    public IReadOnlyList<DbcNode> Nodes { get; internal set; } = [];

    public IReadOnlyList<DbcMessage> Messages { get; internal set; } = [];

    public IReadOnlyDictionary<string, IReadOnlyDictionary<long, string>> ValueTables { get; internal set; } = new Dictionary<string, IReadOnlyDictionary<long, string>>();

    public IReadOnlyList<DbcAttributeDefinition> AttributeDefinitions { get; internal set; } = [];

    /// <summary>Schedule tables of an LDF file; empty for a DBC.</summary>
    public IReadOnlyList<LinScheduleTable> LinSchedules { get; internal set; } = [];

    /// <summary>An LDF file: its messages are LIN frames.</summary>
    public bool IsLin => string.Equals(TextAttribute("ProtocolType"), "LIN", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lines the parser could not use; the rest of the file was still read.</summary>
    public IReadOnlyList<string> Warnings { get; internal set; } = [];

    /// <summary>The whole file is J1939 (<c>ProtocolType</c> "J1939").</summary>
    public bool IsJ1939 => string.Equals(TextAttribute("ProtocolType"), "J1939", StringComparison.OrdinalIgnoreCase);

    /// <summary>The message for this identifier, or for J1939 messages the one with its PGN.</summary>
    public DbcMessage? Find(uint id, bool extended)
    {
        if (_byId.TryGetValue(Key(id, extended), out DbcMessage? m)) return m;
        return extended && _byPgn.TryGetValue(J1939Id.Pgn(id), out m) ? m : null;
    }

    public DbcMessage? Find(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsLin) return frame.IsError || frame.IsRemote ? null : _byLinId.GetValueOrDefault(frame.Id);
        return frame.IsError || frame.Format == FrameFormat.Xl ? null : Find(frame.Id, frame.IsExtended);
    }

    public DbcMessage? FindByName(string name) => _byName.GetValueOrDefault(name);

    internal void Index()
    {
        foreach (DbcMessage m in Messages)
        {
            if (m.IsLin)
            {
                _byLinId.TryAdd(m.Id, m);
                _byName.TryAdd(m.Name, m);
                continue;
            }

            _byId.TryAdd(Key(m.Id, m.IsExtended), m);
            _byName.TryAdd(m.Name, m);
            if (m.IsJ1939 && m.IsExtended) _byPgn.TryAdd(m.Pgn, m);
        }
    }

    private static ulong Key(uint id, bool extended) => id | (extended ? 1UL << 32 : 0);
}

public enum DbcObjectType
{
    Network,
    Node,
    Message,
    Signal,
    EnvironmentVariable,
}

public enum DbcAttributeType
{
    Integer,
    Hex,
    Float,
    String,
    Enum,
}

/// <summary>A <c>BA_DEF_</c> line with its <c>BA_DEF_DEF_</c> default.</summary>
public sealed class DbcAttributeDefinition
{
    public required string Name { get; init; }

    public DbcObjectType ObjectType { get; init; }

    public DbcAttributeType Type { get; init; }

    public double Minimum { get; init; }

    public double Maximum { get; init; }

    public IReadOnlyList<string> EnumValues { get; init; } = [];

    public object? Default { get; internal set; }
}
