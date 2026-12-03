using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.Scripting;

/// <summary>
/// A DBC message with its payload: read signals from a received frame, or set them to build one.
/// <c>m["EngineSpeed"]</c> is the physical value; setting it encodes the payload.
/// </summary>
public sealed class SignalMessage
{
    internal SignalMessage(DbcMessage definition, byte[] data, uint id, bool extended, CanFrame? frame)
    {
        Definition = definition;
        Data = data;
        Id = id;
        IsExtended = extended;
        Frame = frame;
    }

    public DbcMessage Definition { get; }

    public string Name => Definition.Name;

    /// <summary>The identifier sent. Starts as the DBC's; change it to send a J1939 message from another source address.</summary>
    public uint Id { get; set; }

    public bool IsExtended { get; set; }

    /// <summary>The payload. Change bytes directly when a signal is not in the DBC, such as a checksum over the other bytes.</summary>
    public byte[] Data { get; }

    /// <summary>The frame this was read from; null for a message being built.</summary>
    public CanFrame? Frame { get; }

    /// <summary>Seconds on the frame's timestamp, for a received message.</summary>
    public double Time => (Frame?.TimestampNs ?? 0) / 1e9;

    public double this[string signal]
    {
        get
        {
            DbcSignal s = Find(signal);
            if (!s.TryGetRaw(Data, out ulong raw)) throw new InvalidOperationException($"{Name}.{signal} does not fit in {Data.Length} bytes.");
            return s.ToPhysical(raw);
        }

        set
        {
            Find(signal);
            byte[] encoded = Definition.Encode(new Dictionary<string, double> { [signal] = value }, Data);
            encoded.AsSpan(0, Data.Length).CopyTo(Data);
        }
    }

    /// <summary>The raw value of a signal, before factor and offset.</summary>
    public ulong Raw(string signal)
    {
        DbcSignal s = Find(signal);
        return s.TryGetRaw(Data, out ulong raw) ? raw : 0;
    }

    /// <summary>Whether a signal is present: false for a multiplexed signal its multiplexor does not select.</summary>
    public bool Has(string signal) => Definition.FindSignal(signal) is { } s && s.Fits(Data.Length) && s.IsActive(Data);

    /// <summary>The value-table text for a signal's value, such as "Drive", or null.</summary>
    public string? Text(string signal)
    {
        DbcSignal s = Find(signal);
        return s.TryGetRaw(Data, out ulong raw) ? s.Describe(raw) : null;
    }

    public CanFrame ToFrame()
    {
        CanFrame f = Definition.ToFrame(Data.ToArray());
        if (f.Id == Id && f.IsExtended == IsExtended) return f;
        return f.Format == FrameFormat.Fd
            ? CanFrame.Fd(Id, f.Data, IsExtended, f.BitRateSwitch)
            : CanFrame.Classic(Id, f.Data, IsExtended);
    }

    public override string ToString() =>
        $"{Name}: " + string.Join("  ", Definition.Decode(Data).Select(d => $"{d.Signal.Name}={d.Text}"));

    internal static SignalMessage Received(DbcMessage definition, CanFrame frame)
    {
        // Padded to the DBC size so every signal can be read; bytes the frame lacked read as 0.
        byte[] data = new byte[Math.Max(frame.Length, definition.Size)];
        frame.Data.Span.CopyTo(data);
        return new SignalMessage(definition, data, frame.Id, frame.IsExtended, frame);
    }

    internal static SignalMessage Build(DbcMessage definition)
    {
        byte[] data = definition.Encode();
        if (!definition.IsFd && data.Length > CanFrame.MaxClassicLength) Array.Resize(ref data, CanFrame.MaxClassicLength);
        return new SignalMessage(definition, data, definition.Id, definition.IsExtended, null);
    }

    private DbcSignal Find(string signal) =>
        Definition.FindSignal(signal)
        ?? throw new KeyNotFoundException(string.Create(CultureInfo.InvariantCulture,
            $"{Name} has no signal '{signal}'. It has: {string.Join(", ", Definition.Signals.Select(s => s.Name))}"));
}
