using System.Globalization;
using System.Text.RegularExpressions;

namespace CanToolBox.Dbc;

/// <summary>What a message should look like after an edit.</summary>
public sealed record MessageSpec(uint Id, bool IsExtended, string Name, int Size)
{
    public string Transmitter { get; init; } = string.Empty;

    public string Comment { get; init; } = string.Empty;

    /// <summary>The cycle time (<c>GenMsgCycleTime</c>), or null for none.</summary>
    public double? CycleTimeMs { get; init; }

    public static MessageSpec From(DbcMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new MessageSpec(message.Id, message.IsExtended, message.Name, message.Size)
        {
            Transmitter = message.Transmitter == "Vector__XXX" ? string.Empty : message.Transmitter,
            Comment = message.Comment,
            CycleTimeMs = message.CycleTimeMs,
        };
    }
}

/// <summary>How a signal takes part in multiplexing.</summary>
public enum MultiplexRole
{
    /// <summary>Always present.</summary>
    None,

    /// <summary>The message's multiplexor (<c>M</c>): its value selects the multiplexed signals.</summary>
    Multiplexor,

    /// <summary>Present only when the multiplexor has <see cref="SignalSpec.MultiplexValue"/> (<c>mN</c>).</summary>
    Multiplexed,
}

/// <summary>What a signal should look like after an edit.</summary>
public sealed record SignalSpec(string Name, int StartBit, int Length)
{
    public SignalByteOrder ByteOrder { get; init; } = SignalByteOrder.LittleEndian;

    public bool IsSigned { get; init; }

    public SignalValueType ValueType { get; init; }

    public double Factor { get; init; } = 1;

    public double Offset { get; init; }

    public double Minimum { get; init; }

    public double Maximum { get; init; }

    public string Unit { get; init; } = string.Empty;

    public string Comment { get; init; } = string.Empty;

    public IReadOnlyDictionary<long, string> ValueDescriptions { get; init; } = new Dictionary<long, string>();

    public MultiplexRole Multiplexing { get; init; }

    /// <summary>The multiplexor value this signal is present for, when <see cref="Multiplexing"/> is <see cref="MultiplexRole.Multiplexed"/>.</summary>
    public long MultiplexValue { get; init; }

    public static SignalSpec From(DbcSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return new SignalSpec(signal.Name, signal.StartBit, signal.Length)
        {
            ByteOrder = signal.ByteOrder,
            IsSigned = signal.IsSigned,
            ValueType = signal.ValueType,
            Factor = signal.Factor,
            Offset = signal.Offset,
            Minimum = signal.Minimum,
            Maximum = signal.Maximum,
            Unit = signal.Unit,
            Comment = signal.Comment,
            ValueDescriptions = signal.ValueDescriptions,
            Multiplexing = signal.IsMultiplexor ? MultiplexRole.Multiplexor : signal.IsMultiplexed ? MultiplexRole.Multiplexed : MultiplexRole.None,
            MultiplexValue = signal.MultiplexValue ?? (signal.MultiplexRanges.Count > 0 ? signal.MultiplexRanges[0].Low : 0),
        };
    }

    /// <summary>
    /// A new unsigned Intel signal covering the payload bits <paramref name="firstBit"/> to <paramref name="lastBit"/>
    /// (DBC bit numbers), with the full raw range as minimum and maximum.
    /// </summary>
    public static SignalSpec ForBits(string name, int firstBit, int lastBit)
    {
        int length = Math.Clamp(lastBit - firstBit + 1, 1, 64);
        return new SignalSpec(name, firstBit, length) { Maximum = length >= 64 ? ulong.MaxValue : (1UL << length) - 1 };
    }
}

/// <summary>
/// Edits of a DBC database. Each returns a new <see cref="DbcDatabase"/> and leaves the one given unchanged, so a
/// database being decoded from on other threads is never changed under them: put the result in the
/// <see cref="DbcSet"/> in its place. Edits are checked first and throw <see cref="ArgumentException"/> with a
/// readable reason; <see cref="Check(DbcDatabase, DbcMessage?, MessageSpec)"/> gives the reason without throwing.
/// </summary>
public static partial class DbcEdit
{
    private const string CycleTimeAttribute = "GenMsgCycleTime";

    /// <summary>An empty DBC database, to fill with messages and save.</summary>
    public static DbcDatabase Empty(string? fileName = null) => DbcParser.Parse("VERSION \"\"\r\n\r\nNS_ :\r\n\r\nBS_:\r\n\r\nBU_:\r\n", fileName);

    /// <summary>Why <paramref name="spec"/> cannot replace <paramref name="existing"/> (or be added, when null); null when it can.</summary>
    public static string? Check(DbcDatabase database, DbcMessage? existing, MessageSpec spec)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(spec);
        if (database.IsLin) return "LDF files cannot be edited here.";
        if (!IsName(spec.Name)) return $"'{spec.Name}' is not a valid name: letters, digits and _, not starting with a digit.";
        if (spec.IsExtended ? spec.Id > 0x1FFF_FFFF : spec.Id > 0x7FF)
            return spec.IsExtended ? "A 29-bit ID is at most 1FFFFFFF." : "An 11-bit ID is at most 7FF.";
        if (spec.Size is < 0 or > 64) return "The size is 0 to 64 bytes.";
        if (spec.Transmitter.Length > 0 && !IsName(spec.Transmitter)) return $"'{spec.Transmitter}' is not a valid node name.";
        if (spec.CycleTimeMs is double c && (c < 0 || double.IsNaN(c))) return "The cycle time cannot be negative.";
        foreach (DbcMessage m in database.Messages)
        {
            if (ReferenceEquals(m, existing)) continue;
            if (m.Id == spec.Id && m.IsExtended == spec.IsExtended) return $"{m.Name} already has ID {m.IdText}.";
            if (m.Name == spec.Name) return $"There is already a message called {spec.Name}.";
        }

        if (existing is not null && existing.Signals.FirstOrDefault(s => !s.Fits(spec.Size)) is { } tooBig)
        {
            return $"{tooBig.Name} does not fit in {spec.Size} bytes.";
        }

        return null;
    }

    /// <summary>Why <paramref name="spec"/> cannot replace <paramref name="existing"/> in <paramref name="message"/> (or be added); null when it can.</summary>
    public static string? Check(DbcMessage message, DbcSignal? existing, SignalSpec spec)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(spec);
        if (message.IsLin) return "LDF files cannot be edited here.";
        if (!IsName(spec.Name)) return $"'{spec.Name}' is not a valid name: letters, digits and _, not starting with a digit.";
        if (message.Signals.Any(s => !ReferenceEquals(s, existing) && s.Name == spec.Name)) return $"{message.Name} already has a signal called {spec.Name}.";
        if (spec.Length is < 1 or > 64) return "The length is 1 to 64 bits.";
        if (spec.ValueType == SignalValueType.Float32 && spec.Length != 32) return "A 32-bit float signal is 32 bits long.";
        if (spec.ValueType == SignalValueType.Float64 && spec.Length != 64) return "A 64-bit float signal is 64 bits long.";
        if (spec.StartBit < 0) return "The start bit cannot be negative.";
        if (spec.Factor == 0 || !double.IsFinite(spec.Factor)) return "The factor cannot be 0.";
        if (!double.IsFinite(spec.Offset) || !double.IsFinite(spec.Minimum) || !double.IsFinite(spec.Maximum)) return "Offset, minimum and maximum must be numbers.";
        if (spec.Minimum > spec.Maximum) return "The minimum is above the maximum.";
        if (!ToSignal(spec).Fits(message.Size))
            return string.Create(CultureInfo.InvariantCulture, $"Bits {spec.StartBit} to {spec.StartBit + spec.Length - 1} do not fit in {message.Size} bytes ({spec.ByteOrder}).");
        DbcSignal? mux = DbcWriter.MainMultiplexor(message);
        if (spec.Multiplexing == MultiplexRole.Multiplexor && mux is not null && !ReferenceEquals(mux, existing))
            return $"{message.Name} already has a multiplexor, {mux.Name}.";
        if (spec.Multiplexing == MultiplexRole.Multiplexed && (mux is null || ReferenceEquals(mux, existing)))
            return $"{message.Name} has no multiplexor: make another signal the multiplexor first.";
        if (spec.Multiplexing == MultiplexRole.Multiplexed && spec.MultiplexValue < 0) return "The multiplexor value cannot be negative.";
        if (existing is { IsMultiplexor: true } && spec.Multiplexing != MultiplexRole.Multiplexor
            && message.Signals.Any(s => ReferenceEquals(s.MultiplexorSignal, existing)))
            return $"Signals of {message.Name} are switched by {existing.Name}: change those first.";
        return null;
    }

    /// <summary>Adds a message, or replaces <paramref name="existing"/> keeping its signals.</summary>
    public static DbcDatabase PutMessage(DbcDatabase database, DbcMessage? existing, MessageSpec spec)
    {
        if (Check(database, existing, spec) is { } problem) throw new ArgumentException(problem, nameof(spec));
        DbcDatabase copy = Copy(database);
        DbcMessage? old = existing is null ? null : Twin(copy, existing);
        var message = new DbcMessage
        {
            Id = spec.Id,
            IsExtended = spec.IsExtended,
            Name = spec.Name,
            Size = spec.Size,
            Transmitter = spec.Transmitter,
        };
        message.Comment = spec.Comment;
        if (old is not null)
        {
            foreach (DbcSignal s in old.Signals) message.AddSignal(s);
            foreach ((string k, object v) in old.Attributes) message.MutableAttributes[k] = v;
            message.Senders = old.Senders;
        }

        if (spec.CycleTimeMs is double cycle && cycle > 0)
        {
            EnsureCycleTimeDefinition(copy);
            message.MutableAttributes[CycleTimeAttribute] = cycle;
        }
        else if (copy.AttributeDefinitions.FirstOrDefault(d => d.Name == CycleTimeAttribute)?.Default is { } none)
        {
            message.MutableAttributes[CycleTimeAttribute] = none;
        }
        else
        {
            message.MutableAttributes.Remove(CycleTimeAttribute);
        }

        var messages = copy.Messages.ToList();
        int at = old is null ? -1 : messages.IndexOf(old);
        if (at >= 0) messages[at] = message;
        else messages.Add(message);
        copy.Messages = messages;
        return Reread(copy, database.FileName);
    }

    public static DbcDatabase RemoveMessage(DbcDatabase database, DbcMessage message)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(message);
        if (database.IsLin) throw new ArgumentException("LDF files cannot be edited here.", nameof(database));
        DbcDatabase copy = Copy(database);
        DbcMessage twin = Twin(copy, message) ?? throw new ArgumentException($"{message.Name} is not in this file.", nameof(message));
        copy.Messages = copy.Messages.Where(m => !ReferenceEquals(m, twin)).ToList();
        return Reread(copy, database.FileName);
    }

    /// <summary>Adds a signal to <paramref name="message"/>, or replaces <paramref name="existing"/> in its place.</summary>
    public static DbcDatabase PutSignal(DbcDatabase database, DbcMessage message, DbcSignal? existing, SignalSpec spec)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (database.IsLin) throw new ArgumentException("LDF files cannot be edited here.", nameof(database));
        if (Check(message, existing, spec) is { } problem) throw new ArgumentException(problem, nameof(spec));
        DbcDatabase copy = Copy(database);
        DbcMessage twin = Twin(copy, message) ?? throw new ArgumentException($"{message.Name} is not in this file.", nameof(message));
        DbcSignal? oldTwin = existing is null ? null : twin.FindSignal(existing.Name);
        DbcSignal signal = ToSignal(spec);
        int at = twin.Signals.Count;
        if (oldTwin is not null)
        {
            at = twin.RemoveSignal(oldTwin);

            // Keep what the form does not show: receivers, attributes, extended multiplexing (a signal switched by ranges
            // or by a second multiplexor, or a multiplexor that is itself multiplexed) while the form leaves it as it was.
            SignalSpec before = SignalSpec.From(oldTwin);
            bool keepMux = oldTwin.IsMultiplexed && spec.Multiplexing == before.Multiplexing && spec.MultiplexValue == before.MultiplexValue;
            signal = ToSignal(spec, oldTwin.Receivers, keepMux, oldTwin.MultiplexValue);
            foreach ((string k, object v) in oldTwin.Attributes) signal.MutableAttributes[k] = v;
            if (keepMux)
            {
                signal.MultiplexorSignal = oldTwin.MultiplexorSignal;
                signal.MultiplexRanges = oldTwin.MultiplexRanges;
            }

            // Signals switched by a renamed multiplexor follow it.
            foreach (DbcSignal s in twin.Signals.Where(s => ReferenceEquals(s.MultiplexorSignal, oldTwin))) s.MultiplexorSignal = signal;
        }
        else
        {
            foreach (DbcAttributeDefinition d in copy.AttributeDefinitions.Where(d => d.ObjectType == DbcObjectType.Signal && d.Default is not null))
            {
                signal.MutableAttributes[d.Name] = d.Default!;
            }
        }

        twin.InsertSignal(at, signal);
        return Reread(copy, database.FileName);
    }

    public static DbcDatabase RemoveSignal(DbcDatabase database, DbcMessage message, DbcSignal signal)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signal);
        if (database.IsLin) throw new ArgumentException("LDF files cannot be edited here.", nameof(database));
        if (message.Signals.Any(s => ReferenceEquals(s.MultiplexorSignal, signal)))
            throw new ArgumentException($"Signals of {message.Name} are switched by {signal.Name}: remove or change those first.", nameof(signal));
        DbcDatabase copy = Copy(database);
        DbcMessage twin = Twin(copy, message) ?? throw new ArgumentException($"{message.Name} is not in this file.", nameof(message));
        if (twin.FindSignal(signal.Name) is { } s) twin.RemoveSignal(s);
        return Reread(copy, database.FileName);
    }

    /// <summary>A copy of <paramref name="database"/> (written out and read back) to change without touching the original.</summary>
    public static DbcDatabase Copy(DbcDatabase database) => Reread(database, database?.FileName);

    /// <summary>
    /// Writes and reads the database again, so everything worked out from the text (multiplexor links,
    /// FD and J1939 flags, start values, the lookup tables) follows the edit.
    /// </summary>
    private static DbcDatabase Reread(DbcDatabase database, string? fileName)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DbcParser.Parse(DbcWriter.ToText(database), fileName);
    }

    private static DbcMessage? Twin(DbcDatabase copy, DbcMessage original) => copy.Messages.FirstOrDefault(m => m.SameFrame(original));

    /// <param name="keepMultiplexValue">Use <paramref name="keptMultiplexValue"/>, the <c>mN</c> value (or none) of the signal replaced, instead of the spec's.</param>
    private static DbcSignal ToSignal(SignalSpec spec, IReadOnlyList<string>? receivers = null, bool keepMultiplexValue = false, long? keptMultiplexValue = null)
    {
        var signal = new DbcSignal
        {
            Name = spec.Name,
            StartBit = spec.StartBit,
            Length = spec.Length,
            ByteOrder = spec.ByteOrder,
            IsSigned = spec.IsSigned,
            Factor = spec.Factor,
            Offset = spec.Offset,
            Minimum = spec.Minimum,
            Maximum = spec.Maximum,
            Unit = spec.Unit,
            Receivers = receivers ?? [],
            IsMultiplexor = spec.Multiplexing == MultiplexRole.Multiplexor,
            MultiplexValue = keepMultiplexValue ? keptMultiplexValue : spec.Multiplexing == MultiplexRole.Multiplexed ? spec.MultiplexValue : null,
        };
        signal.Comment = spec.Comment;
        signal.ValueType = spec.ValueType;
        signal.ValueDescriptions = spec.ValueDescriptions;
        return signal;
    }

    private static void EnsureCycleTimeDefinition(DbcDatabase copy)
    {
        if (copy.AttributeDefinitions.Any(d => d.Name == CycleTimeAttribute)) return;
        var def = new DbcAttributeDefinition
        {
            Name = CycleTimeAttribute,
            ObjectType = DbcObjectType.Message,
            Type = DbcAttributeType.Integer,
            Minimum = 0,
            Maximum = 65535,
        };
        def.Default = 0.0;
        copy.AttributeDefinitions = [.. copy.AttributeDefinitions, def];
        foreach (DbcMessage m in copy.Messages) m.MutableAttributes.TryAdd(CycleTimeAttribute, 0.0);
    }

    private static bool IsName(string name) => NamePattern().IsMatch(name);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();
}
