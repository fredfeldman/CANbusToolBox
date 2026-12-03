using System.Globalization;
using System.Text;

namespace CanToolBox.Dbc;

/// <summary>A DBC file that could not be read at all.</summary>
public sealed class DbcParseException(string message) : Exception(message);

/// <summary>
/// Reads Vector DBC files: nodes, messages and signals (Intel and Motorola, signed, float), value
/// tables, comments, attributes, simple and extended multiplexing, CAN FD and J1939 messages.
/// Statements it cannot use become <see cref="DbcDatabase.Warnings"/> and the rest is still read.
/// </summary>
public static class DbcParser
{
    public static DbcDatabase Load(string path) => Parse(ReadText(File.ReadAllBytes(path)), Path.GetFileName(path));

    public static DbcDatabase Parse(string text, string? fileName = null) => new Parser(Tokenizer.Tokenize(text), fileName).Run();

    /// <summary>DBC files are usually Windows-1252; take UTF-8 only when the bytes are valid UTF-8.</summary>
    internal static string ReadText(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private sealed class Parser(List<Token> tokens, string? fileName)
    {
        private readonly List<string> _warnings = [];
        private readonly List<DbcNode> _nodes = [];
        private readonly List<DbcMessage> _messages = [];
        private readonly Dictionary<uint, DbcMessage> _byDbcId = [];
        private readonly Dictionary<string, IReadOnlyDictionary<long, string>> _valueTables = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DbcAttributeDefinition> _attributeDefs = new(StringComparer.Ordinal);
        private readonly List<(DbcObject Target, string Name, Token Value)> _attributeValues = [];
        private readonly List<(DbcMessage Message, DbcSignal Signal, string Switch, List<(long, long)> Ranges)> _extendedMux = [];
        private readonly DbcDatabase _db = new(fileName);
        private int _i;

        private Token Peek => tokens[_i];

        public DbcDatabase Run()
        {
            while (Peek.Kind != TokenKind.End)
            {
                Token start = Next();
                try
                {
                    Statement(start);
                }
                catch (DbcParseException ex)
                {
                    _warnings.Add(ex.Message);
                    SkipToNextStatement(start);
                }
            }

            Finish();
            return _db;
        }

        private void Statement(Token start)
        {
            if (start.Kind != TokenKind.Identifier)
            {
                throw Error(start, $"unexpected '{start.Text}'");
            }

            switch (start.Text)
            {
                case "VERSION":
                    _db.Version = ExpectString();
                    break;
                case "NS_":
                    // The list of optional keywords: every indented line up to the next statement.
                    while (Peek.Kind != TokenKind.End && (Peek.Line == start.Line || Peek.Column > 1)) _i++;
                    break;
                case "BS_":
                    while (Peek.Kind != TokenKind.End && Peek.Line == start.Line) _i++;
                    break;
                case "BU_":
                    Optional(":");
                    while (Peek.Kind == TokenKind.Identifier && Peek.Line == start.Line) _nodes.Add(new DbcNode { Name = Next().Text });
                    break;
                case "VAL_TABLE_":
                {
                    string name = ExpectIdentifier();
                    _valueTables[name] = ValuePairs();
                    break;
                }

                case "BO_":
                    Message(start);
                    break;
                case "BO_TX_BU_":
                {
                    DbcMessage? m = MessageById(ExpectUInt());
                    Optional(":");
                    var senders = new List<string>();
                    while (Peek.Kind == TokenKind.Identifier)
                    {
                        senders.Add(Next().Text);
                        Optional(",");
                    }

                    Expect(";");
                    if (m is not null) m.Senders = senders;
                    break;
                }

                case "CM_":
                    CommentStatement();
                    break;
                case "BA_DEF_":
                    AttributeDefinition();
                    break;
                case "BA_DEF_DEF_":
                {
                    string name = ExpectString();
                    Token value = Next();
                    Optional(";");
                    if (_attributeDefs.TryGetValue(name, out DbcAttributeDefinition? def)) def.Default = Convert(def, value);
                    break;
                }

                case "BA_":
                    AttributeValue();
                    break;
                case "VAL_":
                    ValueDescriptions();
                    break;
                case "SIG_VALTYPE_":
                {
                    DbcMessage? m = MessageById(ExpectUInt());
                    string signal = ExpectIdentifier();
                    Optional(":");
                    long type = ExpectLong();
                    Optional(";");
                    if (m?.FindSignal(signal) is { } s)
                    {
                        s.ValueType = type switch { 1 => SignalValueType.Float32, 2 => SignalValueType.Float64, _ => SignalValueType.Integer };
                    }

                    break;
                }

                case "SG_MUL_VAL_":
                    ExtendedMultiplexing();
                    break;
                default:
                    SkipToNextStatement(start);
                    break;
            }
        }

        private void Message(Token start)
        {
            uint dbcId = ExpectUInt();
            string name = ExpectIdentifier();
            Expect(":");
            int size = (int)ExpectLong();
            string transmitter = Peek.Kind == TokenKind.Identifier && Peek.Line == start.Line && Peek.Text != "SG_" ? Next().Text : string.Empty;

            bool extended = (dbcId & 0x8000_0000u) != 0;
            uint id = dbcId & 0x7FFF_FFFFu;

            // VECTOR__INDEPENDENT_SIG_MSG and similar hold signals that belong to no frame.
            bool real = extended ? id <= 0x1FFF_FFFF : id <= 0x7FF;
            var message = new DbcMessage { Id = id, IsExtended = extended, Name = name, Size = size, Transmitter = transmitter };

            while (Peek.Kind == TokenKind.Identifier && Peek.Text == "SG_")
            {
                Token sg = Next();
                try
                {
                    message.AddSignal(Signal(sg));
                }
                catch (DbcParseException ex)
                {
                    _warnings.Add(ex.Message);
                    while (Peek.Kind != TokenKind.End && Peek.Line == sg.Line) _i++;
                }
            }

            if (!real) return;
            if (!_byDbcId.TryAdd(dbcId, message))
            {
                _warnings.Add($"Line {start.Line}: message {name} repeats ID 0x{id:X}; the first one is kept.");
                return;
            }

            _messages.Add(message);
        }

        private DbcSignal Signal(Token sg)
        {
            string name = ExpectIdentifier();
            bool isMux = false;
            long? muxValue = null;
            if (Peek.Kind == TokenKind.Identifier)
            {
                string m = Next().Text;
                if (m == "M")
                {
                    isMux = true;
                }
                else if (m.Length > 1 && m[0] == 'm')
                {
                    string digits = m.EndsWith('M') ? m[1..^1] : m[1..];
                    isMux = m.EndsWith('M');
                    if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long v)) throw Error(sg, $"signal {name}: bad multiplexer '{m}'");
                    muxValue = v;
                }
                else
                {
                    throw Error(sg, $"signal {name}: bad multiplexer '{m}'");
                }
            }

            Expect(":");
            int startBit = (int)ExpectLong();
            Expect("|");
            int length = (int)ExpectLong();
            Expect("@");
            long order = ExpectLong();
            Token sign = Next();
            if (sign.Text is not ("+" or "-")) throw Error(sign, $"signal {name}: expected + or - after the byte order");
            Expect("(");
            double factor = ExpectDouble();
            Expect(",");
            double offset = ExpectDouble();
            Expect(")");
            Expect("[");
            double min = ExpectDouble();
            Expect("|");
            double max = ExpectDouble();
            Expect("]");
            string unit = Peek.Kind == TokenKind.String ? Next().Text : string.Empty;
            var receivers = new List<string>();
            while (Peek.Line == sg.Line && (Peek.Kind == TokenKind.Identifier || Peek.Text == ","))
            {
                Token t = Next();
                if (t.Kind == TokenKind.Identifier) receivers.Add(t.Text);
            }

            if (length is < 1 or > 64) throw Error(sg, $"signal {name}: length {length} is not 1–64");
            return new DbcSignal
            {
                Name = name,
                StartBit = startBit,
                Length = length,
                ByteOrder = order == 0 ? SignalByteOrder.BigEndian : SignalByteOrder.LittleEndian,
                IsSigned = sign.Text == "-",
                Factor = factor,
                Offset = offset,
                Minimum = min,
                Maximum = max,
                Unit = unit,
                Receivers = receivers,
                IsMultiplexor = isMux,
                MultiplexValue = muxValue,
            };
        }

        private void CommentStatement()
        {
            if (Peek.Kind == TokenKind.String)
            {
                _db.Comment = Next().Text;
                Optional(";");
                return;
            }

            string kind = ExpectIdentifier();
            switch (kind)
            {
                case "BU_":
                {
                    string node = ExpectIdentifier();
                    string text = ExpectString();
                    if (_nodes.Find(n => n.Name == node) is { } n) n.Comment = text;
                    break;
                }

                case "BO_":
                {
                    DbcMessage? m = MessageById(ExpectUInt());
                    string text = ExpectString();
                    if (m is not null) m.Comment = text;
                    break;
                }

                case "SG_":
                {
                    DbcMessage? m = MessageById(ExpectUInt());
                    string signal = ExpectIdentifier();
                    string text = ExpectString();
                    if (m?.FindSignal(signal) is { } s) s.Comment = text;
                    break;
                }

                default:
                    // EV_ and anything newer: name, text.
                    while (Peek.Kind is not (TokenKind.String or TokenKind.End) && Peek.Text != ";") _i++;
                    if (Peek.Kind == TokenKind.String) _i++;
                    break;
            }

            Optional(";");
        }

        private void AttributeDefinition()
        {
            DbcObjectType objectType = DbcObjectType.Network;
            if (Peek.Kind == TokenKind.Identifier && ObjectType(Peek.Text) is { } t)
            {
                objectType = t;
                _i++;
            }

            string name = ExpectString();
            Token typeToken = Next();
            DbcAttributeDefinition def;
            switch (typeToken.Text)
            {
                case "INT":
                case "HEX":
                case "FLOAT":
                {
                    double min = Peek.Kind == TokenKind.Number ? ExpectDouble() : 0;
                    double max = Peek.Kind == TokenKind.Number ? ExpectDouble() : 0;
                    DbcAttributeType type = typeToken.Text switch { "INT" => DbcAttributeType.Integer, "HEX" => DbcAttributeType.Hex, _ => DbcAttributeType.Float };
                    def = new DbcAttributeDefinition { Name = name, ObjectType = objectType, Type = type, Minimum = min, Maximum = max };
                    break;
                }

                case "STRING":
                    def = new DbcAttributeDefinition { Name = name, ObjectType = objectType, Type = DbcAttributeType.String };
                    break;
                case "ENUM":
                {
                    var values = new List<string>();
                    while (Peek.Kind == TokenKind.String)
                    {
                        values.Add(Next().Text);
                        Optional(",");
                    }

                    def = new DbcAttributeDefinition { Name = name, ObjectType = objectType, Type = DbcAttributeType.Enum, EnumValues = values };
                    break;
                }

                default:
                    throw Error(typeToken, $"attribute {name}: unknown type '{typeToken.Text}'");
            }

            Optional(";");
            _attributeDefs[name] = def;
        }

        private void AttributeValue()
        {
            string name = ExpectString();
            DbcObject? target = _db;
            if (Peek.Kind == TokenKind.Identifier)
            {
                switch (Next().Text)
                {
                    case "BU_":
                    {
                        string node = ExpectIdentifier();
                        target = _nodes.Find(n => n.Name == node);
                        break;
                    }

                    case "BO_":
                        target = MessageById(ExpectUInt());
                        break;
                    case "SG_":
                    {
                        DbcMessage? m = MessageById(ExpectUInt());
                        string signal = ExpectIdentifier();
                        target = m?.FindSignal(signal);
                        break;
                    }

                    default:
                        _i++; // EV_ name
                        target = null;
                        break;
                }
            }

            Token value = Next();
            Optional(";");
            if (target is not null) _attributeValues.Add((target, name, value));
        }

        private void ValueDescriptions()
        {
            if (Peek.Kind != TokenKind.Number)
            {
                _i++; // environment variable
                ValuePairs();
                return;
            }

            DbcMessage? m = MessageById(ExpectUInt());
            string signal = ExpectIdentifier();
            Dictionary<long, string> pairs = ValuePairs();
            if (m?.FindSignal(signal) is { } s) s.ValueDescriptions = pairs;
        }

        private Dictionary<long, string> ValuePairs()
        {
            var pairs = new Dictionary<long, string>();
            while (Peek.Kind == TokenKind.Number)
            {
                long v = ExpectLong();
                pairs[v] = ExpectString();
            }

            Optional(";");
            return pairs;
        }

        private void ExtendedMultiplexing()
        {
            DbcMessage? m = MessageById(ExpectUInt());
            string signal = ExpectIdentifier();
            string muxSwitch = ExpectIdentifier();
            var ranges = new List<(long, long)>();
            while (Peek.Kind == TokenKind.Number)
            {
                long low = ExpectLong();
                long high;
                if (Peek.Text == "-")
                {
                    _i++;
                    high = ExpectLong();
                }
                else if (Peek.Kind == TokenKind.Number && Peek.Text.StartsWith('-'))
                {
                    // "3-5" reads as 3 and -5.
                    high = -ExpectLong();
                }
                else
                {
                    high = low;
                }

                ranges.Add((low, high));
                Optional(",");
            }

            Optional(";");
            if (m?.FindSignal(signal) is { } s) _extendedMux.Add((m, s, muxSwitch, ranges));
        }

        private void Finish()
        {
            foreach (DbcMessage m in _messages)
            {
                DbcSignal? mainMux = m.Signals.FirstOrDefault(s => s.IsMultiplexor && s.MultiplexValue is null);
                foreach (DbcSignal s in m.Signals.Where(s => s.MultiplexValue is not null))
                {
                    s.MultiplexorSignal = mainMux;
                }
            }

            foreach ((DbcMessage m, DbcSignal s, string muxSwitch, List<(long, long)> ranges) in _extendedMux)
            {
                if (m.FindSignal(muxSwitch) is not { } mux)
                {
                    _warnings.Add($"SG_MUL_VAL_ for {m.Name}.{s.Name} names an unknown multiplexor {muxSwitch}.");
                    continue;
                }

                s.MultiplexorSignal = mux;
                s.MultiplexRanges = ranges;
            }

            foreach (DbcMessage m in _messages)
            {
                foreach (DbcSignal s in m.Signals.Where(s => s.MultiplexValue is not null && s.MultiplexorSignal is null))
                {
                    _warnings.Add($"{m.Name}.{s.Name} is multiplexed but the message has no multiplexor signal.");
                }
            }

            // Defaults first, then the values the file sets.
            foreach (DbcAttributeDefinition def in _attributeDefs.Values.Where(d => d.Default is not null))
            {
                IEnumerable<DbcObject> targets = def.ObjectType switch
                {
                    DbcObjectType.Network => [_db],
                    DbcObjectType.Node => _nodes,
                    DbcObjectType.Message => _messages,
                    DbcObjectType.Signal => _messages.SelectMany(m => m.Signals),
                    _ => [],
                };
                foreach (DbcObject o in targets) o.MutableAttributes[def.Name] = def.Default!;
            }

            foreach ((DbcObject target, string name, Token value) in _attributeValues)
            {
                target.MutableAttributes[name] = _attributeDefs.TryGetValue(name, out DbcAttributeDefinition? def)
                    ? Convert(def, value)
                    : value.Kind == TokenKind.Number ? Number(value) : value.Text;
            }

            bool j1939 = string.Equals(_db.TextAttribute("ProtocolType"), "J1939", StringComparison.OrdinalIgnoreCase);
            foreach (DbcMessage m in _messages)
            {
                string? format = m.TextAttribute("VFrameFormat");
                m.IsFd = format is "StandardCAN_FD" or "ExtendedCAN_FD" || m.Size > 8;
                m.IsJ1939 = m.IsExtended && (format == "J1939PG" || (j1939 && format is null or "ExtendedCAN"));
                if (m.NumberAttribute("CANFD_BRS") is double brs) m.BitRateSwitch = brs != 0;
                else if (m.TextAttribute("CANFD_BRS") is { } brsText) m.BitRateSwitch = brsText != "0";
                if (m.NumberAttribute("GenMsgCycleTime") is double cycle && cycle > 0) m.CycleTimeMs = cycle;
                foreach (DbcSignal s in m.Signals)
                {
                    if (s.NumberAttribute("GenSigStartValue") is double startValue && startValue != 0)
                    {
                        s.InitialRaw = startValue < 0 ? (ulong)(long)startValue & Mask(s.Length) : (ulong)startValue & Mask(s.Length);
                    }
                }
            }

            _db.Nodes = _nodes;
            _db.Messages = _messages;
            _db.ValueTables = _valueTables;
            _db.AttributeDefinitions = _attributeDefs.Values.ToList();
            _db.Warnings = _warnings;
            _db.Index();
        }

        private static ulong Mask(int length) => length >= 64 ? ulong.MaxValue : (1UL << length) - 1;

        private static object Convert(DbcAttributeDefinition def, Token value)
        {
            if (def.Type == DbcAttributeType.Enum)
            {
                if (value.Kind == TokenKind.Number)
                {
                    int index = (int)Number(value);
                    return index >= 0 && index < def.EnumValues.Count ? def.EnumValues[index] : value.Text;
                }

                return value.Text;
            }

            if (def.Type == DbcAttributeType.String) return value.Text;
            if (value.Kind == TokenKind.Number) return Number(value);
            return double.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : value.Text;
        }

        private static DbcObjectType? ObjectType(string keyword) => keyword switch
        {
            "BU_" => DbcObjectType.Node,
            "BO_" => DbcObjectType.Message,
            "SG_" => DbcObjectType.Signal,
            "EV_" => DbcObjectType.EnvironmentVariable,
            _ => null,
        };

        private DbcMessage? MessageById(uint dbcId) => _byDbcId.GetValueOrDefault(dbcId);

        private Token Next()
        {
            Token t = tokens[_i];
            if (t.Kind != TokenKind.End) _i++;
            return t;
        }

        private void Expect(string punctuation)
        {
            Token t = Next();
            if (t.Kind != TokenKind.Punctuation || t.Text != punctuation) throw Error(t, $"expected '{punctuation}', found '{t.Text}'");
        }

        private void Optional(string punctuation)
        {
            if (Peek.Kind == TokenKind.Punctuation && Peek.Text == punctuation) _i++;
        }

        private string ExpectIdentifier()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Identifier) throw Error(t, $"expected a name, found '{t.Text}'");
            return t.Text;
        }

        private string ExpectString()
        {
            Token t = Next();
            if (t.Kind != TokenKind.String) throw Error(t, $"expected a quoted text, found '{t.Text}'");
            return t.Text;
        }

        private double ExpectDouble()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Number) throw Error(t, $"expected a number, found '{t.Text}'");
            return Number(t);
        }

        private long ExpectLong()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Number) throw Error(t, $"expected a number, found '{t.Text}'");
            if (long.TryParse(t.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) return v;
            double d = Number(t);
            if (d != Math.Floor(d) || Math.Abs(d) > 9.2e18) throw Error(t, $"expected a whole number, found '{t.Text}'");
            return (long)d;
        }

        private uint ExpectUInt()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Number || !uint.TryParse(t.Text, NumberStyles.None, CultureInfo.InvariantCulture, out uint v))
            {
                throw Error(t, $"expected a message ID, found '{t.Text}'");
            }

            return v;
        }

        private static double Number(Token t) =>
            double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : throw Error(t, $"bad number '{t.Text}'");

        /// <summary>Moves past a statement this parser does not read: to its ';', or to the next line that starts a statement.</summary>
        private void SkipToNextStatement(Token start)
        {
            while (Peek.Kind != TokenKind.End)
            {
                if (Peek.Kind == TokenKind.Punctuation && Peek.Text == ";")
                {
                    _i++;
                    return;
                }

                if (Peek.Line > start.Line && Peek.Column == 1 && Peek.Kind == TokenKind.Identifier) return;
                _i++;
            }
        }

        private static DbcParseException Error(Token at, string message) =>
            new(at.Kind == TokenKind.End ? $"End of file: {message}" : $"Line {at.Line}: {message}");
    }
}
