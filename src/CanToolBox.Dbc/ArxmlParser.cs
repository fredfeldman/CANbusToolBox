using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace CanToolBox.Dbc;

/// <summary>
/// Reads the CAN part of an AUTOSAR 4 system description (ARXML): every CAN cluster's frame triggerings with their
/// frames, I-PDUs (plain, network management, multiplexed and secured) and I-signals, scaled by their compu methods
/// (identical, linear, text table and their mixes) with units, base types, initial values, cycle times, comments, and
/// the sending and receiving ECUs. Start positions are AUTOSAR's: the least significant bit, in DBC bit numbering.
/// Container PDUs, end-to-end protection and LIN/FlexRay/Ethernet clusters are not read.
/// </summary>
public static class ArxmlParser
{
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
        if (root.Name.LocalName != "AUTOSAR") throw new FormatException($"This is not an ARXML file: its root is <{root.Name.LocalName}>, not <AUTOSAR>.");
        string ns = root.Name.NamespaceName;
        if (ns.Contains("/3.", StringComparison.Ordinal) || ns.Contains("/2.", StringComparison.Ordinal))
        {
            throw new FormatException($"This is an AUTOSAR 3 (or older) file ({ns}); only AUTOSAR 4 system descriptions are read.");
        }

        return new Reader(root, fileName).Run();
    }

    /// <summary>A compu method reduced to what a DBC signal holds.</summary>
    private sealed record Scaling(double Factor, double Offset, double? RawMin, double? RawMax, Dictionary<long, string> Texts, string Unit);

    private sealed class Reader
    {
        private readonly XNamespace _ns;
        private readonly XElement _root;
        private readonly Dictionary<string, XElement> _byPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Ecu, bool Out)> _ports = new(StringComparer.Ordinal);
        private readonly HashSet<string> _unresolved = new(StringComparer.Ordinal);
        private readonly ImportBuilder _b;

        public Reader(XElement root, string? fileName)
        {
            _root = root;
            _ns = root.Name.Namespace;
            _b = new ImportBuilder(DatabaseFormat.Arxml, fileName);
            Index(root, string.Empty);
        }

        private List<string> Warnings => _b.Warnings;

        public DbcDatabase Run()
        {
            foreach (XElement ecu in Descendants(_root, "ECU-INSTANCE"))
            {
                string name = Name(ecu);
                _b.AddNode(KcdParser.Identifier(name), Desc(ecu));
                foreach (XElement port in Descendants(ecu, "FRAME-PORT"))
                {
                    if (PathOf(port) is { } path) _ports[path] = (KcdParser.Identifier(name), Text(port, "COMMUNICATION-DIRECTION") == "OUT");
                }
            }

            var clusters = Descendants(_root, "CAN-CLUSTER").ToList();
            var seen = new HashSet<(XElement Frame, uint Id)>();
            foreach (XElement cluster in clusters)
            {
                if (Descendants(cluster, "BAUDRATE").FirstOrDefault() is { } rate && double.TryParse(rate.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bps))
                {
                    _b.Database.MutableAttributes.TryAdd("Baudrate", bps);
                }

                if (Descendants(cluster, "CAN-FD-BAUDRATE").FirstOrDefault() is { } fdRate && double.TryParse(fdRate.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fdBps))
                {
                    _b.Database.MutableAttributes.TryAdd("BaudrateCANFD", fdBps);
                }

                foreach (XElement triggering in Descendants(cluster, "CAN-FRAME-TRIGGERING"))
                {
                    try
                    {
                        ReadTriggering(triggering, seen);
                    }
                    catch (FormatException ex)
                    {
                        Warnings.Add($"Line {Line(triggering)}: frame triggering {Name(triggering)}: {ex.Message} Left out.");
                    }
                }
            }

            if (clusters.Count == 0) Warnings.Add("The file has no CAN cluster; LIN, FlexRay and Ethernet clusters are not read.");
            if (clusters.Count > 0) _b.SetText(_b.Database, "BusName", DbcObjectType.Network, string.Join(", ", clusters.Select(Name)));
            foreach (string path in _unresolved.Take(20)) Warnings.Add($"{path} is referred to but not in this file.");
            if (_unresolved.Count > 20) Warnings.Add($"… and {_unresolved.Count - 20} more references not in this file.");
            return _b.Build();
        }

        private void ReadTriggering(XElement triggering, HashSet<(XElement Frame, uint Id)> seen)
        {
            string idText = Text(triggering, "IDENTIFIER") ?? throw new FormatException("it has no IDENTIFIER.");
            uint id = (uint)Integer(idText, "IDENTIFIER");
            if (id > 0x1FFF_FFFF) throw new FormatException($"ID 0x{id:X} is more than 29 bits.");
            XElement frame = Ref(triggering, "FRAME-REF") ?? throw new FormatException("its frame is not in this file.");
            if (!seen.Add((frame, id))) return; // the same frame on another channel of the same cluster

            bool extended = Text(triggering, "CAN-ADDRESSING-MODE") == "EXTENDED" || id > 0x7FF;
            bool fd = Text(triggering, "CAN-FRAME-TX-BEHAVIOR") == "CAN-FD" || Text(triggering, "CAN-FRAME-RX-BEHAVIOR") == "CAN-FD";
            int size = (int)Integer(Text(frame, "FRAME-LENGTH") ?? "8", "FRAME-LENGTH");
            if (size is < 0 or > 64) throw new FormatException($"a length of {size} bytes is more than CAN FD holds.");

            var senders = new List<string>();
            var receivers = new List<string>();
            foreach (XElement portRef in Descendants(triggering, "FRAME-PORT-REF"))
            {
                if (!_ports.TryGetValue(portRef.Value.Trim(), out (string Ecu, bool Out) port)) continue;
                List<string> list = port.Out ? senders : receivers;
                if (!list.Contains(port.Ecu)) list.Add(port.Ecu);
            }

            var message = new DbcMessage
            {
                Id = id,
                IsExtended = extended,
                Name = _b.UniqueName(KcdParser.Identifier(Name(frame)), id),
                Size = size,
                Transmitter = senders.FirstOrDefault() ?? string.Empty,
            };
            if (senders.Count > 1) message.Senders = senders.Skip(1).ToList();
            message.Comment = Desc(frame);

            double? cycle = null;
            foreach (XElement mapping in Descendants(frame, "PDU-TO-FRAME-MAPPING"))
            {
                XElement? pdu = Ref(mapping, "PDU-REF");
                if (pdu is null) continue;
                int offset = (int)Integer(Text(mapping, "START-POSITION") ?? "0", "START-POSITION");
                if (message.Comment.Length == 0) message.Comment = Desc(pdu);
                ReadPdu(pdu, offset, message, receivers, ref cycle, depth: 0);
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (DbcSignal s in message.Signals.ToList())
            {
                if (names.Add(s.Name)) continue;
                string name = s.Name;
                for (int i = 2; !names.Add(name); i++) name = string.Create(CultureInfo.InvariantCulture, $"{s.Name}_{i}");
                int at = message.RemoveSignal(s);
                DbcSignal renamed = ImportBuilder.Renamed(s, name);
                message.InsertSignal(at, renamed);
                foreach (DbcSignal other in message.Signals.Where(o => o.MultiplexorSignal == s)) other.MultiplexorSignal = renamed;
            }

            _b.SetFrameFormat(message, fd);
            if (cycle is double ms) _b.SetCycleTime(message, ms);
            foreach (DbcSignal s in message.Signals.Where(s => !s.Fits(size)))
            {
                Warnings.Add($"{message.Name}.{s.Name} runs past the frame's {size} bytes.");
            }

            _b.TryAdd(message);
        }

        private void ReadPdu(XElement pdu, int offset, DbcMessage message, List<string> receivers, ref double? cycle, int depth, DbcSignal? mux = null, long? muxValue = null)
        {
            if (depth > 4) return;
            if (cycle is null && Descendants(pdu, "CYCLIC-TIMING").FirstOrDefault() is { } cyclic
                && Descendants(cyclic, "VALUE").FirstOrDefault() is { } period
                && double.TryParse(period.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0)
            {
                cycle = seconds * 1000;
            }

            switch (pdu.Name.LocalName)
            {
                case "MULTIPLEXED-I-PDU":
                    ReadMultiplexed(pdu, offset, message, receivers, ref cycle, depth);
                    return;
                case "SECURED-I-PDU":
                    // The payload, through its PDU triggering; the freshness value and MAC after it are not decoded.
                    XElement? payload = Ref(pdu, "PAYLOAD-REF");
                    XElement? inner = payload is null ? null : Ref(payload, "I-PDU-REF");
                    if (inner is not null) ReadPdu(inner, offset, message, receivers, ref cycle, depth + 1, mux, muxValue);
                    return;
                case "CONTAINER-I-PDU":
                    Warnings.Add($"{message.Name}: container PDU {Name(pdu)} is not decoded.");
                    return;
            }

            foreach (XElement mapping in Descendants(pdu, "I-SIGNAL-TO-I-PDU-MAPPING"))
            {
                if (Child(mapping, "I-SIGNAL-REF") is null) continue; // signal groups: their signals have mappings of their own
                try
                {
                    if (ReadSignal(mapping, offset, receivers, mux, muxValue) is { } signal) message.AddSignal(signal);
                }
                catch (FormatException ex)
                {
                    Warnings.Add($"Line {Line(mapping)}: {message.Name}.{Name(mapping)}: {ex.Message} Left out.");
                }
            }
        }

        private void ReadMultiplexed(XElement pdu, int offset, DbcMessage message, List<string> receivers, ref double? cycle, int depth)
        {
            int start = (int)Integer(Text(pdu, "SELECTOR-FIELD-START-POSITION") ?? throw new FormatException("a multiplexed PDU without SELECTOR-FIELD-START-POSITION."), "SELECTOR-FIELD-START-POSITION");
            int length = (int)Integer(Text(pdu, "SELECTOR-FIELD-LENGTH") ?? throw new FormatException("a multiplexed PDU without SELECTOR-FIELD-LENGTH."), "SELECTOR-FIELD-LENGTH");
            bool big = Text(pdu, "SELECTOR-FIELD-BYTE-ORDER") == "MOST-SIGNIFICANT-BYTE-FIRST";
            var selector = new DbcSignal
            {
                Name = KcdParser.Identifier(Name(pdu) + "_Selector"),
                StartBit = Start(start + offset, length, big),
                Length = length,
                ByteOrder = big ? SignalByteOrder.BigEndian : SignalByteOrder.LittleEndian,
                Maximum = Math.Pow(2, length) - 1,
                Receivers = receivers,
                IsMultiplexor = true,
            };
            message.AddSignal(selector);

            foreach (XElement part in Descendants(pdu, "STATIC-PART"))
            {
                if (Ref(part, "I-PDU-REF") is { } inner) ReadPdu(inner, offset, message, receivers, ref cycle, depth + 1);
            }

            foreach (XElement alternative in Descendants(pdu, "DYNAMIC-PART-ALTERNATIVE"))
            {
                if (Ref(alternative, "I-PDU-REF") is not { } inner) continue;
                long code = Integer(Text(alternative, "SELECTOR-FIELD-CODE") ?? "0", "SELECTOR-FIELD-CODE");
                ReadPdu(inner, offset, message, receivers, ref cycle, depth + 1, selector, code);
            }

            ImportBuilder.MergeRepeatedMuxSignals(message);
        }

        private DbcSignal? ReadSignal(XElement mapping, int offset, List<string> receivers, DbcSignal? mux, long? muxValue)
        {
            XElement iSignal = Ref(mapping, "I-SIGNAL-REF") ?? throw new FormatException("its I-signal is not in this file.");
            int length = (int)Integer(Text(iSignal, "LENGTH") ?? throw new FormatException("the I-signal has no LENGTH."), "LENGTH");
            if (length == 0) return null;
            if (length is < 1 or > 64) throw new FormatException($"{length} bits is more than this tool decodes.");
            int position = (int)Integer(Text(mapping, "START-POSITION") ?? throw new FormatException("it has no START-POSITION."), "START-POSITION");
            bool big = Text(mapping, "PACKING-BYTE-ORDER") == "MOST-SIGNIFICANT-BYTE-FIRST";

            XElement? system = Ref(iSignal, "SYSTEM-SIGNAL-REF");
            XElement? network = Child(iSignal, "NETWORK-REPRESENTATION-PROPS");
            XElement? physical = system is null ? null : Child(system, "PHYSICAL-PROPS");
            XElement? compu = (network is null ? null : RefIn(network, "COMPU-METHOD-REF")) ?? (physical is null ? null : RefIn(physical, "COMPU-METHOD-REF"));
            XElement? baseType = network is null ? null : RefIn(network, "BASE-TYPE-REF");
            XElement? unitElement = (network is null ? null : RefIn(network, "UNIT-REF")) ?? (physical is null ? null : RefIn(physical, "UNIT-REF"));
            Scaling scaling = compu is null ? new Scaling(1, 0, null, null, [], string.Empty) : ReadCompu(compu);
            string unit = scaling.Unit.Length > 0 ? scaling.Unit : unitElement is null ? string.Empty : UnitName(unitElement);

            string encoding = baseType is null ? string.Empty : Text(baseType, "BASE-TYPE-ENCODING") ?? string.Empty;
            SignalValueType valueType = encoding == "IEEE754" && length == 32 ? SignalValueType.Float32
                : encoding == "IEEE754" && length == 64 ? SignalValueType.Float64
                : SignalValueType.Integer;
            bool signed = encoding is "2C" or "1C" or "SM" || (encoding.Length == 0 && scaling.RawMin < 0);
            (double lo, double hi) = ImportBuilder.RawRange(length, signed, scaling.Factor, scaling.Offset, valueType);
            if (scaling.RawMin is double rawMin && scaling.RawMax is double rawMax && valueType == SignalValueType.Integer)
            {
                double a = (rawMin * scaling.Factor) + scaling.Offset;
                double c = (rawMax * scaling.Factor) + scaling.Offset;
                (lo, hi) = (Math.Min(a, c), Math.Max(a, c));
            }

            var signal = new DbcSignal
            {
                Name = KcdParser.Identifier(Name(iSignal)),
                StartBit = Start(position + offset, length, big),
                Length = length,
                ByteOrder = big ? SignalByteOrder.BigEndian : SignalByteOrder.LittleEndian,
                IsSigned = signed,
                Factor = scaling.Factor,
                Offset = scaling.Offset,
                Minimum = lo,
                Maximum = hi,
                Unit = unit,
                Receivers = receivers,
                MultiplexValue = muxValue,
            };
            signal.ValueType = valueType;
            signal.MultiplexorSignal = mux;
            signal.ValueDescriptions = scaling.Texts;
            signal.Comment = system is not null && Desc(system) is { Length: > 0 } d ? d : Desc(iSignal);
            if (Child(iSignal, "INIT-VALUE") is { } init && Descendants(init, "VALUE").FirstOrDefault() is { } value
                && double.TryParse(value.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double raw) && raw == Math.Floor(raw))
            {
                _b.SetInitialRaw(signal, raw < 0 ? (ulong)(long)raw : (ulong)raw);
            }

            return signal;
        }

        private static int Start(int position, int length, bool big)
        {
            if (!big) return position;
            return ImportBuilder.MotorolaStartFromLsb(position, length) ?? throw new FormatException("a big-endian signal that runs off the start of the frame.");
        }

        private Scaling ReadCompu(XElement compu)
        {
            string category = Text(compu, "CATEGORY") ?? string.Empty;
            string unit = RefIn(compu, "UNIT-REF") is { } u ? UnitName(u) : string.Empty;
            XElement? toPhys = Child(compu, "COMPU-INTERNAL-TO-PHYS");
            var texts = new Dictionary<long, string>();
            (double Factor, double Offset, double? Lo, double? Hi, double Width)? best = null;
            int linear = 0;
            foreach (XElement scale in toPhys is null ? Enumerable.Empty<XElement>() : Descendants(toPhys, "COMPU-SCALE"))
            {
                double? lower = Limit(Child(scale, "LOWER-LIMIT"));
                double? upper = Limit(Child(scale, "UPPER-LIMIT"));
                if (Child(scale, "COMPU-CONST") is { } constant && Descendants(constant, "VT").FirstOrDefault() is { } vt)
                {
                    if (lower is double l && upper is double h2 && h2 >= l && h2 - l < 256 && l == Math.Floor(l))
                    {
                        for (double x = l; x <= h2; x++) texts.TryAdd((long)x, vt.Value.Trim());
                    }
                    else if (lower is double only && only == Math.Floor(only))
                    {
                        texts.TryAdd((long)only, vt.Value.Trim());
                    }

                    continue;
                }

                if (Child(scale, "COMPU-RATIONAL-COEFFS") is not { } coeffs) continue;
                List<double> num = Numbers(Child(coeffs, "COMPU-NUMERATOR"));
                List<double> den = Numbers(Child(coeffs, "COMPU-DENOMINATOR"));
                if (num.Count == 0) continue;
                double d0 = den.Count > 0 && den[0] != 0 ? den[0] : 1;
                double factor = num.Count > 1 ? num[1] / d0 : 0;
                double offset = num[0] / d0;
                double width = lower is double a && upper is double c ? c - a : double.MaxValue;
                linear++;
                if (best is null || width > best.Value.Width) best = (factor, offset, lower, upper, width);
            }

            if (linear > 1) Warnings.Add($"Compu method {Name(compu)} has {linear} linear ranges; the widest is used.");
            if (best is { } b)
            {
                return new Scaling(b.Factor == 0 ? 1 : b.Factor, b.Offset, b.Lo, b.Hi, texts, unit);
            }

            if (category is not ("IDENTICAL" or "TEXTTABLE" or "BITFIELD_TEXTTABLE" or "") && texts.Count == 0)
            {
                Warnings.Add($"Compu method {Name(compu)} ({category}) is read as identical.");
            }

            return new Scaling(1, 0, null, null, texts, unit);
        }

        private static double? Limit(XElement? e)
        {
            if (e is null) return null;
            string t = e.Value.Trim();
            if (t.Length == 0 || t.Contains("INF", StringComparison.OrdinalIgnoreCase)) return null;
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(t.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long hex))
            {
                return hex;
            }

            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }

        private List<double> Numbers(XElement? e)
        {
            var result = new List<double>();
            if (e is null) return result;
            foreach (XElement v in e.Elements(_ns + "V"))
            {
                if (double.TryParse(v.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) result.Add(d);
            }

            return result;
        }

        private string UnitName(XElement unit) => Text(unit, "DISPLAY-NAME") is { Length: > 0 } display ? display : Name(unit);

        /// <summary>Follows a reference that is a direct child of <paramref name="e"/>.</summary>
        private XElement? Ref(XElement e, string name) => Child(e, name) is { } r ? Resolve(r) : null;

        /// <summary>Follows the first reference of that name anywhere inside <paramref name="e"/>.</summary>
        private XElement? RefIn(XElement e, string name) => Descendants(e, name).FirstOrDefault() is { } r ? Resolve(r) : null;

        private XElement? Resolve(XElement reference)
        {
            string path = reference.Value.Trim();
            if (_byPath.TryGetValue(path, out XElement? target)) return target;
            _unresolved.Add(path);
            return null;
        }

        private void Index(XElement e, string parent)
        {
            string path = parent;
            if (e.Element(_ns + "SHORT-NAME") is { } shortName)
            {
                path = parent + "/" + shortName.Value.Trim();
                _byPath.TryAdd(path, e);
                e.AddAnnotation(new ArPath(path));
            }

            foreach (XElement child in e.Elements()) Index(child, path);
        }

        private static string? PathOf(XElement e) => e.Annotation<ArPath>()?.Path;

        private XElement? Child(XElement e, string name) => e.Element(_ns + name);

        private IEnumerable<XElement> Descendants(XElement e, string name) => e.Descendants(_ns + name);

        private string? Text(XElement e, string name) => Child(e, name)?.Value.Trim();

        private string Name(XElement e) => Text(e, "SHORT-NAME") ?? "?";

        /// <summary>The first paragraph of the element's description.</summary>
        private string Desc(XElement e) => Child(e, "DESC") is { } desc ? desc.Elements(_ns + "L-2").FirstOrDefault()?.Value.Trim() ?? string.Empty : string.Empty;

        private static long Integer(string text, string what) => KcdParser.ParseInteger(text.Trim(), what);

        private static int Line(XElement e) => ((IXmlLineInfo)e).LineNumber;

        private sealed record ArPath(string Path);
    }
}
