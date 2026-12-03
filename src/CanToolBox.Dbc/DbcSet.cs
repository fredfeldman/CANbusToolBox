using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>
/// The DBC files in use. A frame is looked up in each file in the order they were added.
/// Safe to read from any thread while the UI changes the list.
/// </summary>
public sealed class DbcSet
{
    private volatile DbcDatabase[] _databases = [];

    public event EventHandler? Changed;

    public IReadOnlyList<DbcDatabase> Databases => _databases;

    public bool IsEmpty => _databases.Length == 0;

    public IEnumerable<DbcMessage> Messages => _databases.SelectMany(d => d.Messages);

    public void Add(DbcDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _databases = [.. _databases, database];
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts <paramref name="replacement"/> where <paramref name="old"/> was, or adds it when <paramref name="old"/> is not in the set.</summary>
    public void Replace(DbcDatabase old, DbcDatabase replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        int at = Array.IndexOf(_databases, old);
        if (at < 0)
        {
            Add(replacement);
            return;
        }

        DbcDatabase[] copy = [.. _databases];
        copy[at] = replacement;
        _databases = copy;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _databases = [];
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DbcMessage? Find(CanFrame frame)
    {
        foreach (DbcDatabase db in _databases)
        {
            if (db.Find(frame) is { } m) return m;
        }

        return null;
    }

    public DbcMessage? Find(uint id, bool extended)
    {
        foreach (DbcDatabase db in _databases)
        {
            if (db.Find(id, extended) is { } m) return m;
        }

        return null;
    }
}
