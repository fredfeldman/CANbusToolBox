using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>The 64-bit J1939 NAME an ECU claims its address with.</summary>
public readonly record struct J1939Name(ulong Raw)
{
    public uint IdentityNumber => (uint)(Raw & 0x1FFFFF);

    public ushort ManufacturerCode => (ushort)((Raw >> 21) & 0x7FF);

    public byte EcuInstance => (byte)((Raw >> 32) & 0x7);

    public byte FunctionInstance => (byte)((Raw >> 35) & 0x1F);

    public byte Function => (byte)((Raw >> 40) & 0xFF);

    public byte VehicleSystem => (byte)((Raw >> 49) & 0x7F);

    public byte VehicleSystemInstance => (byte)((Raw >> 56) & 0xF);

    public byte IndustryGroup => (byte)((Raw >> 60) & 0x7);

    public bool ArbitraryAddressCapable => (Raw >> 63) != 0;

    public static J1939Name Build(uint identity, ushort manufacturer, byte function, byte industryGroup = 0, bool arbitraryAddressCapable = true, byte ecuInstance = 0, byte functionInstance = 0, byte vehicleSystem = 0, byte vehicleSystemInstance = 0) =>
        new((identity & 0x1FFFFFUL)
            | ((ulong)(manufacturer & 0x7FF) << 21)
            | ((ulong)(ecuInstance & 0x7) << 32)
            | ((ulong)(functionInstance & 0x1F) << 35)
            | ((ulong)function << 40)
            | ((ulong)(vehicleSystem & 0x7F) << 49)
            | ((ulong)(vehicleSystemInstance & 0xF) << 56)
            | ((ulong)(industryGroup & 0x7) << 60)
            | (arbitraryAddressCapable ? 1UL << 63 : 0));

    public static J1939Name FromBytes(ReadOnlySpan<byte> data) => new(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data));

    public byte[] ToBytes()
    {
        byte[] b = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b, Raw);
        return b;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Raw:X16} (identity {IdentityNumber}, manufacturer {ManufacturerCode}, function {Function}, industry group {IndustryGroup}{(ArbitraryAddressCapable ? ", arbitrary address" : "")})");
}

/// <summary>A J1939 message, reassembled when it came by the transport protocol.</summary>
public sealed record J1939Message(uint Pgn, byte Source, byte Destination, int Priority, byte[] Data, bool Transported);

/// <summary>An SPN/FMI trouble code from DM1 or DM2.</summary>
public readonly record struct J1939Dtc(uint Spn, byte Fmi, byte OccurrenceCount, bool ConversionMethod)
{
    public byte[] ToBytes() => [(byte)Spn, (byte)(Spn >> 8), (byte)(((Spn >> 11) & 0xE0u) | (Fmi & 0x1Fu)), (byte)((ConversionMethod ? 0x80 : 0) | (OccurrenceCount & 0x7F))];

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"SPN {Spn} FMI {Fmi} ({J1939Dm.FmiName(Fmi)}), {OccurrenceCount}×");
}

/// <summary>The lamps and codes of a DM1 (active) or DM2 (previously active) message.</summary>
public sealed record J1939DiagnosticMessage(byte Lamps, byte Flash, IReadOnlyList<J1939Dtc> Dtcs)
{
    public string LampText
    {
        get
        {
            string[] names = ["protect", "amber warning", "red stop", "MIL"];
            var on = new List<string>();
            for (int i = 0; i < 4; i++)
            {
                int state = (Lamps >> (i * 2)) & 3;
                if (state == 1) on.Add(names[i]);
            }

            return on.Count == 0 ? "no lamps" : string.Join(", ", on);
        }
    }
}

/// <summary>DM1/DM2 parsing and building (SAE J1939-73).</summary>
public static class J1939Dm
{
    public const uint Dm1 = 0xFECA;
    public const uint Dm2 = 0xFECB;
    public const uint Dm3 = 0xFECC;

    public static J1939DiagnosticMessage Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2) throw new InvalidDataException("A DM message has at least 2 bytes.");
        var dtcs = new List<J1939Dtc>();
        for (int i = 2; i + 3 < data.Length; i += 4)
        {
            uint spn = (uint)(data[i] | (data[i + 1] << 8) | ((data[i + 2] & 0xE0) << 11));
            byte fmi = (byte)(data[i + 2] & 0x1F);
            if (spn == 0 && fmi == 0) continue; // "no DTC"
            dtcs.Add(new J1939Dtc(spn, fmi, (byte)(data[i + 3] & 0x7F), (data[i + 3] & 0x80) != 0));
        }

        return new J1939DiagnosticMessage(data[0], data[1], dtcs);
    }

    /// <summary>The data of a DM1/DM2; with no codes, the single "no DTC" entry and 0xFF fill.</summary>
    public static byte[] Build(byte lamps, IReadOnlyList<J1939Dtc> dtcs)
    {
        ArgumentNullException.ThrowIfNull(dtcs);
        if (dtcs.Count == 0) return [lamps, 0xFF, 0, 0, 0, 0, 0xFF, 0xFF];
        return [lamps, 0xFF, .. dtcs.SelectMany(d => d.ToBytes())];
    }

    public static string FmiName(byte fmi) => fmi switch
    {
        0 => "above normal, most severe",
        1 => "below normal, most severe",
        2 => "erratic",
        3 => "voltage above normal",
        4 => "voltage below normal",
        5 => "current below normal",
        6 => "current above normal",
        7 => "mechanical system not responding",
        8 => "abnormal frequency",
        9 => "abnormal update rate",
        10 => "abnormal rate of change",
        11 => "root cause not known",
        12 => "bad device",
        13 => "out of calibration",
        14 => "special instructions",
        15 => "above normal, least severe",
        16 => "above normal, moderately severe",
        17 => "below normal, least severe",
        18 => "below normal, moderately severe",
        19 => "received network data in error",
        31 => "condition exists",
        _ => "reserved",
    };
}

/// <summary>
/// A J1939 node: claims an address, sends and receives messages of any length (BAM to everyone,
/// RTS/CTS to one address) and keeps a table of the addresses other nodes have claimed.
/// </summary>
public sealed class J1939Node : IFrameSink, IDisposable
{
    public const uint RequestPgn = 0xEA00;
    public const uint AddressClaimPgn = 0xEE00;
    public const uint TpConnectionPgn = 0xEC00;
    public const uint TpDataPgn = 0xEB00;
    public const byte Global = 0xFF;
    public const byte Null = 0xFE;

    private const byte Rts = 16;
    private const byte Cts = 17;
    private const byte EndOfMessageAck = 19;
    private const byte Bam = 32;
    private const byte Abort = 255;

    // Connection abort reasons (J1939-21).
    private const byte AbortTimeout = 3;
    private const byte AbortBadSequence = 7;
    private const byte AbortDuplicateSequence = 8;
    private const byte AbortTooLong = 9;
    private const byte AbortOther = 250;

    /// <summary>Most bytes the transport protocol carries: 255 packets of 7.</summary>
    public const int MaxTransportLength = 1785;

    /// <summary>T1: the longest gap between data packets a receiver waits for (J1939-21).</summary>
    public static readonly TimeSpan T1 = TimeSpan.FromMilliseconds(750);

    /// <summary>T2: how long a receiver waits for data after sending a CTS.</summary>
    public static readonly TimeSpan T2 = TimeSpan.FromMilliseconds(1250);

    /// <summary>T3: how long a sender waits for a CTS or the end-of-message acknowledgement after its last packet.</summary>
    public static readonly TimeSpan T3 = TimeSpan.FromMilliseconds(1250);

    /// <summary>T4: how long a sender waits after a CTS that holds the connection open (0 packets).</summary>
    public static readonly TimeSpan T4 = TimeSpan.FromMilliseconds(1050);

    /// <summary>Th: a receiver that holds a connection open sends a CTS of 0 packets this often.</summary>
    public static readonly TimeSpan Th = TimeSpan.FromMilliseconds(500);

    private readonly FrameSender _send;
    private readonly ConcurrentDictionary<byte, J1939Name> _claims = new();
    private readonly ConcurrentDictionary<(byte Source, byte Destination), Transfer> _incoming = new();
    private readonly ConcurrentDictionary<byte, Channel<byte[]>> _outgoingControl = new();
    private readonly Channel<J1939Message> _received = Channel.CreateBounded<J1939Message>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public J1939Node(FrameSender send, J1939Name name, byte preferredAddress)
    {
        _send = send;
        Name = name;
        Address = preferredAddress;
    }

    public J1939Name Name { get; }

    /// <summary>
    /// Our source address; <see cref="Null"/> after a lost claim. A node without an address answers a request for
    /// address claims with "cannot claim" and refuses to send anything else.
    /// </summary>
    public byte Address { get; private set; }

    /// <summary>Gap between packets of a BAM (50–200 ms by the standard).</summary>
    public TimeSpan BamGap { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Addresses claimed on the bus and the NAMEs that claimed them.</summary>
    public IReadOnlyDictionary<byte, J1939Name> Claims => _claims;

    /// <summary>Every message received, for us or for everyone.</summary>
    public event EventHandler<J1939Message>? MessageReceived;

    /// <summary>A node claimed an address (or changed its claim).</summary>
    public event EventHandler<(byte Address, J1939Name Name)>? AddressClaimed;

    public event EventHandler<string>? Problem;

    /// <summary>Sends our address claim and keeps it unless a node with a lower NAME claims the same address within 250 ms.</summary>
    public async Task<bool> ClaimAddressAsync(CancellationToken cancellationToken = default)
    {
        await SendClaimAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        return Address != Null;
    }

    /// <summary>Asks every node (or one) to send its address claim.</summary>
    public Task RequestAddressClaimsAsync(byte destination = Global, CancellationToken cancellationToken = default) =>
        RequestAsync(AddressClaimPgn, destination, cancellationToken);

    /// <summary>Sends a request (PGN 59904) for <paramref name="pgn"/>.</summary>
    public Task RequestAsync(uint pgn, byte destination = Global, CancellationToken cancellationToken = default) =>
        SendFrameAsync(RequestPgn, destination, 6, [(byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)], cancellationToken);

    /// <summary>Sends a message: in one frame up to 8 bytes, else by BAM (global) or RTS/CTS (one destination).</summary>
    public async Task SendAsync(uint pgn, byte[] data, byte destination = Global, int priority = 6, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ThrowIfNoAddress();
        if (data.Length <= 8)
        {
            await SendFrameAsync(pgn, destination, priority, data, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (data.Length > MaxTransportLength) throw new ArgumentException($"The transport protocol carries at most {MaxTransportLength} bytes.", nameof(data));
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (destination == Global) await SendBamAsync(pgn, data, cancellationToken).ConfigureAwait(false);
            else await SendRtsCtsAsync(pgn, data, destination, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>The next message received with this PGN (from <paramref name="source"/>, if given).</summary>
    public async Task<J1939Message> ReceiveAsync(uint pgn, byte? source, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                J1939Message m = await _received.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
                if (m.Pgn == pgn && (source is null || m.Source == source)) return m;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No PGN {pgn} (0x{pgn:X4}) within {timeout.TotalMilliseconds:0} ms.");
        }
    }

    /// <summary>Drops messages not read yet, before a request.</summary>
    public void DiscardReceived()
    {
        while (_received.Reader.TryRead(out _))
        {
        }
    }

    /// <summary>Requests a DM1/DM2 from one node (or all) and returns the answers that come within the timeout.</summary>
    public async Task<IReadOnlyList<(byte Source, J1939DiagnosticMessage Message)>> RequestDiagnosticsAsync(uint pgn, byte destination, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        DiscardReceived();
        await RequestAsync(pgn, destination, cancellationToken).ConfigureAwait(false);
        var list = new List<(byte, J1939DiagnosticMessage)>();
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            try
            {
                J1939Message m = await ReceiveAsync(pgn, destination == Global ? null : destination, end - DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
                list.Add((m.Source, J1939Dm.Parse(m.Data)));
                if (destination != Global) break;
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        return list;
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Direction != FrameDirection.Rx || !frame.IsExtended || !frame.IsCanData) return;
        uint pgn = J1939Id.Pgn(frame.Id);
        byte source = J1939Id.SourceAddress(frame.Id);
        byte destination = J1939Id.DestinationAddress(frame.Id) ?? Global;
        byte[] data = frame.Data.ToArray();

        switch (pgn)
        {
            case AddressClaimPgn when data.Length >= 8:
                OnAddressClaim(source, J1939Name.FromBytes(data));
                break;
            case RequestPgn when data.Length >= 3 && (destination == Global || destination == Address):
                uint requested = (uint)(data[0] | (data[1] << 8) | (data[2] << 16));

                // With an address this is our claim; without one, the same frame from the null address says "cannot claim".
                if (requested == AddressClaimPgn) _ = SendQuietlyAsync(SendClaimAsync(CancellationToken.None));
                break;
            case TpConnectionPgn when data.Length >= 8 && (destination == Global || destination == Address):
                OnConnection(source, destination, data);
                return;
            case TpDataPgn when data.Length >= 2 && (destination == Global || destination == Address):
                OnData(source, destination, data);
                return;
        }

        if (destination == Global || destination == Address) Deliver(new J1939Message(pgn, source, destination, J1939Id.Priority(frame.Id), data, false));
    }

    public void Dispose()
    {
        _received.Writer.TryComplete();
        _sendLock.Dispose();
    }

    private void Deliver(J1939Message message)
    {
        _received.Writer.TryWrite(message);
        MessageReceived?.Invoke(this, message);
    }

    private void OnAddressClaim(byte source, J1939Name name)
    {
        if (source == Address && name.Raw != Name.Raw && Address != Null)
        {
            if (name.Raw < Name.Raw)
            {
                // They win. Without an arbitrary address we can only give up the address.
                Report($"Address {source} was claimed by NAME {name.Raw:X16}, which has priority over ours.");
                Address = Null;
                _ = SendQuietlyAsync(SendFrameAsync(AddressClaimPgn, Global, 6, Name.ToBytes(), CancellationToken.None)); // cannot claim
            }
            else
            {
                _ = SendQuietlyAsync(SendClaimAsync(CancellationToken.None)); // we win: claim again
                return;
            }
        }

        if (source != Null)
        {
            _claims[source] = name;
            AddressClaimed?.Invoke(this, (source, name));
        }
    }

    private Task SendClaimAsync(CancellationToken ct) => SendFrameAsync(AddressClaimPgn, Global, 6, Name.ToBytes(), ct);

    /// <summary>Sends one frame from our address. Without an address only an address claim (then "cannot claim") goes out.</summary>
    private Task SendFrameAsync(uint pgn, byte destination, int priority, byte[] data, CancellationToken ct)
    {
        if (Address == Null && pgn != AddressClaimPgn) return Task.FromException(NoAddress());
        return _send(CanFrame.Classic(J1939Id.Build(pgn, Address, priority, destination), data, extended: true), ct).AsTask();
    }

    private void ThrowIfNoAddress()
    {
        if (Address == Null) throw NoAddress();
    }

    private static InvalidOperationException NoAddress() =>
        new("This node lost its address claim to a node with a lower NAME, so it may not send.");

    private async Task SendQuietlyAsync(Task send)
    {
        try
        {
            await send.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report("Send failed: " + ex.Message);
        }
    }

    private async Task SendBamAsync(uint pgn, byte[] data, CancellationToken ct)
    {
        int packets = (data.Length + 6) / 7;
        await SendFrameAsync(TpConnectionPgn, Global, 7, [Bam, (byte)data.Length, (byte)(data.Length >> 8), (byte)packets, 0xFF, (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)], ct).ConfigureAwait(false);
        for (int i = 0; i < packets; i++)
        {
            await Task.Delay(BamGap, ct).ConfigureAwait(false);
            await SendFrameAsync(TpDataPgn, Global, 7, Packet(data, i), ct).ConfigureAwait(false);
        }
    }

    private async Task SendRtsCtsAsync(uint pgn, byte[] data, byte destination, CancellationToken ct)
    {
        int packets = (data.Length + 6) / 7;
        Channel<byte[]> control = Channel.CreateUnbounded<byte[]>();
        _outgoingControl[destination] = control;
        try
        {
            await SendFrameAsync(TpConnectionPgn, destination, 7, [Rts, (byte)data.Length, (byte)(data.Length >> 8), (byte)packets, 0xFF, (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)], ct).ConfigureAwait(false);
            TimeSpan wait = T3;
            while (true)
            {
                byte[] c;
                try
                {
                    c = await ReadControlAsync(control, wait, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    SendAbort(destination, pgn, AbortTimeout);
                    throw;
                }

                switch (c[0])
                {
                    case Cts when c[1] == 0:
                        wait = T4; // the receiver holds the connection open; it repeats this every Th
                        continue;
                    case Cts when c[2] < 1 || c[2] > packets:
                        SendAbort(destination, pgn, AbortOther);
                        throw new IOException($"Node {destination} asked for packet {c[2]} of a {packets}-packet transfer.");
                    case Cts:
                        for (int i = 0; i < c[1] && c[2] - 1 + i < packets; i++)
                        {
                            await SendFrameAsync(TpDataPgn, destination, 7, Packet(data, c[2] - 1 + i), ct).ConfigureAwait(false);
                        }

                        wait = T3;
                        break;
                    case EndOfMessageAck:
                        return;
                    case Abort:
                        throw new IOException($"Node {destination} aborted the transfer (reason {c[1]}).");
                }
            }
        }
        finally
        {
            _outgoingControl.TryRemove(destination, out _);
        }
    }

    private static async Task<byte[]> ReadControlAsync(Channel<byte[]> control, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await control.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The receiver did not answer the transport protocol in time.");
        }
    }

    private static byte[] Packet(byte[] data, int index)
    {
        byte[] p = [(byte)(index + 1), 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        int start = index * 7;
        data.AsSpan(start, Math.Min(7, data.Length - start)).CopyTo(p.AsSpan(1));
        return p;
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>Drops incoming transfers whose next frame is overdue (T1, T2); checked whenever a transport frame comes.</summary>
    private void ExpireStale()
    {
        double now = Now;
        foreach (KeyValuePair<(byte Source, byte Destination), Transfer> entry in _incoming)
        {
            Transfer t = entry.Value;
            if (now <= t.Deadline || !_incoming.TryRemove(entry)) continue;
            Report($"The transfer of PGN {t.Pgn} from {entry.Key.Source} timed out after packet {t.Next - 1} of {t.Packets}; dropped.");
            if (!t.Broadcast) SendAbort(entry.Key.Source, t.Pgn, AbortTimeout);
        }
    }

    private void OnConnection(byte source, byte destination, byte[] c)
    {
        ExpireStale();
        uint pgn = (uint)(c[5] | (c[6] << 8) | (c[7] << 16));
        int size = c[1] | (c[2] << 8);
        int packets = c[3];
        switch (c[0])
        {
            case Bam or Rts:
                // The size must need exactly the packets announced: more than (packets - 1) × 7, at most packets × 7.
                string? wrong = size > MaxTransportLength ? $"{size} bytes is more than the {MaxTransportLength} allowed"
                    : packets == 0 || size > packets * 7 || size <= (packets - 1) * 7 ? $"{size} bytes do not fit {packets} packets"
                    : null;
                if (wrong is not null)
                {
                    Report($"{(c[0] == Rts ? "RTS" : "BAM")} for PGN {pgn} from {source}: {wrong}; refused.");
                    if (c[0] == Rts) SendAbort(source, pgn, size > MaxTransportLength ? AbortTooLong : AbortOther);
                    break;
                }

                byte window = c[0] == Rts && c[4] != 0xFF && c[4] != 0 ? Math.Min(c[4], (byte)packets) : (byte)packets;
                var transfer = new Transfer(pgn, new byte[size], packets, c[0] == Bam, window) { Deadline = Now + (c[0] == Bam ? T1 : T2).TotalSeconds };
                _incoming[(source, destination)] = transfer;
                if (c[0] == Rts) SendCts(source, pgn, window, 1);

                break;
            case Cts or EndOfMessageAck or Abort when destination == Address:
                if (_outgoingControl.TryGetValue(source, out Channel<byte[]>? control)) control.Writer.TryWrite(c);
                if (c[0] == Abort) _incoming.TryRemove((source, destination), out _);
                break;
        }
    }

    private void OnData(byte source, byte destination, byte[] d)
    {
        ExpireStale();
        if (!_incoming.TryGetValue((source, destination), out Transfer? t)) return;
        int sequence = d[0];
        if (sequence != t.Next)
        {
            Report($"TP.DT packet {sequence} from {source} where {t.Next} was due; transfer dropped.");
            _incoming.TryRemove((source, destination), out _);
            if (!t.Broadcast) SendAbort(source, t.Pgn, sequence == t.Next - 1 ? AbortDuplicateSequence : AbortBadSequence);
            return;
        }

        int start = (sequence - 1) * 7;
        int take = Math.Min(7, Math.Min(d.Length - 1, t.Data.Length - start));
        if (take > 0) d.AsSpan(1, take).CopyTo(t.Data.AsSpan(start));
        t.Next++;
        if (t.Next <= t.Packets)
        {
            t.Deadline = Now + T1.TotalSeconds;
            if (!t.Broadcast && (t.Next - 1) % t.Window == 0)
            {
                t.Deadline = Now + T2.TotalSeconds;
                SendCts(source, t.Pgn, (byte)Math.Min(t.Window, t.Packets - t.Next + 1), (byte)t.Next);
            }

            return;
        }

        _incoming.TryRemove((source, destination), out _);
        if (!t.Broadcast)
        {
            int size = t.Data.Length;
            _ = SendQuietlyAsync(SendFrameAsync(TpConnectionPgn, source, 7, [EndOfMessageAck, (byte)size, (byte)(size >> 8), (byte)t.Packets, 0xFF, (byte)t.Pgn, (byte)(t.Pgn >> 8), (byte)(t.Pgn >> 16)], CancellationToken.None));
        }

        Deliver(new J1939Message(t.Pgn, source, destination, 7, t.Data, true));
    }

    private void SendAbort(byte to, uint pgn, byte reason) =>
        _ = SendQuietlyAsync(SendFrameAsync(TpConnectionPgn, to, 7, [Abort, reason, 0xFF, 0xFF, 0xFF, (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)], CancellationToken.None));

    private void SendCts(byte to, uint pgn, byte count, byte next) =>
        _ = SendQuietlyAsync(SendFrameAsync(TpConnectionPgn, to, 7, [Cts, count, next, 0xFF, 0xFF, (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)], CancellationToken.None));

    private void Report(string problem) => Problem?.Invoke(this, problem);

    private sealed class Transfer(uint pgn, byte[] data, int packets, bool broadcast, int window)
    {
        public int Window { get; } = window;

        public uint Pgn { get; } = pgn;

        public byte[] Data { get; } = data;

        public int Packets { get; } = packets;

        public bool Broadcast { get; } = broadcast;

        public int Next { get; set; } = 1;

        /// <summary>When the next frame is overdue, in seconds of the node's clock.</summary>
        public double Deadline { get; set; }
    }
}
