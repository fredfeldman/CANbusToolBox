using System.Globalization;
using System.Text;

namespace CanToolBox.Dbc;

/// <summary>
/// Reads PCAN Symbol Editor files (SYM, format 5 and 6): enums, shared signals, and the send, receive and
/// send-receive symbols with their variables, multiplexing (one section per multiplexor value), ID ranges,
/// CAN FD types, lengths, cycle times and comments. Motorola start bits are read as cantools reads them.
/// </summary>
public static class SymParser
{
    private enum Section
    {
        Header,
        Enums,
        Signals,
        Symbols,
        Other,
    }

    public static DbcDatabase Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Parse(DbcParser.ReadText(File.ReadAllBytes(path)), Path.GetFileName(path));
    }

    public static DbcDatabase Parse(string text, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var b = new ImportBuilder(DatabaseFormat.Sym, fileName);
        var file = new SymFile(b.Warnings);
        file.Read(text);
        if (file.Version is null) throw new FormatException("This is not a SYM file: it has no FormatVersion line.");
        file.Build(b);
        return b.Build();
    }

    /// <summary>A signal's definition, without its place in a frame.</summary>
    private sealed record SymSignal(string Name, string Type, int Length, bool BigEndian, Dictionary<string, string> Options, string Comment);

    /// <summary>One <c>[Name]</c> section.</summary>
    private sealed class SymSection(string name, int line, string kind)
    {
        public string Name { get; } = name;

        public int Line { get; } = line;

        /// <summary>SEND, RECEIVE or SENDRECEIVE.</summary>
        public string Kind { get; } = kind;

        public string? Id { get; set; }

        public string IdComment { get; set; } = string.Empty;

        public string? Type { get; set; }

        public int? Length { get; set; }

        public double? CycleTime { get; set; }

        /// <summary>The multiplexor and the value this section is for.</summary>
        public (SymSignal Signal, int Start, long Value)? Mux { get; set; }

        public List<(SymSignal Signal, int Start)> Signals { get; } = [];
    }

    private sealed class SymFile(List<string> warnings)
    {
        private readonly Dictionary<string, Dictionary<long, string>> _enums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SymSignal> _signals = new(StringComparer.Ordinal);
        private readonly List<SymSection> _sections = [];
        private bool? _bitRateSwitch;

        public string? Version { get; private set; }

        public string Title { get; private set; } = string.Empty;

        public void Read(string text)
        {
            string[] lines = text.Split('\n');
            var section = Section.Header;
            string kind = string.Empty;
            SymSection? current = null;
            for (int i = 0; i < lines.Length; i++)
            {
                int lineNo = i + 1;
                (string line, string comment) = SplitComment(lines[i]);
                line = line.Trim();
                if (line.Length == 0) continue;
                try
                {
                    if (line.StartsWith('{') && line.EndsWith('}'))
                    {
                        string name = line[1..^1].Trim().ToUpperInvariant();
                        current = null;
                        (section, kind) = name switch
                        {
                            "ENUMS" => (Section.Enums, string.Empty),
                            "SIGNALS" => (Section.Signals, string.Empty),
                            "SEND" or "RECEIVE" or "SENDRECEIVE" => (Section.Symbols, name),
                            _ => (Section.Other, string.Empty),
                        };
                        continue;
                    }

                    switch (section)
                    {
                        case Section.Header:
                            ReadHeader(line);
                            break;
                        case Section.Enums:
                            // An enum may run over several lines, up to its closing parenthesis.
                            var full = new StringBuilder(line);
                            while (!ClosesEnum(full.ToString()) && i + 1 < lines.Length)
                            {
                                full.Append(' ').Append(SplitComment(lines[++i]).Text.Trim());
                            }

                            ReadEnum(full.ToString());
                            break;
                        case Section.Signals:
                            if (!line.StartsWith("Sig=", StringComparison.OrdinalIgnoreCase)) throw new FormatException("only Sig= lines belong in {SIGNALS}.");
                            SymSignal shared = ReadDefinition(Tokens(line[4..]), withPlace: false, comment).Signal;
                            if (!_signals.TryAdd(shared.Name, shared)) warnings.Add($"Line {lineNo}: signal {shared.Name} is defined twice; the first is used.");
                            break;
                        case Section.Symbols:
                            if (line.StartsWith('[') && line.EndsWith(']'))
                            {
                                current = new SymSection(line[1..^1].Trim(), lineNo, kind);
                                _sections.Add(current);
                            }
                            else if (current is null)
                            {
                                throw new FormatException("a line outside any [symbol].");
                            }
                            else
                            {
                                ReadSymbolLine(current, line, comment);
                            }

                            break;
                    }
                }
                catch (FormatException ex)
                {
                    warnings.Add($"Line {lineNo}: {ex.Message}");
                }
            }
        }

        public void Build(ImportBuilder b)
        {
            b.Database.Version = Version ?? string.Empty;
            b.Database.Comment = Title;
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (SymSection main in _sections.Where(s => s.Id is not null))
            {
                if (!done.Add(main.Name))
                {
                    warnings.Add($"Line {main.Line}: symbol {main.Name} has a second ID= section; left out.");
                    continue;
                }

                try
                {
                    // The other sections of the same name are its other multiplexor values.
                    List<SymSection> parts = [main, .. _sections.Where(s => s.Name == main.Name && s.Id is null)];
                    BuildMessages(b, main, parts);
                }
                catch (FormatException ex)
                {
                    warnings.Add($"Line {main.Line}: symbol {main.Name}: {ex.Message} Left out.");
                }
            }

            foreach (SymSection orphan in _sections.Where(s => s.Id is null && !done.Contains(s.Name)))
            {
                warnings.Add($"Line {orphan.Line}: symbol {orphan.Name} has no ID=; left out.");
            }
        }

        private void BuildMessages(ImportBuilder b, SymSection main, List<SymSection> parts)
        {
            (uint first, uint last, bool longId) = ParseIds(main.Id!);
            string type = (main.Type ?? "Standard").ToUpperInvariant();
            bool extended = longId || type is "EXTENDED" or "FDEXTENDED" || last > 0x7FF;
            bool fd = type is "FDSTANDARD" or "FDEXTENDED";
            if (last > 0x1FFF_FFFF) throw new FormatException($"ID 0x{last:X} is more than 29 bits.");
            if (last - first > 255) throw new FormatException("an ID range of more than 256 IDs.");
            int size = parts.Max(p => p.Length ?? 0);
            if (size == 0) size = 8;
            if (size > 64) throw new FormatException($"{size} bytes is more than CAN FD holds.");
            if (parts.Count > 1 && parts.Any(p => p.Mux is null)) throw new FormatException("a section of a multiplexed symbol has no Mux= line.");

            for (uint id = first; id <= last; id++)
            {
                string name = KcdParser.Identifier(main.Name);
                var message = new DbcMessage { Id = id, IsExtended = extended, Name = b.UniqueName(name, id), Size = size };
                message.Comment = main.IdComment;
                if (main.Mux is { } mux)
                {
                    DbcSignal selector = ToSignal(b, mux.Signal, mux.Start, null, null, isMultiplexor: true);
                    message.AddSignal(selector);
                    foreach (SymSection part in parts)
                    {
                        foreach ((SymSignal s, int start) in part.Signals) message.AddSignal(ToSignal(b, s, start, selector, part.Mux!.Value.Value));
                    }

                    ImportBuilder.MergeRepeatedMuxSignals(message);
                }
                else
                {
                    foreach ((SymSignal s, int start) in main.Signals) message.AddSignal(ToSignal(b, s, start, null, null));
                }

                b.SetFrameFormat(message, fd, _bitRateSwitch ?? true);
                if (main.CycleTime is double cycle) b.SetCycleTime(message, cycle);
                b.SetText(message, "SymDirection", DbcObjectType.Message, main.Kind);
                foreach (DbcSignal s in message.Signals)
                {
                    if (!s.Fits(size)) warnings.Add($"{message.Name}.{s.Name} runs past the message's {size} bytes.");

                }

                b.TryAdd(message);
            }
        }

        private DbcSignal ToSignal(ImportBuilder b, SymSignal s, int start, DbcSignal? mux, long? muxValue, bool isMultiplexor = false)
        {
            SignalValueType valueType = s.Type switch
            {
                "float" => SignalValueType.Float32,
                "double" => SignalValueType.Float64,
                _ => SignalValueType.Integer,
            };
            bool signed = s.Type == "signed";
            double factor = Option(s, "f") ?? 1;
            double offset = Option(s, "o") ?? 0;
            (double lo, double hi) = s.Type == "bit" ? (0, 1) : ImportBuilder.RawRange(s.Length, signed, factor, offset, valueType);
            var signal = new DbcSignal
            {
                Name = KcdParser.Identifier(s.Name),
                StartBit = s.BigEndian ? ImportBuilder.MotorolaStartFromMsb0(start) : start,
                Length = s.Length,
                ByteOrder = s.BigEndian ? SignalByteOrder.BigEndian : SignalByteOrder.LittleEndian,
                IsSigned = signed,
                Factor = factor,
                Offset = offset,
                Minimum = Option(s, "min") ?? lo,
                Maximum = Option(s, "max") ?? hi,
                Unit = s.Options.GetValueOrDefault("u") ?? string.Empty,
                IsMultiplexor = isMultiplexor,
                MultiplexValue = muxValue,
            };
            signal.ValueType = valueType;
            signal.MultiplexorSignal = mux;
            signal.Comment = s.Comment.Length > 0 ? s.Comment : s.Options.GetValueOrDefault("ln") ?? string.Empty;
            string? enumName = s.Options.GetValueOrDefault("e") ?? (_enums.ContainsKey(s.Type) ? s.Type : null);
            if (enumName is not null)
            {
                if (_enums.TryGetValue(enumName, out Dictionary<long, string>? values)) signal.ValueDescriptions = new Dictionary<long, string>(values);
                else warnings.Add($"Signal {s.Name}: enum {enumName} is not defined.");
            }

            // /d: is the value the signal starts from, as a physical value.
            if (s.Options.TryGetValue("d", out string? d) && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out double initial))
            {
                b.SetInitialRaw(signal, signal.ToRaw(initial));
            }
            return signal;
        }


        private static double? Option(SymSignal s, string key)
        {
            if (!s.Options.TryGetValue(key, out string? text)) return null;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? v
                : throw new FormatException($"signal {s.Name}: /{key}:{text} is not a number.");
        }

        private void ReadHeader(string line)
        {
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0) throw new FormatException($"'{line}' is not a setting.");
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "FormatVersion":
                    Version = value;
                    if (!value.StartsWith('5') && !value.StartsWith('6')) warnings.Add($"FormatVersion {value}: only 5.x and 6.x are known; read as 6.0.");
                    break;
                case "Title":
                    Title = Unquote(value);
                    break;
                case "BRS":
                    _bitRateSwitch = value is not ("0" or "false" or "False" or "FALSE");
                    break;
            }
        }

        private static bool ClosesEnum(string text)
        {
            bool quoted = false;
            foreach (char c in text)
            {
                if (c == '"') quoted = !quoted;
                else if (c == ')' && !quoted) return true;
            }

            return false;
        }

        private void ReadEnum(string line)
        {
            if (!line.StartsWith("Enum=", StringComparison.OrdinalIgnoreCase)) throw new FormatException("only Enum= lines belong in {ENUMS}.");
            int open = line.IndexOf('(', StringComparison.Ordinal);
            int close = line.LastIndexOf(')');
            if (open < 0 || close < open) throw new FormatException("an enum needs its values in parentheses.");
            string name = line[5..open].Trim();
            var values = new Dictionary<long, string>();
            List<string> tokens = Tokens(line[(open + 1)..close]);
            // value = "text" , value = "text" …
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == ",") continue;
                string token = tokens[i];
                string valueText;
                string text;
                int eq = token.IndexOf('=', StringComparison.Ordinal);
                if (eq >= 0)
                {
                    valueText = token[..eq];
                    text = token[(eq + 1)..];
                    if (text.Length == 0 && i + 1 < tokens.Count) text = tokens[++i];
                }
                else if (i + 2 < tokens.Count && tokens[i + 1] == "=")
                {
                    valueText = token;
                    text = tokens[i + 2];
                    i += 2;
                }
                else
                {
                    throw new FormatException($"enum {name}: '{token}' is not value=\"text\".");
                }

                values[ParseNumber(valueText)] = Unquote(text);
            }

            _enums[name] = values;
        }

        private void ReadSymbolLine(SymSection s, string line, string comment)
        {
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0) throw new FormatException($"'{line}' is not a setting.");
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            switch (key.ToUpperInvariant())
            {
                case "ID":
                    s.Id = value;
                    s.IdComment = comment;
                    break;
                case "TYPE":
                    s.Type = value;
                    break;
                case "LEN" or "DLC":
                    s.Length = (int)ParseNumber(value);
                    break;
                case "CYCLETIME":
                    s.CycleTime = ParseNumber(Tokens(value)[0]);
                    break;
                case "VAR":
                    (SymSignal v, int start) = ReadDefinition(Tokens(value), withPlace: true, comment);
                    s.Signals.Add((v, start));
                    break;
                case "SIG":
                    List<string> t = Tokens(value);
                    if (t.Count < 2) throw new FormatException("Sig= in a symbol needs a signal name and a start bit.");
                    if (!_signals.TryGetValue(t[0], out SymSignal? shared)) throw new FormatException($"signal {t[0]} is not in {{SIGNALS}}.");
                    s.Signals.Add((shared, (int)ParseNumber(t[1])));
                    break;
                case "MUX":
                    // Mux=Name start,length value [-t] [-m]
                    List<string> m = Tokens(value);
                    if (m.Count < 5 || m[2] != ",") throw new FormatException("Mux= needs a name, start,length and a value.");
                    int muxStart = (int)ParseNumber(m[1]);
                    int muxLength = (int)ParseNumber(m[3]);
                    long muxValue = ParseNumber(m[4]);
                    bool big = m.Skip(5).Contains("-m");
                    if (muxLength is < 1 or > 64) throw new FormatException($"the multiplexor's {muxLength} bits is not 1 to 64.");
                    var selector = new SymSignal(m[0], "unsigned", muxLength, big, new Dictionary<string, string>(), comment);
                    s.Mux = (selector, muxStart, muxValue);
                    break;
                default:
                    // Timeout, MinInterval, Color …: nothing to decode with.
                    break;
            }
        }

        /// <summary>
        /// <c>Name type [start,]length [flags] [/x:options]</c>: a {SIGNALS} entry has a length (or none for
        /// bit, char, float and double), a Var= has start,length.
        /// </summary>
        private (SymSignal Signal, int Start) ReadDefinition(List<string> t, bool withPlace, string comment)
        {
            if (t.Count < 2) throw new FormatException("a signal needs a name and a type.");
            string name = t[0];
            string type = t[1];
            int at = 2;
            int start = 0;
            int? length = null;
            if (withPlace)
            {
                if (t.Count < 5 || t[3] != ",") throw new FormatException($"Var={name} needs start,length after its type.");
                start = (int)ParseNumber(t[2]);
                length = (int)ParseNumber(t[4]);
                at = 5;
            }
            else if (t.Count > 2 && IsNumber(t[2]))
            {
                length = (int)ParseNumber(t[2]);
                at = 3;
            }

            bool big = false;
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (; at < t.Count; at++)
            {
                string token = t[at];
                if (token == "-m")
                {
                    big = true;
                }
                else if (token.StartsWith('/') && token.IndexOf(':', StringComparison.Ordinal) is int colon and > 1)
                {
                    string value = token[(colon + 1)..];
                    if (value.Length == 0 && at + 1 < t.Count && !t[at + 1].StartsWith('/') && !t[at + 1].StartsWith('-')) value = t[++at];
                    options[token[1..colon].ToLowerInvariant()] = Unquote(value);
                }
            }

            int fixedLength = type switch
            {
                "float" => 32,
                "double" => 64,
                "bit" => 1,
                "char" => 8,
                _ => 0,
            };
            if (fixedLength > 0 && length is int given && given != fixedLength)
            {
                if (type is "float" or "double") throw new FormatException($"{name}: a {type} needs {fixedLength} bits, not {given}.");
                fixedLength = given;
            }

            int bits = fixedLength > 0 ? fixedLength : length ?? throw new FormatException($"{name}: a {type} signal needs a length.");
            if (bits is < 1 or > 64) throw new FormatException($"{name}: {bits} bits is not 1 to 64.");
            return (new SymSignal(name, type, bits, big, options, comment), start);
        }

        /// <summary><c>123h</c>, <c>123h-125h</c>; a long ID (8 hex digits) is a 29-bit one.</summary>
        private static (uint First, uint Last, bool LongId) ParseIds(string text)
        {
            string[] parts = text.Replace(" ", string.Empty, StringComparison.Ordinal).Split('-');
            uint first = (uint)ParseNumber(parts[0], hexDefault: true);
            uint last = parts.Length > 1 && parts[1].Length > 0 ? (uint)ParseNumber(parts[1], hexDefault: true) : first;
            if (last < first) throw new FormatException($"the ID range {text} runs backwards.");
            return (first, last, parts[0].TrimEnd('h', 'H').Length == 8);
        }

        private static bool IsNumber(string token) =>
            token.Length > 0 && (char.IsAsciiDigit(token[0]) || (token[0] == '-' && token.Length > 1 && char.IsAsciiDigit(token[1])));

        /// <summary>A whole number: decimal, or hexadecimal with an <c>h</c> at the end (or always, for IDs).</summary>
        private static long ParseNumber(string text, bool hexDefault = false)
        {
            string t = text.Trim();
            bool hex = hexDefault;
            if (t.EndsWith('h') || t.EndsWith('H'))
            {
                hex = true;
                t = t[..^1];
            }
            else if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                hex = true;
                t = t[2..];
            }

            if (hex && long.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long h)) return h;
            if (!hex && long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long d)) return d;
            if (!hex && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) && f == Math.Floor(f) && Math.Abs(f) < 1e15) return (long)f;
            throw new FormatException($"'{text}' is not a whole number.");
        }

        private static string Unquote(string text)
        {
            string t = text.Trim();
            return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal) : t;
        }

        /// <summary>The line without its <c>//</c> comment (outside quotes), and the comment's text.</summary>
        private static (string Text, string Comment) SplitComment(string line)
        {
            bool quoted = false;
            for (int i = 0; i < line.Length - 1; i++)
            {
                if (line[i] == '"') quoted = !quoted;
                else if (!quoted && line[i] == '/' && line[i + 1] == '/') return (line[..i], line[(i + 2)..].Trim());
            }

            return (line.TrimEnd('\r'), string.Empty);
        }

        /// <summary>Splits on spaces and tabs; a comma is a token of its own; quotes keep spaces and commas in.</summary>
        private static List<string> Tokens(string text)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool quoted = false;
            foreach (char c in text)
            {
                if (c == '"')
                {
                    quoted = !quoted;
                    current.Append(c);
                }
                else if (!quoted && (c is ' ' or '\t' or '\r'))
                {
                    Flush();
                }
                else if (!quoted && c == ',')
                {
                    Flush();
                    tokens.Add(",");
                }
                else
                {
                    current.Append(c);
                }
            }

            Flush();
            return tokens;

            void Flush()
            {
                if (current.Length > 0) tokens.Add(current.ToString());
                current.Clear();
            }
        }
    }
}
