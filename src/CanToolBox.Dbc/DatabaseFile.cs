using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CanToolBox.Dbc;

/// <summary>The kinds of signal database this tool reads.</summary>
public enum DatabaseFormat
{
    /// <summary>Vector CAN database.</summary>
    Dbc,

    /// <summary>LIN description file.</summary>
    Ldf,

    /// <summary>Kayak CAN definition (XML).</summary>
    Kcd,

    /// <summary>PEAK PCAN Symbol Editor file.</summary>
    Sym,

    /// <summary>AUTOSAR system description (XML): the CAN clusters in it.</summary>
    Arxml,

    /// <summary>The common J1939 parameter groups built into this tool (<see cref="J1939Database"/>).</summary>
    BuiltInJ1939,
}

/// <summary>
/// Opens any signal database by its extension, or by its content when the extension says nothing
/// (<c>.xml</c>, <c>.txt</c>): DBC, LDF, KCD, SYM and ARXML all become a <see cref="DbcDatabase"/>.
/// </summary>
public static class DatabaseFile
{
    /// <summary>For an open-file dialog: every format first, then each one.</summary>
    public const string DialogFilter =
        "Signal databases (*.dbc;*.ldf;*.arxml;*.kcd;*.sym)|*.dbc;*.ldf;*.arxml;*.kcd;*.sym"
        + "|DBC files (*.dbc)|*.dbc"
        + "|LIN description files (*.ldf)|*.ldf"
        + "|AUTOSAR system descriptions (*.arxml)|*.arxml"
        + "|Kayak CAN definitions (*.kcd)|*.kcd"
        + "|PCAN symbol files (*.sym)|*.sym"
        + "|All files (*.*)|*.*";

    /// <summary>The format of a file, from its extension or else from its first bytes.</summary>
    public static DatabaseFormat FormatOf(string path, ReadOnlySpan<byte> start = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".dbc": return DatabaseFormat.Dbc;
            case ".ldf": return DatabaseFormat.Ldf;
            case ".kcd": return DatabaseFormat.Kcd;
            case ".sym": return DatabaseFormat.Sym;
            case ".arxml": return DatabaseFormat.Arxml;
        }

        return Sniff(start);
    }

    /// <summary>Guesses the format from the start of a file; DBC when nothing else fits.</summary>
    public static DatabaseFormat Sniff(ReadOnlySpan<byte> start)
    {
        string head = Encoding.UTF8.GetString(start[..Math.Min(start.Length, 4096)]);
        if (head.Contains("<NetworkDefinition", StringComparison.Ordinal)) return DatabaseFormat.Kcd;
        if (head.Contains("<AUTOSAR", StringComparison.Ordinal)) return DatabaseFormat.Arxml;
        if (head.Contains("LIN_description_file", StringComparison.Ordinal)) return DatabaseFormat.Ldf;
        if (head.Contains("FormatVersion=", StringComparison.Ordinal)) return DatabaseFormat.Sym;
        return DatabaseFormat.Dbc;
    }

    /// <summary>Reads a database of any supported format; "j1939" (when no such file exists) is the built-in J1939 list.</summary>
    /// <exception cref="FormatException">The file is not a database this tool can read.</exception>
    public static DbcDatabase Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (J1939Database.IsName(path) && !File.Exists(path)) return J1939Database.Create();
        byte[] bytes = File.ReadAllBytes(path);
        return Parse(bytes, FormatOf(path, bytes), path);
    }

    /// <summary>Reads a database from its bytes, in the given format.</summary>
    public static DbcDatabase Parse(byte[] bytes, DatabaseFormat format, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string? fileName = path is null ? null : Path.GetFileName(path);
        return format switch
        {
            DatabaseFormat.Ldf => LdfParser.Parse(DbcParser.ReadText(bytes), path),
            DatabaseFormat.Kcd => KcdParser.Parse(ReadXml(bytes), fileName),
            DatabaseFormat.Sym => SymParser.Parse(DbcParser.ReadText(bytes), fileName),
            DatabaseFormat.Arxml => ArxmlParser.Parse(ReadXml(bytes), fileName),
            _ => DbcParser.Parse(DbcParser.ReadText(bytes), fileName),
        };
    }

    /// <summary>Whether the format can be written back as it is (only DBC); the others are saved as DBC under a new name.</summary>
    public static bool IsSavedAsIs(DbcDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Format == DatabaseFormat.Dbc;
    }

    /// <summary>Parses XML without DTDs or outside references.</summary>
    internal static XDocument ReadXml(byte[] bytes)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, settings);
            return XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"The XML is broken: {ex.Message}", ex);
        }
    }
}
