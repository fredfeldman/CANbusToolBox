using System.Globalization;

namespace CanToolBox.Diagnostics;

/// <summary>One object or sub-object in a CANopen object dictionary.</summary>
/// <param name="Access">ro, wo, rw, rwr, rww or const, as the EDS writes it.</param>
/// <param name="DefaultValue">The EDS default, with $NODEID already added when the dictionary was made for a node.</param>
public sealed record ObjectEntry(ushort Index, byte SubIndex, string Name, ushort DataType, string Access, string? DefaultValue, bool PdoMappable)
{
    public bool CanRead => Access is not "wo";
    public bool CanWrite => Access is "rw" or "wo" or "rwr" or "rww";
    public string Address => $"{Index:X4}sub{SubIndex}";
    public string TypeName => CanOpenValue.TypeName(DataType);
}

/// <summary>
/// A CANopen object dictionary read from an EDS or DCF file (CiA 306): the INI sections [1000], [1018sub1] …
/// with ParameterName, ObjectType, DataType, AccessType, DefaultValue and PDOMapping.
/// </summary>
public sealed class ObjectDictionary
{
    private readonly SortedDictionary<(ushort, byte), ObjectEntry> _entries = [];
    private readonly Dictionary<ushort, string> _objectNames = [];

    private ObjectDictionary()
    {
    }

    public string FileName { get; private init; } = string.Empty;
    public string VendorName { get; private set; } = string.Empty;
    public string ProductName { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;

    /// <summary>The node ID the $NODEID defaults were resolved for; 0 when they were left at 0.</summary>
    public int NodeId { get; private init; }

    /// <summary>Lines that could not be understood, with their line numbers.</summary>
    public IReadOnlyList<string> Problems { get; private init; } = [];

    /// <summary>Every readable or writable variable, in index order (records and arrays are listed by their sub-objects).</summary>
    public IReadOnlyCollection<ObjectEntry> Entries => _entries.Values;

    public ObjectEntry? Find(ushort index, byte subIndex) => _entries.GetValueOrDefault((index, subIndex));

    /// <summary>The name of a record or array object (the parent of its sub-objects).</summary>
    public string? ObjectName(ushort index) => _objectNames.GetValueOrDefault(index);

    /// <summary>The default TPDO mappings the EDS describes (180xh/1A0xh), with $NODEID resolved.</summary>
    public IReadOnlyList<PdoMapping> DefaultTpdoMappings(int node)
    {
        var result = new List<PdoMapping>();
        for (int pdo = 1; pdo <= 512; pdo++)
        {
            ObjectEntry? cob = Find((ushort)(0x1800 + pdo - 1), 1);
            ObjectEntry? count = Find((ushort)(0x1A00 + pdo - 1), 0);
            if (cob is null || count is null) continue;
            if (!TryNumber(cob.DefaultValue, node, out ulong cobId) || !TryNumber(count.DefaultValue, node, out ulong n)) continue;
            var entries = new List<PdoEntry>();
            for (byte i = 1; i <= n && i <= 64; i++)
            {
                if (Find((ushort)(0x1A00 + pdo - 1), i) is { } e && TryNumber(e.DefaultValue, node, out ulong raw)) entries.Add(PdoEntry.FromRaw((uint)raw));
            }

            result.Add(new PdoMapping(node, pdo, (uint)cobId, entries));
        }

        return result;
    }

    public static ObjectDictionary Load(string path, int nodeId = 0)
    {
        using var reader = new StreamReader(path);
        return Parse(reader, Path.GetFileName(path), nodeId);
    }

    public static ObjectDictionary Parse(TextReader text, string fileName = "", int nodeId = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        Dictionary<string, string>? current = null;
        int lineNumber = 0;
        for (string? line = text.ReadLine(); line is not null; line = text.ReadLine())
        {
            lineNumber++;
            string t = line.Trim();
            if (t.Length == 0 || t[0] is ';' or '#') continue;
            if (t[0] == '[')
            {
                int end = t.IndexOf(']');
                if (end < 0)
                {
                    problems.Add($"Line {lineNumber}: section name without ']'.");
                    current = null;
                    continue;
                }

                string name = t[1..end].Trim();
                if (!sections.TryGetValue(name, out current))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[name] = current;
                }

                continue;
            }

            int eq = t.IndexOf('=');
            if (eq <= 0 || current is null)
            {
                problems.Add($"Line {lineNumber}: '{t}' is not key=value inside a section.");
                continue;
            }

            current[t[..eq].Trim()] = t[(eq + 1)..].Trim();
        }

        var od = new ObjectDictionary { FileName = fileName, NodeId = nodeId, Problems = problems };
        if (sections.TryGetValue("DeviceInfo", out var info))
        {
            od.VendorName = info.GetValueOrDefault("VendorName", string.Empty);
            od.ProductName = info.GetValueOrDefault("ProductName", string.Empty);
        }

        if (sections.TryGetValue("FileInfo", out var file)) od.Description = file.GetValueOrDefault("Description", string.Empty);

        foreach ((string name, Dictionary<string, string> keys) in sections)
        {
            if (!TryParseSectionName(name, out ushort index, out byte? sub)) continue;
            string objectName = keys.GetValueOrDefault("ParameterName", $"{index:X4}");
            int objectType = TryNumber(keys.GetValueOrDefault("ObjectType"), 0, out ulong ot) ? (int)ot : 7;
            if (sub is null && objectType is 8 or 9)
            {
                od._objectNames[index] = objectName; // record or array: the variables are its sub-objects
                continue;
            }

            if (sub is null && objectType is not (7 or 0)) continue; // DEFTYPE, DEFSTRUCT, DOMAIN definitions

            ushort dataType = TryNumber(keys.GetValueOrDefault("DataType"), 0, out ulong dt) ? (ushort)dt : (ushort)0;
            string access = keys.GetValueOrDefault("AccessType", "ro").ToLowerInvariant();
            string? defaultValue = keys.GetValueOrDefault("DefaultValue");
            if (defaultValue is not null && nodeId > 0 && TryNumber(defaultValue, nodeId, out ulong resolved) && defaultValue.Contains("$NODEID", StringComparison.OrdinalIgnoreCase))
            {
                defaultValue = "0x" + resolved.ToString("X", CultureInfo.InvariantCulture);
            }

            bool pdo = keys.GetValueOrDefault("PDOMapping") is "1";
            od._entries[(index, sub ?? 0)] = new ObjectEntry(index, sub ?? 0, objectName, dataType, access, defaultValue, pdo);
        }

        return od;
    }

    /// <summary>"1018" → index 0x1018; "1018sub2" → 0x1018 sub 2. Other sections (DeviceInfo, Comments…) are not objects.</summary>
    private static bool TryParseSectionName(string name, out ushort index, out byte? sub)
    {
        sub = null;
        index = 0;
        int s = name.IndexOf("sub", StringComparison.OrdinalIgnoreCase);
        string idx = s < 0 ? name : name[..s];
        if (idx.Length != 4 || !ushort.TryParse(idx, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out index)) return false;
        if (s < 0) return true;
        if (!byte.TryParse(name.AsSpan(s + 3), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte subIndex)) return false;
        sub = subIndex;
        return true;
    }

    /// <summary>
    /// An EDS number: decimal, 0x hex, or octal with a leading 0, optionally "$NODEID+…" (or "…+$NODEID").
    /// </summary>
    public static bool TryNumber(string? text, int nodeId, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        ulong add = 0;
        int at = t.IndexOf("$NODEID", StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            add = (ulong)nodeId;
            t = (t[..at] + t[(at + 7)..]).Trim().Trim('+').Trim();
            if (t.Length == 0)
            {
                value = add;
                return true;
            }
        }

        bool ok;
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            ok = ulong.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
        else if (t.Length > 1 && t[0] == '0' && t.All(c => c is >= '0' and <= '7'))
        {
            value = 0;
            foreach (char c in t) value = value * 8 + (ulong)(c - '0');
            ok = true;
        }
        else if (t.StartsWith('-'))
        {
            ok = long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed);
            value = (ulong)signed;
        }
        else
        {
            ok = ulong.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        value += add;
        return ok;
    }
}
