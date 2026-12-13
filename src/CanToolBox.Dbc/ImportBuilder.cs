using System.Globalization;

namespace CanToolBox.Dbc;

/// <summary>
/// Puts what a KCD, SYM or ARXML reader found into a <see cref="DbcDatabase"/>, setting the same DBC attributes
/// (<c>VFrameFormat</c>, <c>CANFD_BRS</c>, <c>GenMsgCycleTime</c>, <c>GenSigStartValue</c>) a DBC file would carry,
/// so the database decodes the same and converts to a DBC file without losing them.
/// </summary>
internal sealed class ImportBuilder(DatabaseFormat format, string? fileName)
{
    private static readonly string[] FrameFormats =
    [
        "StandardCAN", "ExtendedCAN", "reserved", "J1939PG", "reserved", "reserved", "reserved", "reserved",
        "reserved", "reserved", "reserved", "reserved", "reserved", "reserved", "StandardCAN_FD", "ExtendedCAN_FD",
    ];

    private readonly List<DbcMessage> _messages = [];
    private readonly Dictionary<ulong, DbcMessage> _byId = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly List<DbcNode> _nodes = [];
    private readonly Dictionary<string, DbcAttributeDefinition> _definitions = new(StringComparer.Ordinal);

    public DbcDatabase Database { get; } = new(fileName) { Format = format };

    public List<string> Warnings { get; } = [];

    public IReadOnlyList<DbcMessage> Messages => _messages;

    public void AddNode(string name, string comment = "")
    {
        if (name.Length == 0 || _nodes.Any(n => n.Name == name)) return;
        var node = new DbcNode { Name = name };
        node.Comment = comment;
        _nodes.Add(node);
    }

    /// <summary>
    /// Adds a message unless one with the same ID is there already (then warns and returns false). A name used
    /// before gets the ID appended, so each name stays unique as DBC files need.
    /// </summary>
    public bool TryAdd(DbcMessage message)
    {
        ulong key = message.Id | (message.IsExtended ? 1UL << 32 : 0);
        if (_byId.TryGetValue(key, out DbcMessage? first))
        {
            Warnings.Add($"{message.Name}: ID {message.IdText} is already used by {first.Name}; left out.");
            return false;
        }

        _byId[key] = message;
        _names.Add(message.Name);
        _messages.Add(message);
        return true;
    }

    /// <summary>A message name not used yet: <paramref name="name"/>, or it with the ID appended.</summary>
    public string UniqueName(string name, uint id)
    {
        if (!_names.Contains(name)) return name;
        string withId = string.Create(CultureInfo.InvariantCulture, $"{name}_{id:X}");
        for (int i = 2; _names.Contains(withId); i++) withId = string.Create(CultureInfo.InvariantCulture, $"{name}_{id:X}_{i}");
        return withId;
    }

    /// <summary>Marks the frame format: Classic or FD, 11- or 29-bit, and FD's bit-rate switch.</summary>
    public void SetFrameFormat(DbcMessage message, bool fd, bool bitRateSwitch = true)
    {
        message.IsFd = fd || message.Size > 8;
        string name = (message.IsExtended ? "ExtendedCAN" : "StandardCAN") + (message.IsFd ? "_FD" : string.Empty);
        Set(message, "VFrameFormat", DbcObjectType.Message, DbcAttributeType.Enum, name, "StandardCAN", FrameFormats);
        if (message.IsFd)
        {
            message.BitRateSwitch = bitRateSwitch;
            Set(message, "CANFD_BRS", DbcObjectType.Message, DbcAttributeType.Enum, bitRateSwitch ? "1" : "0", "1", ["0", "1"]);
        }
    }

    public void SetCycleTime(DbcMessage message, double milliseconds)
    {
        if (milliseconds <= 0 || double.IsNaN(milliseconds)) return;
        message.CycleTimeMs = milliseconds;
        Set(message, "GenMsgCycleTime", DbcObjectType.Message, DbcAttributeType.Integer, Math.Round(milliseconds), 0.0, max: 65535);
    }

    /// <summary>The raw value a signal starts from when a frame is built.</summary>
    public void SetInitialRaw(DbcSignal signal, ulong raw)
    {
        ulong mask = signal.Length >= 64 ? ulong.MaxValue : (1UL << signal.Length) - 1;
        raw &= mask;
        if (raw == 0) return;
        signal.InitialRaw = raw;
        Set(signal, "GenSigStartValue", DbcObjectType.Signal, DbcAttributeType.Float, (double)signal.RawAsInteger(raw), 0.0);
    }

    public void SetText(DbcObject target, string name, DbcObjectType type, string value)
    {
        if (value.Length > 0) Set(target, name, type, DbcAttributeType.String, value, string.Empty);
    }

    /// <summary>The finished database: defaults filled in, as <see cref="DbcParser"/> does.</summary>
    public DbcDatabase Build()
    {
        DbcDatabase db = Database;
        foreach (DbcAttributeDefinition def in _definitions.Values)
        {
            IEnumerable<DbcObject> targets = def.ObjectType switch
            {
                DbcObjectType.Network => [db],
                DbcObjectType.Node => _nodes,
                DbcObjectType.Message => _messages,
                DbcObjectType.Signal => _messages.SelectMany(m => m.Signals),
                _ => [],
            };
            foreach (DbcObject o in targets) o.MutableAttributes.TryAdd(def.Name, def.Default!);
        }

        db.Nodes = _nodes;
        db.Messages = _messages;
        db.AttributeDefinitions = [.. _definitions.Values];
        db.Warnings = Warnings;
        db.Index();
        return db;
    }

    /// <summary>
    /// The DBC start bit (the most significant bit, sawtooth numbering) of a big-endian signal whose most
    /// significant bit KCD and SYM files give counting from bit 7 of byte 0 upwards (as cantools reads them).
    /// </summary>
    public static int MotorolaStartFromMsb0(int position) => (8 * (position / 8)) + (7 - (position % 8));

    /// <summary>
    /// The DBC start bit of a big-endian signal from the position of its least significant bit (as AUTOSAR gives
    /// it): walks to the more significant bits, byte by byte towards the start of the payload. Null when it runs off.
    /// </summary>
    public static int? MotorolaStartFromLsb(int lsb, int length)
    {
        int bit = lsb;
        for (int i = 1; i < length; i++)
        {
            bit = (bit & 7) == 7 ? bit - 15 : bit + 1;
            if (bit < 0) return null;
        }

        return bit;
    }

    /// <summary>
    /// Makes multiplexed signals that appear once per multiplexor value (SYM sections, KCD mux groups) into one signal
    /// each, present for all of those values. Signals at a different place keep their own entry.
    /// </summary>
    public static void MergeRepeatedMuxSignals(DbcMessage message)
    {
        var groups = message.Signals
            .Where(s => s.MultiplexValue is not null && s.MultiplexorSignal is not null)
            .GroupBy(s => (s.Name, s.StartBit, s.Length, s.ByteOrder))
            .Where(g => g.Count() > 1)
            .ToList();
        foreach (IGrouping<(string, int, int, SignalByteOrder), DbcSignal> g in groups)
        {
            DbcSignal keep = g.First();
            keep.MultiplexRanges = [.. g.Select(s => s.MultiplexValue!.Value).Distinct().Order().Select(v => (v, v))];
            foreach (DbcSignal s in g.Skip(1)) message.RemoveSignal(s);
        }

        // Signals of one name at different places: DBC needs unique names, so the later ones get the value appended.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (DbcSignal s in message.Signals.ToList())
        {
            if (names.Add(s.Name)) continue;
            int at = message.RemoveSignal(s);
            string name = string.Create(CultureInfo.InvariantCulture, $"{s.Name}_m{s.MultiplexValue}");
            for (int i = 2; !names.Add(name); i++) name = string.Create(CultureInfo.InvariantCulture, $"{s.Name}_m{s.MultiplexValue}_{i}");
            message.InsertSignal(at, Renamed(s, name));
        }
    }

    /// <summary>A copy of <paramref name="s"/> under another name.</summary>
    public static DbcSignal Renamed(DbcSignal s, string name)
    {
        var copy = new DbcSignal
        {
            Name = name,
            StartBit = s.StartBit,
            Length = s.Length,
            ByteOrder = s.ByteOrder,
            IsSigned = s.IsSigned,
            Factor = s.Factor,
            Offset = s.Offset,
            Minimum = s.Minimum,
            Maximum = s.Maximum,
            Unit = s.Unit,
            Receivers = s.Receivers,
            IsMultiplexor = s.IsMultiplexor,
            MultiplexValue = s.MultiplexValue,
        };
        copy.ValueType = s.ValueType;
        copy.MultiplexorSignal = s.MultiplexorSignal;
        copy.MultiplexRanges = s.MultiplexRanges;
        copy.ValueDescriptions = s.ValueDescriptions;
        copy.InitialRaw = s.InitialRaw;
        copy.Comment = s.Comment;
        foreach ((string k, object v) in s.Attributes) copy.MutableAttributes[k] = v;
        return copy;
    }

    /// <summary>The physical range the raw bits can hold, for signals whose file gives none.</summary>
    public static (double Min, double Max) RawRange(int length, bool signed, double factor, double offset, SignalValueType type)
    {
        if (type != SignalValueType.Integer) return (0, 0);
        double lo = signed ? -Math.Pow(2, length - 1) : 0;
        double hi = signed ? Math.Pow(2, length - 1) - 1 : Math.Pow(2, length) - 1;
        double a = (lo * factor) + offset;
        double b = (hi * factor) + offset;
        return (Math.Min(a, b), Math.Max(a, b));
    }

    private void Set(DbcObject target, string name, DbcObjectType type, DbcAttributeType kind, object value, object @default, IReadOnlyList<string>? values = null, double max = 0)
    {
        if (!_definitions.ContainsKey(name))
        {
            _definitions[name] = new DbcAttributeDefinition
            {
                Name = name,
                ObjectType = type,
                Type = kind,
                Maximum = max,
                EnumValues = values ?? [],
                Default = @default,
            };
        }

        target.MutableAttributes[name] = value;
    }
}
