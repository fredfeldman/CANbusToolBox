using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace CanToolBox.Dbc;

/// <summary>
/// Reads Kayak CAN definition files (KCD, XML): nodes, every bus's messages with their signals, notes, label sets,
/// float values, multiplexing and cycle times. Big-endian offsets are read as cantools reads them.
/// </summary>
public static class KcdParser
{
    private const string Namespace = "http://kayak.2codeornot2code.org/1.0";

    public static DbcDatabase Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Parse(DatabaseFile.ReadXml(File.ReadAllBytes(path)), Path.GetFileName(path));
    }

    public static DbcDatabase Parse(string xml, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return Parse(DatabaseFile.ReadXml(System.Text.Encoding.UTF8.GetBytes(xml)), fileName);
    }

    internal static DbcDatabase Parse(XDocument document, string? fileName)
    {
        XElement root = document.Root ?? throw new FormatException("The file is empty.");
        if (root.Name.LocalName != "NetworkDefinition") throw new FormatException($"This is not a KCD file: its root is <{root.Name.LocalName}>, not <NetworkDefinition>.");
        XNamespace ns = root.Name.Namespace;
        if (ns != Namespace && ns != XNamespace.None) throw new FormatException($"This is not a KCD file: its namespace is {ns}.");

        var b = new ImportBuilder(DatabaseFormat.Kcd, fileName);
        if (root.Element(ns + "Document") is { } doc)
        {
            b.Database.Version = Attr(doc, "version") ?? string.Empty;
            b.Database.Comment = doc.Value.Trim();
            b.SetText(b.Database, "Author", DbcObjectType.Network, Attr(doc, "author") ?? string.Empty);
            b.SetText(b.Database, "Company", DbcObjectType.Network, Attr(doc, "company") ?? string.Empty);
        }

        var nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement n in root.Elements(ns + "Node"))
        {
            string? id = Attr(n, "id");
            string? name = Attr(n, "name");
            if (id is null || name is null)
            {
                b.Warnings.Add($"Line {Line(n)}: a Node needs an id and a name; left out.");
                continue;
            }

            nodes[id] = Identifier(name);
            b.AddNode(Identifier(name));
        }

        List<XElement> buses = [.. root.Elements(ns + "Bus")];
        if (buses.Count > 1) b.SetText(b.Database, "BusNames", DbcObjectType.Network, string.Join(", ", buses.Select(x => Attr(x, "name") ?? "?")));
        foreach (XElement bus in buses)
        {
            if (Attr(bus, "baudrate") is { } rate && double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out double bps))
            {
                b.Database.MutableAttributes.TryAdd("Baudrate", bps);
            }

            foreach (XElement m in bus.Elements(ns + "Message"))
            {
                try
                {
                    ReadMessage(m, ns, nodes, b);
                }
                catch (FormatException ex)
                {
                    b.Warnings.Add($"Line {Line(m)}: message {Attr(m, "name") ?? "?"}: {ex.Message} Left out.");
                }
            }
        }

        return b.Build();
    }

    private static void ReadMessage(XElement m, XNamespace ns, Dictionary<string, string> nodes, ImportBuilder b)
    {
        string name = Identifier(Attr(m, "name") ?? throw new FormatException("it has no name."));
        uint id = (uint)ParseInteger(Attr(m, "id") ?? throw new FormatException("it has no id."), "id");
        bool extended = Attr(m, "format") == "extended" || id > 0x7FF;
        if (id > 0x1FFF_FFFF) throw new FormatException($"ID 0x{id:X} is more than 29 bits.");

        var signals = new List<DbcSignal>();
        foreach (XElement s in m.Elements(ns + "Signal")) Add(signals, ReadSignal(s, ns, nodes, b, null, null));
        foreach (XElement mux in m.Elements(ns + "Multiplex"))
        {
            DbcSignal? selector = ReadSignal(mux, ns, nodes, b, null, null, isMultiplexor: true);
            if (selector is null) continue;
            signals.Add(selector);
            foreach (XElement group in mux.Elements(ns + "MuxGroup"))
            {
                if (Attr(group, "count") is not { } count || !long.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                {
                    b.Warnings.Add($"Line {Line(group)}: a MuxGroup needs a whole-number count; left out.");
                    continue;
                }

                foreach (XElement s in group.Elements(ns + "Signal")) Add(signals, ReadSignal(s, ns, nodes, b, selector, value));
            }
        }

        string length = Attr(m, "length") ?? "auto";
        int size = length == "auto"
            ? signals.Select(s => (s.BitPositions().DefaultIfEmpty(0).Max() / 8) + 1).DefaultIfEmpty(0).Max()
            : (int)ParseInteger(length, "length");
        if (size is < 0 or > 64) throw new FormatException($"a length of {size} bytes is more than CAN FD holds.");

        string producer = m.Element(ns + "Producer")?.Elements(ns + "NodeRef").Select(r => Attr(r, "id")).OfType<string>()
            .Select(r => nodes.GetValueOrDefault(r)).OfType<string>().FirstOrDefault() ?? string.Empty;
        var message = new DbcMessage { Id = id, IsExtended = extended, Name = b.UniqueName(name, id), Size = size, Transmitter = producer };
        message.Comment = Notes(m, ns);
        foreach (DbcSignal s in signals) message.AddSignal(s);
        ImportBuilder.MergeRepeatedMuxSignals(message);
        b.SetFrameFormat(message, fd: size > 8);
        if (Attr(m, "interval") is { } interval && double.TryParse(interval, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) b.SetCycleTime(message, ms);
        foreach (DbcSignal s in message.Signals.Where(s => !s.Fits(size)))
        {
            b.Warnings.Add($"{name}.{s.Name} runs past the message's {size} bytes.");
        }

        b.TryAdd(message);
    }

    private static void Add(List<DbcSignal> signals, DbcSignal? signal)
    {
        if (signal is not null) signals.Add(signal);
    }

    private static DbcSignal? ReadSignal(XElement e, XNamespace ns, Dictionary<string, string> nodes, ImportBuilder b, DbcSignal? mux, long? muxValue, bool isMultiplexor = false)
    {
        string? name = Attr(e, "name");
        try
        {
            if (name is null) throw new FormatException("it has no name.");
            int offset = (int)ParseInteger(Attr(e, "offset") ?? throw new FormatException("it has no offset."), "offset");
            int length = (int)ParseInteger(Attr(e, "length") ?? "1", "length");
            if (length is < 1 or > 64) throw new FormatException($"{length} bits is not 1 to 64.");
            bool big = Attr(e, "endianess") == "big";

            XElement? value = e.Element(ns + "Value");
            string type = (value is null ? null : Attr(value, "type")) ?? "unsigned";
            double factor = Number(value, "slope", 1);
            double add = Number(value, "intercept", 0);
            SignalValueType valueType = type switch
            {
                "single" when length == 32 => SignalValueType.Float32,
                "double" when length == 64 => SignalValueType.Float64,
                "single" or "double" => throw new FormatException($"a {type} value needs {(type == "single" ? 32 : 64)} bits, not {length}."),
                _ => SignalValueType.Integer,
            };
            bool signed = type == "signed";
            (double lo, double hi) = ImportBuilder.RawRange(length, signed, factor, add, valueType);

            var signal = new DbcSignal
            {
                Name = Identifier(name),
                StartBit = big ? ImportBuilder.MotorolaStartFromMsb0(offset) : offset,
                Length = length,
                ByteOrder = big ? SignalByteOrder.BigEndian : SignalByteOrder.LittleEndian,
                IsSigned = signed,
                Factor = factor,
                Offset = add,
                Minimum = Number(value, "min", lo),
                Maximum = Number(value, "max", hi),
                Unit = (value is null ? null : Attr(value, "unit")) ?? string.Empty,
                Receivers = e.Element(ns + "Consumer")?.Elements(ns + "NodeRef").Select(r => Attr(r, "id")).OfType<string>()
                    .Select(r => nodes.GetValueOrDefault(r)).OfType<string>().ToList() ?? [],
                IsMultiplexor = isMultiplexor,
                MultiplexValue = muxValue,
            };
            signal.ValueType = valueType;
            signal.MultiplexorSignal = mux;
            signal.Comment = Notes(e, ns);
            if (e.Element(ns + "LabelSet") is { } labels) signal.ValueDescriptions = Labels(labels, ns, b);
            return signal;
        }
        catch (FormatException ex)
        {
            b.Warnings.Add($"Line {Line(e)}: signal {name ?? "?"}: {ex.Message} Left out.");
            return null;
        }
    }

    private static Dictionary<long, string> Labels(XElement set, XNamespace ns, ImportBuilder b)
    {
        var result = new Dictionary<long, string>();
        foreach (XElement label in set.Elements())
        {
            string? name = Attr(label, "name");
            if (label.Name == ns + "Label" && name is not null && long.TryParse(Attr(label, "value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
            {
                result[v] = name;
            }
            else if (label.Name == ns + "LabelGroup" && name is not null
                && long.TryParse(Attr(label, "from"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long from)
                && long.TryParse(Attr(label, "to"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long to)
                && to >= from && to - from < 256)
            {
                // A range of values with one text: each value gets it, as DBC value tables have no ranges.
                for (long x = from; x <= to; x++) result.TryAdd(x, name);
            }
            else
            {
                b.Warnings.Add($"Line {Line(label)}: a {label.Name.LocalName} that cannot be read; left out.");
            }
        }

        return result;
    }

    private static string Notes(XElement e, XNamespace ns) => string.Join(Environment.NewLine, e.Elements(ns + "Notes").Select(n => n.Value.Trim())).Trim();

    private static string? Attr(XElement e, string name) => e.Attribute(name)?.Value.Trim();

    private static double Number(XElement? e, string name, double fallback)
    {
        if (e is null || Attr(e, name) is not { Length: > 0 } text) return fallback;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v
            : throw new FormatException($"{name}=\"{text}\" is not a number.");
    }

    internal static long ParseInteger(string text, string what)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long hex))
        {
            return hex;
        }

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
            ? v
            : throw new FormatException($"{what} \"{text}\" is not a whole number.");
    }

    /// <summary>A name DBC files can hold: letters, digits and underscores, not starting with a digit.</summary>
    internal static string Identifier(string name)
    {
        var chars = name.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        string result = new(chars);
        if (result.Length == 0) return "_";
        return char.IsAsciiDigit(result[0]) ? "_" + result : result;
    }

    private static int Line(XElement e) => ((IXmlLineInfo)e).LineNumber;
}
