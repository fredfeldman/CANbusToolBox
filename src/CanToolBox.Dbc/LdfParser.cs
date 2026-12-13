using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>One slot of an LDF schedule table.</summary>
/// <param name="Command">The frame or command name as the LDF writes it, such as <c>Sensor</c> or <c>AssignNAD</c>.</param>
/// <param name="DelayMs">The slot's length: time until the next slot starts.</param>
public sealed record LinScheduleEntry(string Command, double DelayMs)
{
    /// <summary>
    /// What a master puts on the bus in this slot: the whole frame when the master publishes it, a header
    /// when a slave answers. Null for commands that could not be built (named in the file's warnings).
    /// </summary>
    public CanFrame? Frame { get; init; }

    /// <summary>The frame's message, for unconditional, event-triggered and diagnostic frames.</summary>
    public DbcMessage? Message { get; init; }

    public override string ToString() => $"{Command} delay {DelayMs:0.###} ms";
}

/// <summary>A schedule table of an LDF file.</summary>
public sealed record LinScheduleTable(string Name, IReadOnlyList<LinScheduleEntry> Entries)
{
    /// <summary>One pass through the table, in milliseconds.</summary>
    public double CycleMs => Entries.Sum(e => e.DelayMs);

    public override string ToString() => Name;
}

/// <summary>
/// Reads LIN description files (LDF, LIN 1.3 to 2.2A) into the same model as DBC files: each frame becomes a
/// <see cref="DbcMessage"/> marked <see cref="DbcMessage.IsLin"/>, its signals little-endian with the scale,
/// offset, unit and value names of their encoding types. Schedule tables go to <see cref="DbcDatabase.LinSchedules"/>.
/// </summary>
public static class LdfParser
{
    public static DbcDatabase Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Parse(DbcParser.ReadText(File.ReadAllBytes(path)), path); // UTF-8, else Windows-1252/Latin-1 as DBC
    }

    public static DbcDatabase Parse(string text, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var file = new LdfFile();
        var reader = new Reader(Tokenizer.Tokenize(text), file.Warnings);
        if (!reader.Accept("LIN_description_file")) throw new FormatException("This is not an LDF file: it does not start with LIN_description_file.");
        reader.Accept(";");
        while (!reader.AtEnd)
        {
            int line = reader.Peek.Line;
            try
            {
                ReadTopLevel(reader, file);
            }
            catch (FormatException ex)
            {
                file.Warnings.Add($"Line {line}: {ex.Message}");
                reader.SkipStatement();
            }
        }

        return file.Build(fileName);
    }

    private static void ReadTopLevel(Reader r, LdfFile file)
    {
        string name = r.Name();
        if (r.Accept("="))
        {
            switch (name)
            {
                case "LIN_protocol_version":
                    file.ProtocolVersion = r.Text();
                    break;
                case "LIN_language_version":
                    file.LanguageVersion = r.Text();
                    break;
                case "LIN_speed":
                    file.SpeedBps = r.Number() * 1000; // always given in kbps
                    r.Accept("kbps");
                    break;
                case "Channel_name":
                    file.ChannelName = r.Text();
                    break;
                default:
                    r.SkipStatement();
                    return;
            }

            r.Expect(";");
            return;
        }

        r.Expect("{");
        switch (name)
        {
            case "Nodes":
                Block(r, () => ReadNodes(r, file));
                break;
            case "Signals":
                Block(r, () => file.Signals.Add(ReadSignal(r, file.Warnings, diagnostic: false)));
                break;
            case "Diagnostic_signals":
                Block(r, () => file.Signals.Add(ReadSignal(r, file.Warnings, diagnostic: true)));
                break;
            case "Frames":
                Block(r, () => file.Frames.Add(ReadFrame(r, diagnostic: false)));
                break;
            case "Diagnostic_frames":
                Block(r, () => file.Frames.Add(ReadFrame(r, diagnostic: true)));
                break;
            case "Sporadic_frames":
                Block(r, () =>
                {
                    string sporadic = r.Name();
                    r.Expect(":");
                    file.Sporadic[sporadic] = r.NameList();
                });
                break;
            case "Event_triggered_frames":
                Block(r, () => file.EventTriggered.Add(ReadEventTriggered(r)));
                break;
            case "Node_attributes":
                Block(r, () => file.NodeAttributes.Add(ReadNodeAttributes(r)));
                break;
            case "Schedule_tables":
                Block(r, () => file.Schedules.Add(ReadSchedule(r)));
                break;
            case "Signal_encoding_types":
                Block(r, () => file.Encodings.Add(ReadEncoding(r)));
                break;
            case "Signal_representation":
                Block(r, () =>
                {
                    string encoding = r.Name();
                    r.Expect(":");
                    foreach (string signal in r.NameList()) file.Representation[signal] = encoding;
                });
                break;
            default:
                // Node_composition, Signal_groups, Dynamic_frames … : not needed to decode frames.
                r.SkipToClose();
                break;
        }
    }

    /// <summary>Reads items until the closing brace; an item that does not parse is reported and skipped.</summary>
    private static void Block(Reader r, Action item)
    {
        while (!r.Accept("}"))
        {
            if (r.AtEnd) throw new FormatException("The file ends inside a block; a '}' is missing.");
            int line = r.Peek.Line;
            int before = r.Position;
            try
            {
                item();
            }
            catch (FormatException ex)
            {
                r.Warnings.Add($"Line {line}: {ex.Message}");
                if (r.Position == before) r.Next();
                r.SkipStatement();
            }
        }
    }

    private static void ReadNodes(Reader r, LdfFile file)
    {
        string kind = r.Name();
        r.Expect(":");
        if (kind == "Master")
        {
            file.Master = r.Name();
            r.SkipStatement(); // time base and jitter
        }
        else if (kind == "Slaves")
        {
            file.Slaves.AddRange(r.NameList());
        }
        else
        {
            r.SkipStatement();
        }
    }

    private static LdfSignal ReadSignal(Reader r, List<string> warnings, bool diagnostic)
    {
        string name = r.Name();
        r.Expect(":");
        int size = (int)r.Integer();
        r.Expect(",");
        ulong init = 0;
        if (r.Accept("{"))
        {
            // A byte array: the first byte is the lowest.
            int shift = 0;
            do
            {
                ulong b = (ulong)r.Integer();
                if (shift < 64) init |= (b & 0xFF) << shift;
                shift += 8;
            }
            while (r.Accept(","));
            r.Expect("}");
        }
        else
        {
            init = (ulong)r.Integer();
        }

        string publisher = string.Empty;
        var subscribers = new List<string>();
        if (r.Accept(","))
        {
            publisher = r.Name();
            if (r.Accept(",")) subscribers = r.NameList(expectSemicolon: false);
        }

        r.Expect(";");
        if (size is < 1 or > 64)
        {
            warnings.Add($"Signal {name}: {size} bits is more than this tool decodes; it is cut to 64.");
            size = Math.Clamp(size, 1, 64);
        }

        return new LdfSignal(name, size, init, publisher, subscribers, diagnostic);
    }

    private static LdfFrame ReadFrame(Reader r, bool diagnostic)
    {
        string name = r.Name();
        r.Expect(":");
        uint id = (uint)r.Integer();
        string publisher = string.Empty;
        int? length = null;
        if (r.Accept(","))
        {
            publisher = r.Name();
            if (r.Accept(",")) length = (int)r.Integer();
        }

        if (diagnostic)
        {
            length = 8;
            publisher = name.StartsWith("Master", StringComparison.OrdinalIgnoreCase) ? "*master*" : "*slave*";
        }

        var signals = new List<(string Signal, int Offset)>();
        r.Expect("{");
        while (!r.Accept("}"))
        {
            string signal = r.Name();
            r.Expect(",");
            int offset = (int)r.Integer();
            r.Expect(";");
            signals.Add((signal, offset));
        }

        return new LdfFrame(name, id, publisher, length, signals);
    }

    private static (string Name, uint Id, List<string> Frames) ReadEventTriggered(Reader r)
    {
        string name = r.Name();
        r.Expect(":");
        if (r.Peek.Kind != TokenKind.Number)
        {
            r.Name(); // the collision-resolving schedule table (LIN 2.1 and later)
            r.Expect(",");
        }

        uint id = (uint)r.Integer();
        var frames = new List<string>();
        if (r.Accept(",")) frames = r.NameList(expectSemicolon: false);
        r.Expect(";");
        return (name, id, frames);
    }

    private static LdfNode ReadNodeAttributes(Reader r)
    {
        var node = new LdfNode(r.Name());
        r.Expect("{");
        while (!r.Accept("}"))
        {
            string key = r.Name();
            if (key == "configurable_frames")
            {
                r.Expect("{");
                while (!r.Accept("}"))
                {
                    node.ConfigurableFrames.Add(r.Name());
                    if (r.Accept("=")) r.Integer(); // the LIN 2.0 message ID
                    r.Expect(";");
                }

                continue;
            }

            r.Expect("=");
            var values = new List<Token>();
            while (!r.Accept(";"))
            {
                if (r.AtEnd || r.Peek.Text == "}") throw new FormatException($"'{key}' has no ';' at its end.");
                Token t = r.Next();
                if (t.Text != ",") values.Add(t);
            }

            switch (key)
            {
                case "LIN_protocol" when values.Count > 0:
                    node.Protocol = values[0].Text;
                    break;
                case "configured_NAD" when values.Count > 0:
                    node.ConfiguredNad = (byte)Reader.ParseInteger(values[0]);
                    break;
                case "initial_NAD" when values.Count > 0:
                    node.InitialNad = (byte)Reader.ParseInteger(values[0]);
                    break;
                case "product_id" when values.Count >= 2:
                    node.Supplier = (ushort)Reader.ParseInteger(values[0]);
                    node.Function = (ushort)Reader.ParseInteger(values[1]);
                    break;
            }
        }

        return node;
    }

    private static LdfSchedule ReadSchedule(Reader r)
    {
        var schedule = new LdfSchedule(r.Name());
        r.Expect("{");
        while (!r.Accept("}"))
        {
            int line = r.Peek.Line;
            string command = r.Name();
            var args = new List<Token>();
            if (r.Accept("{"))
            {
                while (!r.Accept("}"))
                {
                    if (r.AtEnd) throw new FormatException($"The arguments of {command} have no '}}'.");
                    Token t = r.Next();
                    if (t.Text != ",") args.Add(t);
                }
            }

            r.Expect("delay");
            double delay = r.Number();
            r.Accept("ms");
            r.Expect(";");
            schedule.Entries.Add(new LdfScheduleEntry(command, args, delay, line));
        }

        return schedule;
    }

    private static LdfEncoding ReadEncoding(Reader r)
    {
        var encoding = new LdfEncoding(r.Name());
        r.Expect("{");
        while (!r.Accept("}"))
        {
            string kind = r.Name();
            switch (kind)
            {
                case "logical_value":
                    r.Expect(",");
                    long raw = r.Integer();
                    string text = r.Accept(",") ? r.Text() : raw.ToString(CultureInfo.InvariantCulture);
                    encoding.Logical[raw] = text;
                    break;
                case "physical_value":
                    r.Expect(",");
                    long min = r.Integer();
                    r.Expect(",");
                    long max = r.Integer();
                    r.Expect(",");
                    double scale = r.Number();
                    r.Expect(",");
                    double offset = r.Number();
                    string unit = r.Accept(",") ? r.Text() : string.Empty;
                    encoding.Physical.Add((min, max, scale, offset, unit));
                    break;
                case "bcd_value" or "ascii_value":
                    break;
                default:
                    throw new FormatException($"Unknown encoding '{kind}' in {encoding.Name}.");
            }

            r.Expect(";");
        }

        return encoding;
    }

    private sealed record LdfSignal(string Name, int Size, ulong Init, string Publisher, List<string> Subscribers, bool Diagnostic);

    private sealed record LdfFrame(string Name, uint Id, string Publisher, int? Length, List<(string Signal, int Offset)> Signals);

    private sealed record LdfScheduleEntry(string Command, List<Token> Args, double DelayMs, int Line);

    private sealed class LdfSchedule(string name)
    {
        public string Name { get; } = name;

        public List<LdfScheduleEntry> Entries { get; } = [];
    }

    private sealed class LdfNode(string name)
    {
        public string Name { get; } = name;

        public byte? ConfiguredNad { get; set; }

        /// <summary>The node's own LIN version; a 1.x slave in a 2.x cluster still uses the classic checksum.</summary>
        public string Protocol { get; set; } = string.Empty;

        public byte? InitialNad { get; set; }

        public ushort Supplier { get; set; } = 0x7FFF;

        public ushort Function { get; set; } = 0xFFFF;

        public List<string> ConfigurableFrames { get; } = [];

        public byte Nad => ConfiguredNad ?? InitialNad ?? 0x7F;
    }

    private sealed class LdfEncoding(string name)
    {
        public string Name { get; } = name;

        public Dictionary<long, string> Logical { get; } = [];

        public List<(long Min, long Max, double Scale, double Offset, string Unit)> Physical { get; } = [];
    }

    /// <summary>Everything read from the file, put together into a <see cref="DbcDatabase"/> at the end.</summary>
    private sealed class LdfFile
    {
        public List<string> Warnings { get; } = [];

        public string ProtocolVersion { get; set; } = string.Empty;

        public string LanguageVersion { get; set; } = string.Empty;

        public double? SpeedBps { get; set; }

        public string ChannelName { get; set; } = string.Empty;

        public string Master { get; set; } = string.Empty;

        public List<string> Slaves { get; } = [];

        public List<LdfSignal> Signals { get; } = [];

        public List<LdfFrame> Frames { get; } = [];

        public Dictionary<string, List<string>> Sporadic { get; } = new(StringComparer.Ordinal);

        public List<(string Name, uint Id, List<string> Frames)> EventTriggered { get; } = [];

        public List<LdfNode> NodeAttributes { get; } = [];

        public List<LdfSchedule> Schedules { get; } = [];

        public List<LdfEncoding> Encodings { get; } = [];

        public Dictionary<string, string> Representation { get; } = new(StringComparer.Ordinal);

        /// <summary>LIN 1.x clusters use the classic checksum for every frame.</summary>
        private bool Classic => ProtocolVersion.StartsWith('1');

        public DbcDatabase Build(string? fileName)
        {
            var db = new DbcDatabase(fileName) { Version = ProtocolVersion, Format = DatabaseFormat.Ldf };
            db.MutableAttributes["ProtocolType"] = "LIN";
            if (ProtocolVersion.Length > 0) db.MutableAttributes["LIN_protocol_version"] = ProtocolVersion;
            if (LanguageVersion.Length > 0) db.MutableAttributes["LIN_language_version"] = LanguageVersion;
            if (SpeedBps is double speed) db.MutableAttributes["LIN_speed"] = speed;
            if (ChannelName.Length > 0) db.MutableAttributes["Channel_name"] = ChannelName;
            if (Master.Length > 0) db.MutableAttributes["LIN_master"] = Master;

            db.Nodes = new[] { Master }.Concat(Slaves).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).Select(n => new DbcNode { Name = n }).ToList();

            var signals = new Dictionary<string, LdfSignal>(StringComparer.Ordinal);
            foreach (LdfSignal s in Signals)
            {
                if (!signals.TryAdd(s.Name, s)) Warnings.Add($"Signal {s.Name} is defined twice; the first is used.");
            }

            var encodings = Encodings.ToDictionary(e => e.Name, StringComparer.Ordinal);
            var messages = new List<DbcMessage>();
            var byName = new Dictionary<string, DbcMessage>(StringComparer.Ordinal);
            foreach (LdfFrame f in Frames)
            {
                if (f.Id > CanFrame.MaxLinId)
                {
                    Warnings.Add($"Frame {f.Name}: ID 0x{f.Id:X} is above 0x3F; left out.");
                    continue;
                }

                int length = f.Length ?? Math.Max(1, f.Signals.Select(x => (x.Offset + (signals.TryGetValue(x.Signal, out LdfSignal? s) ? s.Size : 8) + 7) / 8).DefaultIfEmpty(1).Max());
                if (length > CanFrame.MaxLinLength)
                {
                    Warnings.Add($"Frame {f.Name}: {length} bytes is more than a LIN frame holds; cut to 8.");
                    length = CanFrame.MaxLinLength;
                }

                string publisher = f.Publisher switch
                {
                    "*master*" => Master,
                    "*slave*" => string.Empty,
                    _ => f.Publisher,
                };
                var message = new DbcMessage { Id = f.Id, IsExtended = false, Name = f.Name, Size = length, Transmitter = publisher };
                message.IsLin = true;
                bool oldPublisher = NodeAttributes.FirstOrDefault(n => n.Name == publisher)?.Protocol.StartsWith('1') == true;
                message.LinClassicChecksum = Classic || oldPublisher || LinBus.AlwaysClassic(f.Id);
                foreach ((string signalName, int offset) in f.Signals)
                {
                    if (!signals.TryGetValue(signalName, out LdfSignal? s))
                    {
                        Warnings.Add($"Frame {f.Name}: signal {signalName} is not defined; left out.");
                        continue;
                    }

                    if (offset + s.Size > length * 8) Warnings.Add($"Frame {f.Name}: signal {signalName} runs past the frame's {length} bytes.");
                    LdfEncoding? encoding = Representation.TryGetValue(signalName, out string? encodingName) ? encodings.GetValueOrDefault(encodingName) : null;
                    message.AddSignal(ToSignal(s, offset, encoding));
                }

                if (byName.TryAdd(f.Name, message)) messages.Add(message);
                else Warnings.Add($"Frame {f.Name} is defined twice; the first is used.");
            }

            foreach ((string name, uint id, List<string> _) in EventTriggered)
            {
                if (id > CanFrame.MaxLinId || byName.ContainsKey(name)) continue;

                // Its data starts with the protected ID of the frame it carries; the rest is not decoded here.
                var message = new DbcMessage { Id = id, IsExtended = false, Name = name, Size = 8 };
                message.IsLin = true;
                message.LinClassicChecksum = Classic;
                byName[name] = message;
                messages.Add(message);
            }

            db.Messages = messages;
            db.LinSchedules = Schedules.Select(s => BuildSchedule(s, byName)).ToList();
            db.Warnings = Warnings;
            db.Index();
            return db;
        }

        private static DbcSignal ToSignal(LdfSignal s, int offset, LdfEncoding? encoding)
        {
            double maxRaw = s.Size >= 64 ? ulong.MaxValue : (1UL << s.Size) - 1;
            double factor = 1;
            double add = 0;
            double min = 0;
            double max = maxRaw;
            string unit = string.Empty;
            if (encoding is not null && encoding.Physical.Count > 0)
            {
                // A signal may have several physical ranges; the widest one sets the scale.
                (long lo, long hi, double scale, double off, string u) = encoding.Physical.MaxBy(p => p.Max - p.Min);
                factor = scale == 0 ? 1 : scale;
                add = off;
                unit = u;
                double a = (lo * factor) + add;
                double b = (hi * factor) + add;
                min = Math.Min(a, b);
                max = Math.Max(a, b);
            }

            var signal = new DbcSignal
            {
                Name = s.Name,
                StartBit = offset,
                Length = s.Size,
                ByteOrder = SignalByteOrder.LittleEndian,
                IsSigned = false,
                Factor = factor,
                Offset = add,
                Minimum = min,
                Maximum = max,
                Unit = unit,
                Receivers = s.Subscribers,
            };
            signal.InitialRaw = s.Init;
            if (encoding is not null && encoding.Logical.Count > 0) signal.ValueDescriptions = new Dictionary<long, string>(encoding.Logical);
            return signal;
        }

        private LinScheduleTable BuildSchedule(LdfSchedule schedule, Dictionary<string, DbcMessage> byName)
        {
            var entries = new List<LinScheduleEntry>();
            foreach (LdfScheduleEntry e in schedule.Entries)
            {
                try
                {
                    entries.Add(BuildEntry(e, byName));
                }
                catch (FormatException ex)
                {
                    Warnings.Add($"Line {e.Line}: schedule {schedule.Name}, {e.Command}: {ex.Message}");
                    entries.Add(new LinScheduleEntry(e.Command, e.DelayMs));
                }
            }

            return new LinScheduleTable(schedule.Name, entries);
        }

        private LinScheduleEntry BuildEntry(LdfScheduleEntry e, Dictionary<string, DbcMessage> byName)
        {
            var entry = new LinScheduleEntry(e.Command, e.DelayMs);
            if (e.Args.Count == 0)
            {
                // A sporadic frame slot carries one of its frames, which the master publishes.
                string frameName = Sporadic.TryGetValue(e.Command, out List<string>? carried) && carried.Count > 0 ? carried[0] : e.Command;
                if (!byName.TryGetValue(frameName, out DbcMessage? m)) throw new FormatException("no frame of that name.");
                bool masterSends = m.Transmitter.Length > 0 && m.Transmitter == Master;
                CanFrame frame = masterSends ? m.ToFrame(m.Encode()) : CanFrame.LinHeader(m.Id, m.Size);
                return entry with { Frame = frame, Message = m };
            }

            byte[] request = e.Command switch
            {
                "FreeFormat" => [.. e.Args.Select(a => (byte)Reader.ParseInteger(a))],
                "AssignNAD" => AssignNad(Node(e.Args, 0)),
                "SaveConfiguration" => [Node(e.Args, 0).Nad, 0x01, 0xB6, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF],
                "ConditionalChangeNAD" when e.Args.Count == 6 => [.. e.Args.Take(1).Select(a => (byte)Reader.ParseInteger(a)), 0x06, 0xB3, .. e.Args.Skip(1).Select(a => (byte)Reader.ParseInteger(a))],
                "DataDump" when e.Args.Count == 6 => [Node(e.Args, 0).Nad, 0x06, 0xB4, .. e.Args.Skip(1).Select(a => (byte)Reader.ParseInteger(a))],
                "AssignFrameIdRange" => AssignFrameIdRange(Node(e.Args, 0), e.Args, byName),
                _ => throw new FormatException("this command is not built; the slot stays empty."),
            };
            if (request.Length != 8) throw new FormatException($"the request has {request.Length} bytes, not 8.");
            DbcMessage? masterReq = byName.Values.FirstOrDefault(m => m.Id == LinBus.MasterRequestId);
            return entry with { Frame = CanFrame.Lin(LinBus.MasterRequestId, request, classicChecksum: true), Message = masterReq };
        }

        private LdfNode Node(List<Token> args, int at)
        {
            if (args.Count <= at) throw new FormatException("the node is missing.");
            string name = args[at].Text;
            return NodeAttributes.FirstOrDefault(n => n.Name == name) ?? throw new FormatException($"node {name} has no Node_attributes.");
        }

        private static byte[] AssignNad(LdfNode node) =>
            [node.InitialNad ?? node.Nad, 0x06, 0xB0, (byte)node.Supplier, (byte)(node.Supplier >> 8), (byte)node.Function, (byte)(node.Function >> 8), node.Nad];

        private static byte[] AssignFrameIdRange(LdfNode node, List<Token> args, Dictionary<string, DbcMessage> byName)
        {
            if (args.Count < 2) throw new FormatException("the frame index is missing.");
            int index = (int)Reader.ParseInteger(args[1]);
            byte[] pids = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                if (args.Count >= 6)
                {
                    pids[i] = (byte)Reader.ParseInteger(args[2 + i]);
                }
                else
                {
                    int at = index + i;
                    pids[i] = at < node.ConfigurableFrames.Count && byName.TryGetValue(node.ConfigurableFrames[at], out DbcMessage? m) ? LinBus.ProtectedId(m.Id) : (byte)0xFF;
                }
            }

            return [node.Nad, 0x06, 0xB7, (byte)index, .. pids];
        }
    }

    /// <summary>Walks the token list with the few helpers an LDF needs.</summary>
    private sealed class Reader(List<Token> tokens, List<string> warnings)
    {
        public List<string> Warnings { get; } = warnings;

        public int Position { get; private set; }

        public bool AtEnd => tokens[Position].Kind == TokenKind.End;

        public Token Peek => tokens[Position];

        public Token Next()
        {
            Token t = tokens[Position];
            if (t.Kind != TokenKind.End) Position++;
            return t;
        }

        public bool Accept(string text)
        {
            if (Peek.Kind == TokenKind.String || Peek.Text != text) return false;
            Position++;
            return true;
        }

        public void Expect(string text)
        {
            if (!Accept(text)) throw new FormatException($"'{text}' expected, found {Describe(Peek)}.");
        }

        public string Name()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Identifier) throw new FormatException($"a name expected, found {Describe(t)}.");
            return t.Text;
        }

        public string Text()
        {
            Token t = Next();
            if (t.Kind != TokenKind.String) throw new FormatException($"text in quotes expected, found {Describe(t)}.");
            return t.Text;
        }

        public double Number()
        {
            Token t = Next();
            if (t.Kind != TokenKind.Number) throw new FormatException($"a number expected, found {Describe(t)}.");
            if (t.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ParseInteger(t);
            return double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                ? d
                : throw new FormatException($"a number expected, found '{t.Text}' (line {t.Line}).");
        }

        public long Integer() => ParseInteger(Next());

        /// <summary>Names separated by commas, up to the ';' (taken when <paramref name="expectSemicolon"/>).</summary>
        public List<string> NameList(bool expectSemicolon = true)
        {
            var names = new List<string> { Name() };
            while (Accept(",")) names.Add(Name());
            if (expectSemicolon) Expect(";");
            return names;
        }

        /// <summary>Skips to just after the next ';' at this level, or to just before the '}' that closes it.</summary>
        public void SkipStatement()
        {
            int depth = 0;
            while (!AtEnd)
            {
                string t = Peek.Kind == TokenKind.String ? string.Empty : Peek.Text;
                if (t == "}" && depth == 0) return;
                Position++;
                if (t == "{") depth++;
                else if (t == "}") depth--;
                else if (t == ";" && depth == 0) return;
            }
        }

        /// <summary>Skips everything up to and including the '}' that closes the block just opened.</summary>
        public void SkipToClose()
        {
            int depth = 1;
            while (!AtEnd && depth > 0)
            {
                Token t = Next();
                if (t.Kind == TokenKind.String) continue;
                if (t.Text == "{") depth++;
                else if (t.Text == "}") depth--;
            }
        }

        public static long ParseInteger(Token t)
        {
            if (t.Kind != TokenKind.Number) throw new FormatException($"a number expected, found {Describe(t)}.");
            string s = t.Text;
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hex) && hex <= long.MaxValue)
                {
                    return (long)hex;
                }

                throw new FormatException($"a hexadecimal number expected, found {s}.");
            }

            if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) return v;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) throw new FormatException($"a number expected, found {s}.");
            if (d != Math.Floor(d) || d < long.MinValue || d >= long.MaxValue) throw new FormatException($"a whole number expected, found {s}.");
            return (long)d;
        }

        private static string Describe(Token t) => t.Kind == TokenKind.End ? "the end of the file" : $"'{t.Text}' (line {t.Line})";
    }
}
