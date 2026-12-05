using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>NMT states a CANopen node reports in its heartbeat.</summary>
public enum NmtState : byte
{
    BootUp = 0x00,
    Stopped = 0x04,
    Operational = 0x05,
    PreOperational = 0x7F,
}

/// <summary>NMT commands the master sends on COB-ID 0.</summary>
public enum NmtCommand : byte
{
    Start = 0x01,
    Stop = 0x02,
    EnterPreOperational = 0x80,
    ResetNode = 0x81,
    ResetCommunication = 0x82,
}

/// <summary>CANopen (CiA 301) COB-IDs, names and value coding.</summary>
public static class CanOpen
{
    public const uint NmtId = 0x000;
    public const uint SyncId = 0x080;
    public const uint EmergencyBase = 0x080;
    public const uint TimeId = 0x100;
    public const uint SdoResponseBase = 0x580;
    public const uint SdoRequestBase = 0x600;
    public const uint HeartbeatBase = 0x700;
    public const int MaxNodeId = 127;

    /// <summary>COB-ID of TPDO 1–4 (node → master) for a node.</summary>
    public static uint TpdoId(int pdo, int node) => (uint)(0x180 + 0x100 * (pdo - 1) + node);

    /// <summary>COB-ID of RPDO 1–4 (master → node) for a node.</summary>
    public static uint RpdoId(int pdo, int node) => (uint)(0x200 + 0x100 * (pdo - 1) + node);

    public static string StateName(NmtState state) => state switch
    {
        NmtState.BootUp => "Boot-up",
        NmtState.Stopped => "Stopped",
        NmtState.Operational => "Operational",
        NmtState.PreOperational => "Pre-operational",
        _ => $"0x{(byte)state:X2}",
    };

    public static string CommandName(NmtCommand command) => command switch
    {
        NmtCommand.Start => "Start",
        NmtCommand.Stop => "Stop",
        NmtCommand.EnterPreOperational => "Enter pre-operational",
        NmtCommand.ResetNode => "Reset node",
        NmtCommand.ResetCommunication => "Reset communication",
        _ => $"0x{(byte)command:X2}",
    };

    private static readonly Dictionary<uint, string> AbortNames = new()
    {
        [0x0503_0000] = "Toggle bit not alternated",
        [0x0504_0000] = "SDO protocol timed out",
        [0x0504_0001] = "Command specifier not valid or unknown",
        [0x0504_0002] = "Invalid block size",
        [0x0504_0003] = "Invalid sequence number",
        [0x0504_0004] = "CRC error",
        [0x0504_0005] = "Out of memory",
        [0x0601_0000] = "Unsupported access to an object",
        [0x0601_0001] = "Attempt to read a write-only object",
        [0x0601_0002] = "Attempt to write a read-only object",
        [0x0602_0000] = "Object does not exist in the object dictionary",
        [0x0604_0041] = "Object cannot be mapped to the PDO",
        [0x0604_0042] = "The mapped objects would exceed the PDO length",
        [0x0604_0043] = "General parameter incompatibility",
        [0x0604_0047] = "General internal incompatibility in the device",
        [0x0606_0000] = "Access failed because of a hardware error",
        [0x0607_0010] = "Data type does not match, length of service parameter does not match",
        [0x0607_0012] = "Data type does not match, length of service parameter too high",
        [0x0607_0013] = "Data type does not match, length of service parameter too low",
        [0x0609_0011] = "Sub-index does not exist",
        [0x0609_0030] = "Invalid value for parameter (download only)",
        [0x0609_0031] = "Value of parameter written too high",
        [0x0609_0032] = "Value of parameter written too low",
        [0x0609_0036] = "Maximum value is less than minimum value",
        [0x060A_0023] = "Resource not available: SDO connection",
        [0x0800_0000] = "General error",
        [0x0800_0020] = "Data cannot be transferred or stored to the application",
        [0x0800_0021] = "Data cannot be transferred or stored because of local control",
        [0x0800_0022] = "Data cannot be transferred or stored because of the present device state",
        [0x0800_0023] = "Object dictionary dynamic generation failed or no object dictionary is present",
        [0x0800_0024] = "No data available",
    };

    public static string AbortName(uint code) => AbortNames.TryGetValue(code, out string? name) ? name : "Unknown abort code";

    /// <summary>The error code classes of an emergency message (CiA 301, table 21).</summary>
    public static string EmergencyName(ushort code) => (code >> 8) switch
    {
        0x00 => code == 0 ? "Error reset or no error" : "Error reset",
        0x10 => "Generic error",
        0x20 or 0x21 or 0x22 or 0x23 => "Current",
        0x30 or 0x31 or 0x32 or 0x33 => "Voltage",
        0x40 or 0x41 or 0x42 => "Temperature",
        0x50 => "Device hardware",
        0x60 or 0x61 or 0x62 or 0x63 => "Device software",
        0x70 => "Additional modules",
        0x80 or 0x81 or 0x82 => "Monitoring / communication",
        0x90 => "External error",
        0xF0 => "Additional functions",
        0xFF => "Device specific",
        _ => "Unknown",
    };

    /// <summary>A heartbeat or boot-up message's node, or null when the frame is not one.</summary>
    public static int? HeartbeatNode(CanFrame frame) =>
        frame.IsCanData && !frame.IsExtended && frame.Id is > HeartbeatBase and <= HeartbeatBase + MaxNodeId && frame.Length >= 1
            ? (int)(frame.Id - HeartbeatBase)
            : null;
}

/// <summary>An SDO transfer the server ended with an abort code.</summary>
public sealed class SdoAbortException(int node, ushort index, byte subIndex, uint code)
    : Exception($"Node {node} aborted SDO {index:X4}sub{subIndex}: 0x{code:X8} {CanOpen.AbortName(code)}")
{
    public int Node { get; } = node;
    public ushort Index { get; } = index;
    public byte SubIndex { get; } = subIndex;
    public uint Code { get; } = code;
}

/// <summary>What the master knows about one node from its heartbeats and emergencies.</summary>
public sealed class CanOpenNodeInfo(int node)
{
    public int Node { get; } = node;
    public NmtState? State { get; internal set; }
    public long LastHeartbeatNs { get; internal set; }
    public int BootUps { get; internal set; }
    public CanOpenEmergency? LastEmergency { get; internal set; }
    public int Emergencies { get; internal set; }
}

/// <param name="Code">The emergency error code (0 = error reset).</param>
/// <param name="ErrorRegister">Object 1001h at the time.</param>
/// <param name="Vendor">Five manufacturer-specific bytes.</param>
public sealed record CanOpenEmergency(int Node, ushort Code, byte ErrorRegister, byte[] Vendor)
{
    public string Text => $"{Code:X4} {CanOpen.EmergencyName(Code)}, error register {ErrorRegister:X2}";
}

/// <summary>A value decoded from a PDO.</summary>
public sealed record PdoValue(int Node, int Pdo, ushort Index, byte SubIndex, string Name, string Text);

/// <summary>One mapped object in a PDO: where it is and how long.</summary>
public sealed record PdoEntry(ushort Index, byte SubIndex, int Bits)
{
    /// <summary>The 32-bit mapping value: index, sub-index and length in bits.</summary>
    public uint Raw => ((uint)Index << 16) | ((uint)SubIndex << 8) | (uint)Bits;

    public static PdoEntry FromRaw(uint raw) => new((ushort)(raw >> 16), (byte)(raw >> 8), (int)(raw & 0xFF));
}

/// <summary>A TPDO's COB-ID and mapping.</summary>
public sealed record PdoMapping(int Node, int Pdo, uint CobId, IReadOnlyList<PdoEntry> Entries)
{
    public bool Valid => (CobId & 0x8000_0000) == 0 && Entries.Count > 0;
}

/// <summary>
/// A CANopen master on one bus: NMT commands, SYNC, a node table from heartbeats and boot-ups,
/// emergencies, SDO upload/download (expedited and segmented) and PDO decoding with known mappings.
/// </summary>
public sealed class CanOpenMaster : IFrameSink, IDisposable
{
    private readonly FrameSender _send;
    private readonly ConcurrentDictionary<int, CanOpenNodeInfo> _nodes = new();
    private readonly ConcurrentDictionary<int, SdoTransfer> _sdo = new();
    private readonly ConcurrentDictionary<uint, PdoMapping> _pdoByCobId = new();
    private readonly ConcurrentDictionary<int, ObjectDictionary> _dictionaries = new();

    public CanOpenMaster(FrameSender send) => _send = send;

    /// <summary>How long to wait for each SDO response.</summary>
    public TimeSpan SdoTimeout { get; set; } = TimeSpan.FromSeconds(1);

    public IReadOnlyCollection<CanOpenNodeInfo> Nodes => _nodes.Values.OrderBy(n => n.Node).ToList();

    /// <summary>A node's heartbeat state changed, it booted, or it sent an emergency. Raised on the receive thread.</summary>
    public event EventHandler<CanOpenNodeInfo>? NodeChanged;

    public event EventHandler<CanOpenEmergency>? Emergency;

    /// <summary>Values from a PDO whose mapping is known. Raised on the receive thread.</summary>
    public event EventHandler<IReadOnlyList<PdoValue>>? PdoReceived;

    /// <summary>Names objects in decoded PDOs and formats their values; set per node from an EDS.</summary>
    public void SetDictionary(int node, ObjectDictionary? dictionary)
    {
        if (dictionary is null) _dictionaries.TryRemove(node, out _);
        else _dictionaries[node] = dictionary;
    }

    public ObjectDictionary? DictionaryFor(int node) => _dictionaries.GetValueOrDefault(node);

    public void SetPdoMapping(PdoMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        foreach ((uint key, PdoMapping old) in _pdoByCobId)
        {
            if (old.Node == mapping.Node && old.Pdo == mapping.Pdo) _pdoByCobId.TryRemove(key, out _);
        }

        if (mapping.Valid) _pdoByCobId[mapping.CobId & 0x7FF] = mapping;
    }

    public IReadOnlyList<PdoMapping> PdoMappings => _pdoByCobId.Values.OrderBy(m => m.Node).ThenBy(m => m.Pdo).ToList();

    public Task SendNmtAsync(NmtCommand command, int node, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(node);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(node, CanOpen.MaxNodeId);
        return _send(CanFrame.Classic(CanOpen.NmtId, new[] { (byte)command, (byte)node }), ct).AsTask();
    }

    public Task SendSyncAsync(CancellationToken ct = default) => _send(CanFrame.Classic(CanOpen.SyncId, Array.Empty<byte>()), ct).AsTask();

    /// <summary>Reads an object from a node (SDO upload), expedited or segmented.</summary>
    public async Task<byte[]> UploadAsync(int node, ushort index, byte subIndex, CancellationToken ct = default)
    {
        using SdoTransfer t = Begin(node, index, subIndex);
        byte[] request = new byte[8];
        request[0] = 0x40;
        WriteMux(request, index, subIndex);
        byte[] response = await t.ExchangeAsync(request, SdoTimeout, ct).ConfigureAwait(false);
        int scs = response[0] >> 5;
        if (scs != 2) throw Unexpected(node, index, subIndex, response);
        CheckMux(node, index, subIndex, response);
        bool expedited = (response[0] & 0x02) != 0;
        bool sized = (response[0] & 0x01) != 0;
        if (expedited)
        {
            int length = sized ? 4 - ((response[0] >> 2) & 0x03) : 4;
            return response.AsSpan(4, length).ToArray();
        }

        long announced = sized ? BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4)) : -1;
        using var data = new MemoryStream(announced is > 0 and <= 1 << 20 ? (int)announced : 64);
        byte toggle = 0;
        while (true)
        {
            byte[] segmentRequest = new byte[8];
            segmentRequest[0] = (byte)(0x60 | toggle);
            byte[] segment = await t.ExchangeAsync(segmentRequest, SdoTimeout, ct).ConfigureAwait(false);
            if (segment[0] >> 5 != 0) throw Unexpected(node, index, subIndex, segment);
            if ((segment[0] & 0x10) != toggle)
            {
                await AbortQuietlyAsync(node, index, subIndex, 0x0503_0000).ConfigureAwait(false);
                throw new SdoAbortException(node, index, subIndex, 0x0503_0000);
            }

            int unused = (segment[0] >> 1) & 0x07;
            data.Write(segment, 1, 7 - unused);
            if ((segment[0] & 0x01) != 0) break;
            toggle ^= 0x10;
            if (data.Length > 1 << 20)
            {
                await AbortQuietlyAsync(node, index, subIndex, 0x0504_0005).ConfigureAwait(false);
                throw new InvalidDataException("SDO upload is longer than 1 MiB.");
            }
        }

        if (announced >= 0 && data.Length != announced)
        {
            throw new InvalidDataException($"Node {node} announced {announced} bytes for {index:X4}sub{subIndex} but sent {data.Length}.");
        }

        return data.ToArray();
    }

    /// <summary>Writes an object on a node (SDO download): expedited up to 4 bytes, segmented above.</summary>
    public async Task DownloadAsync(int node, ushort index, byte subIndex, ReadOnlyMemory<byte> value, CancellationToken ct = default)
    {
        using SdoTransfer t = Begin(node, index, subIndex);
        byte[] request = new byte[8];
        WriteMux(request, index, subIndex);
        if (value.Length is > 0 and <= 4)
        {
            request[0] = (byte)(0x23 | ((4 - value.Length) << 2));
            value.Span.CopyTo(request.AsSpan(4));
            byte[] response = await t.ExchangeAsync(request, SdoTimeout, ct).ConfigureAwait(false);
            if (response[0] != 0x60) throw Unexpected(node, index, subIndex, response);
            CheckMux(node, index, subIndex, response);
            return;
        }

        request[0] = 0x21;
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4), (uint)value.Length);
        byte[] initiate = await t.ExchangeAsync(request, SdoTimeout, ct).ConfigureAwait(false);
        if (initiate[0] != 0x60) throw Unexpected(node, index, subIndex, initiate);
        CheckMux(node, index, subIndex, initiate);

        try
        {
            byte toggle = 0;
            for (int offset = 0; offset < value.Length || value.Length == 0; offset += 7)
            {
                int n = Math.Min(7, value.Length - offset);
                bool last = offset + n >= value.Length;
                byte[] segment = new byte[8];
                segment[0] = (byte)(toggle | ((7 - n) << 1) | (last ? 1 : 0));
                value.Span.Slice(offset, n).CopyTo(segment.AsSpan(1));
                byte[] ack = await t.ExchangeAsync(segment, SdoTimeout, ct).ConfigureAwait(false);
                if ((ack[0] & 0xE0) != 0x20) throw Unexpected(node, index, subIndex, ack);
                if ((ack[0] & 0x10) != toggle)
                {
                    await AbortQuietlyAsync(node, index, subIndex, 0x0503_0000).ConfigureAwait(false);
                    throw new SdoAbortException(node, index, subIndex, 0x0503_0000);
                }

                toggle ^= 0x10;
                if (last) break;
            }
        }
        catch (Exception ex) when (ex is not (SdoAbortException or TimeoutException))
        {
            // The server's own abort and our toggle abort need no other; a timeout already sent "SDO protocol
            // timed out". Anything else, a cancel or a bad acknowledgement, leaves the server waiting: tell it.
            await AbortQuietlyAsync(node, index, subIndex, 0x0800_0000).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Reads a TPDO's COB-ID (180xh sub 1) and mapping (1A0xh) from the node and starts decoding it.</summary>
    public async Task<PdoMapping> ReadTpdoMappingAsync(int node, int pdo, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pdo, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pdo, 512);
        ushort comm = (ushort)(0x1800 + pdo - 1);
        ushort map = (ushort)(0x1A00 + pdo - 1);
        uint cobId = BinaryPrimitives.ReadUInt32LittleEndian(Pad4(await UploadAsync(node, comm, 1, ct).ConfigureAwait(false)));
        int count = (await UploadAsync(node, map, 0, ct).ConfigureAwait(false))[0];
        var entries = new List<PdoEntry>();
        for (byte i = 1; i <= count && i <= 64; i++)
        {
            entries.Add(PdoEntry.FromRaw(BinaryPrimitives.ReadUInt32LittleEndian(Pad4(await UploadAsync(node, map, i, ct).ConfigureAwait(false)))));
        }

        var mapping = new PdoMapping(node, pdo, cobId, entries);
        SetPdoMapping(mapping);
        return mapping;
    }

    /// <summary>Decodes a PDO frame with a known mapping; empty when the COB-ID is not mapped.</summary>
    public IReadOnlyList<PdoValue> DecodePdo(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.IsCanData || frame.IsExtended || !_pdoByCobId.TryGetValue(frame.Id, out PdoMapping? mapping)) return [];
        ObjectDictionary? od = _dictionaries.GetValueOrDefault(mapping.Node);
        var values = new List<PdoValue>(mapping.Entries.Count);
        int bit = 0;
        ReadOnlySpan<byte> data = frame.Data.Span;
        foreach (PdoEntry e in mapping.Entries)
        {
            if (bit + e.Bits > data.Length * 8) break;
            ObjectEntry? entry = od?.Find(e.Index, e.SubIndex);
            string name = entry?.Name ?? $"{e.Index:X4}sub{e.SubIndex}";
            string text;
            if (bit % 8 == 0 && e.Bits % 8 == 0)
            {
                byte[] raw = data.Slice(bit / 8, e.Bits / 8).ToArray();
                text = entry is not null ? CanOpenValue.Format(entry.DataType, raw) : CanOpenValue.FormatUnsigned(raw);
            }
            else
            {
                ulong v = 0;
                for (int i = 0; i < e.Bits; i++)
                {
                    int b = bit + i;
                    if ((data[b / 8] >> (b % 8) & 1) != 0) v |= 1UL << i;
                }

                text = v.ToString(CultureInfo.InvariantCulture);
            }

            values.Add(new PdoValue(mapping.Node, mapping.Pdo, e.Index, e.SubIndex, name, text));
            bit += e.Bits;
        }

        return values;
    }

    public void OnFrame(CanFrame frame)
    {
        if (!frame.IsCanData || frame.IsExtended) return;
        if (frame.Direction != FrameDirection.Rx) return;
        uint id = frame.Id;
        if (id is > CanOpen.SdoResponseBase and <= CanOpen.SdoResponseBase + CanOpen.MaxNodeId)
        {
            int node = (int)(id - CanOpen.SdoResponseBase);
            if (_sdo.TryGetValue(node, out SdoTransfer? t) && frame.Length == 8) t.Deliver(frame.Data.ToArray());
            return;
        }

        if (CanOpen.HeartbeatNode(frame) is int hbNode)
        {
            var state = (NmtState)(frame.Data.Span[0] & 0x7F);
            CanOpenNodeInfo info = _nodes.GetOrAdd(hbNode, n => new CanOpenNodeInfo(n));
            NmtState? before = info.State;
            info.LastHeartbeatNs = frame.TimestampNs;
            info.State = state;
            if (state == NmtState.BootUp) info.BootUps++;
            if (before != state || state == NmtState.BootUp) NodeChanged?.Invoke(this, info);
            return;
        }

        if (id is > CanOpen.EmergencyBase and <= CanOpen.EmergencyBase + CanOpen.MaxNodeId && frame.Length == 8
            && (_nodes.ContainsKey((int)(id - CanOpen.EmergencyBase)) || _dictionaries.ContainsKey((int)(id - CanOpen.EmergencyBase))))
        {
            // 081–0FF is shared with other traffic on mixed buses, so only nodes known from a heartbeat,
            // a boot-up or a loaded EDS count as sending emergencies.
            int node = (int)(id - CanOpen.EmergencyBase);
            ReadOnlySpan<byte> d = frame.Data.Span;
            var emcy = new CanOpenEmergency(node, BinaryPrimitives.ReadUInt16LittleEndian(d), d[2], d[3..8].ToArray());
            CanOpenNodeInfo info = _nodes.GetOrAdd(node, n => new CanOpenNodeInfo(n));
            info.LastEmergency = emcy;
            info.Emergencies++;
            Emergency?.Invoke(this, emcy);
            NodeChanged?.Invoke(this, info);
            return;
        }

        if (PdoReceived is not null && _pdoByCobId.ContainsKey(id))
        {
            IReadOnlyList<PdoValue> values = DecodePdo(frame);
            if (values.Count > 0) PdoReceived(this, values);
        }
    }

    public void Dispose()
    {
        foreach (SdoTransfer t in _sdo.Values) t.Dispose();
        _sdo.Clear();
    }

    private SdoTransfer Begin(int node, ushort index, byte subIndex)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(node, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(node, CanOpen.MaxNodeId);
        var transfer = new SdoTransfer(this, node, index, subIndex);
        if (!_sdo.TryAdd(node, transfer))
        {
            throw new InvalidOperationException($"An SDO transfer with node {node} is already running.");
        }

        return transfer;
    }

    private Task AbortAsync(int node, ushort index, byte subIndex, uint code, CancellationToken ct)
    {
        byte[] abort = new byte[8];
        abort[0] = 0x80;
        WriteMux(abort, index, subIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(abort.AsSpan(4), code);
        return _send(CanFrame.Classic(CanOpen.SdoRequestBase + (uint)node, abort), ct).AsTask();
    }

    /// <summary>Sends an abort even when the caller's token is cancelled; a failed send is not worth more than the error at hand.</summary>
    private async Task AbortQuietlyAsync(int node, ushort index, byte subIndex, uint code)
    {
        try
        {
            await AbortAsync(node, index, subIndex, code, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or TimeoutException)
        {
        }
    }

    private static void WriteMux(byte[] frame, ushort index, byte subIndex)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1), index);
        frame[3] = subIndex;
    }

    private static void CheckMux(int node, ushort index, byte subIndex, byte[] response)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(1)) != index || response[3] != subIndex)
        {
            throw new InvalidDataException($"Node {node} answered for {BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(1)):X4}sub{response[3]} instead of {index:X4}sub{subIndex}.");
        }
    }

    private static Exception Unexpected(int node, ushort index, byte subIndex, byte[] response)
    {
        if (response[0] == 0x80) return new SdoAbortException(node, index, subIndex, BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4)));
        return new InvalidDataException($"Node {node} sent an unexpected SDO response {Convert.ToHexString(response)} for {index:X4}sub{subIndex}.");
    }

    private static byte[] Pad4(byte[] value)
    {
        if (value.Length >= 4) return value;
        byte[] padded = new byte[4];
        value.CopyTo(padded, 0);
        return padded;
    }

    /// <summary>One SDO conversation with one node: one request out, one response back at a time.</summary>
    private sealed class SdoTransfer(CanOpenMaster master, int node, ushort index, byte subIndex) : IDisposable
    {
        private TaskCompletionSource<byte[]>? _pending;

        public async Task<byte[]> ExchangeAsync(byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pending, tcs);
            await master._send(CanFrame.Classic(CanOpen.SdoRequestBase + (uint)node, request), ct).ConfigureAwait(false);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(timeout);
            try
            {
                return await tcs.Task.WaitAsync(timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await master.AbortAsync(node, index, subIndex, 0x0504_0000, CancellationToken.None).ConfigureAwait(false);
                throw new TimeoutException($"Node {node} did not answer the SDO request for {index:X4}sub{subIndex} within {timeout.TotalMilliseconds:0} ms.");
            }
        }

        public void Deliver(byte[] response) => Interlocked.Exchange(ref _pending, null)?.TrySetResult(response);

        public void Dispose()
        {
            master._sdo.TryRemove(new KeyValuePair<int, SdoTransfer>(node, this));
            Interlocked.Exchange(ref _pending, null)?.TrySetCanceled();
        }
    }
}

/// <summary>CANopen data types (CiA 301 table 44) and conversions between bytes and text.</summary>
public static class CanOpenValue
{
    public const ushort Boolean = 0x0001;
    public const ushort Integer8 = 0x0002;
    public const ushort Integer16 = 0x0003;
    public const ushort Integer32 = 0x0004;
    public const ushort Unsigned8 = 0x0005;
    public const ushort Unsigned16 = 0x0006;
    public const ushort Unsigned32 = 0x0007;
    public const ushort Real32 = 0x0008;
    public const ushort VisibleString = 0x0009;
    public const ushort OctetString = 0x000A;
    public const ushort UnicodeString = 0x000B;
    public const ushort Domain = 0x000F;
    public const ushort Integer24 = 0x0010;
    public const ushort Real64 = 0x0011;
    public const ushort Integer40 = 0x0012;
    public const ushort Integer48 = 0x0013;
    public const ushort Integer56 = 0x0014;
    public const ushort Integer64 = 0x0015;
    public const ushort Unsigned24 = 0x0016;
    public const ushort Unsigned40 = 0x0018;
    public const ushort Unsigned48 = 0x0019;
    public const ushort Unsigned56 = 0x001A;
    public const ushort Unsigned64 = 0x001B;

    public static string TypeName(ushort type) => type switch
    {
        Boolean => "BOOLEAN",
        Integer8 => "INTEGER8",
        Integer16 => "INTEGER16",
        Integer24 => "INTEGER24",
        Integer32 => "INTEGER32",
        Integer40 => "INTEGER40",
        Integer48 => "INTEGER48",
        Integer56 => "INTEGER56",
        Integer64 => "INTEGER64",
        Unsigned8 => "UNSIGNED8",
        Unsigned16 => "UNSIGNED16",
        Unsigned24 => "UNSIGNED24",
        Unsigned32 => "UNSIGNED32",
        Unsigned40 => "UNSIGNED40",
        Unsigned48 => "UNSIGNED48",
        Unsigned56 => "UNSIGNED56",
        Unsigned64 => "UNSIGNED64",
        Real32 => "REAL32",
        Real64 => "REAL64",
        VisibleString => "VISIBLE_STRING",
        OctetString => "OCTET_STRING",
        UnicodeString => "UNICODE_STRING",
        Domain => "DOMAIN",
        _ => $"0x{type:X4}",
    };

    /// <summary>Size in bytes of a fixed-size type; null for strings and domains.</summary>
    public static int? Size(ushort type) => type switch
    {
        Boolean or Integer8 or Unsigned8 => 1,
        Integer16 or Unsigned16 => 2,
        Integer24 or Unsigned24 => 3,
        Integer32 or Unsigned32 or Real32 => 4,
        Integer40 or Unsigned40 => 5,
        Integer48 or Unsigned48 => 6,
        Integer56 or Unsigned56 => 7,
        Integer64 or Unsigned64 or Real64 => 8,
        _ => null,
    };

    private static bool IsSigned(ushort type) => type is Integer8 or Integer16 or Integer24 or Integer32 or Integer40 or Integer48 or Integer56 or Integer64;

    public static string Format(ushort type, ReadOnlySpan<byte> raw)
    {
        switch (type)
        {
            case VisibleString:
                return Encoding.Latin1.GetString(raw).TrimEnd('\0');
            case UnicodeString:
                return Encoding.Unicode.GetString(raw).TrimEnd('\0');
            case Real32 when raw.Length >= 4:
                return BinaryPrimitives.ReadSingleLittleEndian(raw).ToString("G7", CultureInfo.InvariantCulture);
            case Real64 when raw.Length >= 8:
                return BinaryPrimitives.ReadDoubleLittleEndian(raw).ToString("G15", CultureInfo.InvariantCulture);
            case Boolean when raw.Length >= 1:
                return raw[0] != 0 ? "true" : "false";
        }

        if (Size(type) is int size && raw.Length >= size && size <= 8)
        {
            ulong v = 0;
            for (int i = size - 1; i >= 0; i--) v = (v << 8) | raw[i];
            if (IsSigned(type))
            {
                int shift = 64 - 8 * size;
                return ((long)(v << shift) >> shift).ToString(CultureInfo.InvariantCulture);
            }

            string hex = v.ToString("X" + (size * 2).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            return $"{v.ToString(CultureInfo.InvariantCulture)} (0x{hex})";
        }

        return Convert.ToHexString(raw);
    }

    public static string FormatUnsigned(ReadOnlySpan<byte> raw)
    {
        if (raw.Length is 0 or > 8) return Convert.ToHexString(raw);
        ulong v = 0;
        for (int i = raw.Length - 1; i >= 0; i--) v = (v << 8) | raw[i];
        return v.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Turns text into bytes for a type: numbers in decimal or 0x hex for integers, plain text for strings,
    /// hex bytes for octet strings and domains. Without a known type, hex bytes are expected.
    /// </summary>
    public static byte[] Parse(ushort? type, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Trim();
        switch (type)
        {
            case VisibleString:
                return Encoding.Latin1.GetBytes(text);
            case UnicodeString:
                return Encoding.Unicode.GetBytes(text);
            case Real32:
                return BitConverter.GetBytes(float.Parse(text, CultureInfo.InvariantCulture));
            case Real64:
                return BitConverter.GetBytes(double.Parse(text, CultureInfo.InvariantCulture));
            case Boolean:
                return [(byte)(text is "1" or "true" or "TRUE" or "True" ? 1 : 0)];
            case null or OctetString or Domain:
                return Convert.FromHexString(text.Replace(" ", string.Empty, StringComparison.Ordinal));
        }

        int size = Size(type.Value) ?? throw new FormatException($"Cannot write values of type {TypeName(type.Value)}.");
        ulong value;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = ulong.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        else if (IsSigned(type.Value))
        {
            value = (ulong)long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
        else
        {
            value = ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (size < 8 && !IsSigned(type.Value) && value >> (8 * size) != 0) throw new OverflowException($"{text} does not fit {TypeName(type.Value)}.");
        byte[] bytes = new byte[size];
        for (int i = 0; i < size; i++) bytes[i] = (byte)(value >> (8 * i));
        return bytes;
    }
}
