using System.Globalization;
using System.Text;

namespace CanToolBox.Dbc;

/// <summary>
/// Writes a <see cref="DbcDatabase"/> as a Vector DBC file: nodes, value tables, messages and signals,
/// senders, comments, attribute definitions, defaults and values, value descriptions, float signals and
/// extended multiplexing. Everything <see cref="DbcParser"/> reads is written back, so a file read and
/// written again decodes the same. What the parser skips (environment variables, signal groups, signal
/// types) is not kept.
/// </summary>
public static class DbcWriter
{
    private const string NoNode = "Vector__XXX";

    /// <summary>
    /// Saves to <paramref name="path"/> as Windows-1252 (Latin-1), as DBC tools expect, or as UTF-8 when
    /// a text needs characters Latin-1 lacks.
    /// </summary>
    public static void Save(DbcDatabase database, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        File.WriteAllBytes(path, ToBytes(database));
    }

    /// <summary>The file's bytes: Latin-1 when every character fits, UTF-8 otherwise.</summary>
    public static byte[] ToBytes(DbcDatabase database)
    {
        string text = ToText(database);
        return text.All(c => c <= 0xFF) ? Encoding.Latin1.GetBytes(text) : new UTF8Encoding(false).GetBytes(text);
    }

    public static string ToText(DbcDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (database.IsLin) throw new NotSupportedException("An LDF file cannot be written as a DBC file.");
        var w = new StringBuilder();
        Write(database, w);
        return w.ToString();
    }

    private static void Write(DbcDatabase db, StringBuilder w)
    {
        w.Append("VERSION ").Append(Quote(db.Version)).Append("\r\n\r\n\r\n");
        w.Append("NS_ :\r\n");
        foreach (string keyword in (string[])
            ["NS_DESC_", "CM_", "BA_DEF_", "BA_", "VAL_", "CAT_DEF_", "CAT_", "FILTER", "BA_DEF_DEF_", "EV_DATA_", "ENVVAR_DATA_", "SGTYPE_",
             "SGTYPE_VAL_", "BA_DEF_SGTYPE_", "BA_SGTYPE_", "SIG_TYPE_REF_", "VAL_TABLE_", "SIG_GROUP_", "SIG_VALTYPE_", "SIGTYPE_VALTYPE_",
             "BO_TX_BU_", "BA_DEF_REL_", "BA_REL_", "BA_DEF_DEF_REL_", "BU_SG_REL_", "BU_EV_REL_", "BU_BO_REL_", "SG_MUL_VAL_"])
        {
            w.Append('\t').Append(keyword).Append("\r\n");
        }

        w.Append("\r\nBS_:\r\n\r\n");
        w.Append("BU_:");
        foreach (DbcNode n in db.Nodes) w.Append(' ').Append(n.Name);
        w.Append("\r\n");

        foreach ((string name, IReadOnlyDictionary<long, string> values) in db.ValueTables)
        {
            w.Append("VAL_TABLE_ ").Append(name);
            AppendValues(w, values);
            w.Append(" ;\r\n");
        }

        w.Append("\r\n");
        foreach (DbcMessage m in db.Messages)
        {
            w.Append("\r\nBO_ ").Append(Id(m)).Append(' ').Append(m.Name).Append(": ")
                .Append(m.Size.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Node(m.Transmitter)).Append("\r\n");
            foreach (DbcSignal s in m.Signals) AppendSignal(w, s);
        }

        w.Append("\r\n\r\n");
        foreach (DbcMessage m in db.Messages.Where(m => m.Senders.Count > 0))
        {
            w.Append("BO_TX_BU_ ").Append(Id(m)).Append(" : ").Append(string.Join(",", m.Senders)).Append(";\r\n");
        }

        // Comments.
        if (db.Comment.Length > 0) w.Append("CM_ ").Append(Quote(db.Comment)).Append(";\r\n");
        foreach (DbcNode n in db.Nodes.Where(n => n.Comment.Length > 0))
        {
            w.Append("CM_ BU_ ").Append(n.Name).Append(' ').Append(Quote(n.Comment)).Append(";\r\n");
        }

        foreach (DbcMessage m in db.Messages)
        {
            if (m.Comment.Length > 0) w.Append("CM_ BO_ ").Append(Id(m)).Append(' ').Append(Quote(m.Comment)).Append(";\r\n");
            foreach (DbcSignal s in m.Signals.Where(s => s.Comment.Length > 0))
            {
                w.Append("CM_ SG_ ").Append(Id(m)).Append(' ').Append(s.Name).Append(' ').Append(Quote(s.Comment)).Append(";\r\n");
            }
        }

        // Attribute definitions and their defaults.
        var defs = db.AttributeDefinitions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (DbcAttributeDefinition d in db.AttributeDefinitions) AppendDefinition(w, d);
        foreach (DbcAttributeDefinition d in db.AttributeDefinitions.Where(d => d.Default is not null))
        {
            w.Append("BA_DEF_DEF_  ").Append(Quote(d.Name)).Append(' ').Append(DefaultValue(d)).Append(";\r\n");
        }

        // Attribute values that differ from the default: the parser fills defaults in, so writing them all would only add noise.
        AppendValues(w, db, string.Empty, defs);
        foreach (DbcNode n in db.Nodes) AppendValues(w, n, "BU_ " + n.Name + " ", defs);
        foreach (DbcMessage m in db.Messages)
        {
            AppendValues(w, m, "BO_ " + Id(m) + " ", defs);
            foreach (DbcSignal s in m.Signals) AppendValues(w, s, "SG_ " + Id(m) + " " + s.Name + " ", defs);
        }

        // Value descriptions.
        foreach (DbcMessage m in db.Messages)
        {
            foreach (DbcSignal s in m.Signals.Where(s => s.ValueDescriptions.Count > 0))
            {
                w.Append("VAL_ ").Append(Id(m)).Append(' ').Append(s.Name);
                AppendValues(w, s.ValueDescriptions);
                w.Append(" ;\r\n");
            }
        }

        // Float signals.
        foreach (DbcMessage m in db.Messages)
        {
            foreach (DbcSignal s in m.Signals.Where(s => s.ValueType != SignalValueType.Integer))
            {
                w.Append("SIG_VALTYPE_ ").Append(Id(m)).Append(' ').Append(s.Name).Append(" : ")
                    .Append(s.ValueType == SignalValueType.Float32 ? '1' : '2').Append(";\r\n");
            }
        }

        // Extended multiplexing: a multiplexed signal switched by a multiplexor other than the message's main one, or by ranges.
        foreach (DbcMessage m in db.Messages)
        {
            DbcSignal? main = MainMultiplexor(m);
            foreach (DbcSignal s in m.Signals.Where(s => s.MultiplexorSignal is not null && (s.MultiplexRanges.Count > 0 || s.MultiplexorSignal != main)))
            {
                IEnumerable<(long Low, long High)> ranges = s.MultiplexRanges.Count > 0 ? s.MultiplexRanges : [(s.MultiplexValue ?? 0, s.MultiplexValue ?? 0)];
                w.Append("SG_MUL_VAL_ ").Append(Id(m)).Append(' ').Append(s.Name).Append(' ').Append(s.MultiplexorSignal!.Name).Append(' ')
                    .Append(string.Join(", ", ranges.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Low}-{r.High}")))).Append(";\r\n");
            }
        }
    }

    /// <summary>The multiplexor a plain <c>mN</c> signal is switched by: the one marked <c>M</c> without a value of its own.</summary>
    internal static DbcSignal? MainMultiplexor(DbcMessage m) => m.Signals.FirstOrDefault(s => s.IsMultiplexor && s.MultiplexValue is null);

    private static void AppendSignal(StringBuilder w, DbcSignal s)
    {
        w.Append(" SG_ ").Append(s.Name);
        string mux = (s.MultiplexValue, s.IsMultiplexor) switch
        {
            (long v, true) => string.Create(CultureInfo.InvariantCulture, $"m{v}M"),
            (long v, false) => string.Create(CultureInfo.InvariantCulture, $"m{v}"),
            (null, true) => "M",
            _ => string.Empty,
        };
        if (mux.Length > 0) w.Append(' ').Append(mux);
        w.Append(" : ")
            .Append(s.StartBit.ToString(CultureInfo.InvariantCulture)).Append('|').Append(s.Length.ToString(CultureInfo.InvariantCulture))
            .Append('@').Append(s.ByteOrder == SignalByteOrder.LittleEndian ? '1' : '0').Append(s.IsSigned ? '-' : '+')
            .Append(" (").Append(Number(s.Factor)).Append(',').Append(Number(s.Offset)).Append(") [")
            .Append(Number(s.Minimum)).Append('|').Append(Number(s.Maximum)).Append("] ")
            .Append(Quote(s.Unit)).Append(' ')
            .Append(s.Receivers.Count == 0 ? NoNode : string.Join(",", s.Receivers)).Append("\r\n");
    }

    private static void AppendDefinition(StringBuilder w, DbcAttributeDefinition d)
    {
        w.Append("BA_DEF_ ");
        string? scope = d.ObjectType switch
        {
            DbcObjectType.Node => "BU_",
            DbcObjectType.Message => "BO_",
            DbcObjectType.Signal => "SG_",
            DbcObjectType.EnvironmentVariable => "EV_",
            _ => null,
        };
        if (scope is not null) w.Append(scope).Append(' ');
        else w.Append(' ');
        w.Append(' ').Append(Quote(d.Name)).Append(' ');
        switch (d.Type)
        {
            case DbcAttributeType.Integer:
                w.Append("INT ").Append(Number(d.Minimum)).Append(' ').Append(Number(d.Maximum));
                break;
            case DbcAttributeType.Hex:
                w.Append("HEX ").Append(Number(d.Minimum)).Append(' ').Append(Number(d.Maximum));
                break;
            case DbcAttributeType.Float:
                w.Append("FLOAT ").Append(Number(d.Minimum)).Append(' ').Append(Number(d.Maximum));
                break;
            case DbcAttributeType.String:
                w.Append("STRING ");
                break;
            default:
                w.Append("ENUM  ").Append(string.Join(",", d.EnumValues.Select(Quote)));
                break;
        }

        w.Append(";\r\n");
    }

    private static string DefaultValue(DbcAttributeDefinition d) => d.Type switch
    {
        DbcAttributeType.Enum or DbcAttributeType.String => Quote(Convert.ToString(d.Default, CultureInfo.InvariantCulture) ?? string.Empty),
        _ => d.Default is double v ? Number(v) : Quote(Convert.ToString(d.Default, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static void AppendValues(StringBuilder w, DbcObject target, string where, Dictionary<string, DbcAttributeDefinition> defs)
    {
        foreach ((string name, object value) in target.Attributes)
        {
            defs.TryGetValue(name, out DbcAttributeDefinition? def);
            if (def?.Default is { } d && Equals(d, value)) continue;
            w.Append("BA_ ").Append(Quote(name)).Append(' ').Append(where).Append(AttributeValue(def, value)).Append(";\r\n");
        }
    }

    private static string AttributeValue(DbcAttributeDefinition? def, object value)
    {
        if (def?.Type == DbcAttributeType.Enum)
        {
            // Enumerations are written by index, as Vector tools do; a text not in the list stays a text.
            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            int index = def.EnumValues.ToList().IndexOf(text);
            return index >= 0 ? index.ToString(CultureInfo.InvariantCulture) : Quote(text);
        }

        if (def?.Type == DbcAttributeType.String) return Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        return value is double v ? Number(v) : Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static void AppendValues(StringBuilder w, IReadOnlyDictionary<long, string> values)
    {
        // Highest first, as Vector tools write them.
        foreach ((long raw, string text) in values.OrderByDescending(kv => kv.Key))
        {
            w.Append(' ').Append(raw.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Quote(text));
        }
    }

    private static string Id(DbcMessage m) => m.DbcId.ToString(CultureInfo.InvariantCulture);

    private static string Node(string name) => name.Length == 0 ? NoNode : name;

    /// <summary>The shortest text that reads back as the same double.</summary>
    internal static string Number(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
