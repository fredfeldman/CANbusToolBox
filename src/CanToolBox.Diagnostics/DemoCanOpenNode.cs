using System.Buffers.Binary;
using System.Diagnostics;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>
/// A pretend CANopen I/O node (node 5) described by samples/ctb-demo-io.eds: boot-up and heartbeat, NMT,
/// an SDO server (expedited and segmented) over its whole object dictionary, TPDO 1 with digital and analog
/// inputs (event-timed or after SYNCs, following its mapping), RPDO 1 into the digital outputs, and an
/// emergency when every output is switched on at once.
/// </summary>
public sealed class DemoCanOpenNode : IAsyncDisposable
{
    public const int NodeId = 5;
    public const string EdsResource = "CanToolBox.Diagnostics.ctb-demo-io.eds";

    /// <summary>EMCY code sent when all outputs are on: 0x2310 "continuous over-current at the outputs".</summary>
    public const ushort OverloadCode = 0x2310;

    private readonly IBusChannel _channel;
    private readonly ObjectDictionary _od;
    private readonly Dictionary<(ushort, byte), byte[]> _values = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task[] _loops;

    private NmtState _state = NmtState.PreOperational;
    private int _syncCount;
    private bool _overloaded;
    private (ushort Index, byte Sub, byte[] Data, int Offset, byte Toggle)? _upload;
    private (ushort Index, byte Sub, MemoryStream Data, int Size, byte Toggle)? _download;

    public DemoCanOpenNode(IBusChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        _od = LoadDictionary(NodeId);
        ResetValues();
        _loops =
        [
            Task.Run(() => ReadFramesAsync(_cts.Token)),
            Task.Run(() => TimerLoopAsync(_cts.Token)),
        ];
    }

    /// <summary>The demo node's object dictionary, from the embedded EDS.</summary>
    public static ObjectDictionary LoadDictionary(int nodeId = NodeId)
    {
        using Stream stream = typeof(DemoCanOpenNode).Assembly.GetManifestResourceStream(EdsResource)
            ?? throw new InvalidOperationException("The demo EDS is not embedded.");
        using var reader = new StreamReader(stream);
        return ObjectDictionary.Parse(reader, "ctb-demo-io.eds", nodeId);
    }

    public NmtState State
    {
        get
        {
            lock (_lock) return _state;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _channel.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private void ResetValues()
    {
        lock (_lock)
        {
            _values.Clear();
            foreach (ObjectEntry e in _od.Entries)
            {
                byte[] value;
                try
                {
                    value = CanOpenValue.Parse(e.DataType, e.DefaultValue ?? "0");
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    value = new byte[CanOpenValue.Size(e.DataType) ?? 0];
                }

                _values[(e.Index, e.SubIndex)] = value;
            }

            _overloaded = false;
            _upload = null;
            _download = null;
        }
    }

    private Task SendAsync(CanFrame frame, CancellationToken ct) => _channel.SendAsync(frame, ct).AsTask();

    private uint U32(ushort index, byte sub) => _values.TryGetValue((index, sub), out byte[]? v) && v.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(v) : 0;

    private int U16(ushort index, byte sub) => _values.TryGetValue((index, sub), out byte[]? v) && v.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(v) : 0;

    private int U8(ushort index, byte sub) => _values.TryGetValue((index, sub), out byte[]? v) && v.Length >= 1 ? v[0] : 0;

    /// <summary>Moves the inputs: a walking bit on the digital inputs and two slow waves on the analog inputs.</summary>
    private void UpdateInputs()
    {
        double s = _clock.Elapsed.TotalSeconds;
        _values[(0x6000, 1)] = [(byte)(1 << ((int)(s * 2) % 8))];
        byte[] a1 = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(a1, (short)(10000 * Math.Sin(s / 3)));
        _values[(0x6401, 1)] = a1;
        byte[] a2 = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(a2, (short)(2500 + 500 * Math.Cos(s / 7)));
        _values[(0x6401, 2)] = a2;
    }

    private async Task ReadFramesAsync(CancellationToken ct)
    {
        await SendAsync(CanFrame.Classic(CanOpen.HeartbeatBase + NodeId, new byte[] { 0x00 }), ct).ConfigureAwait(false);
        await foreach (CanFrame frame in _channel.Received.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (frame.Direction != FrameDirection.Rx || !frame.IsCanData || frame.IsExtended) continue;
            try
            {
                await HandleAsync(frame, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The channel closed while answering.
            }
        }
    }

    private async Task HandleAsync(CanFrame frame, CancellationToken ct)
    {
        ReadOnlySpan<byte> d = frame.Data.Span;
        if (frame.Id == CanOpen.NmtId && d.Length >= 2 && (d[1] == 0 || d[1] == NodeId))
        {
            await HandleNmtAsync((NmtCommand)d[0], ct).ConfigureAwait(false);
            return;
        }

        NmtState state = State;
        if (state == NmtState.Stopped) return;

        if (frame.Id == CanOpen.SdoRequestBase + NodeId && d.Length == 8)
        {
            byte[]? answer;
            lock (_lock) answer = AnswerSdo(d.ToArray());
            if (answer is not null) await SendAsync(CanFrame.Classic(CanOpen.SdoResponseBase + NodeId, answer), ct).ConfigureAwait(false);
            return;
        }

        if (state != NmtState.Operational) return;

        if (frame.Id == CanOpen.SyncId)
        {
            int type;
            lock (_lock)
            {
                _syncCount++;
                type = U8(0x1800, 2);
            }

            if (type is >= 1 and <= 240 && _syncCount % type == 0) await SendTpdoAsync(ct).ConfigureAwait(false);
            return;
        }

        uint rpdo;
        lock (_lock) rpdo = U32(0x1400, 1) & 0x7FF;
        if (frame.Id == rpdo) await ReceiveRpdoAsync(d.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleNmtAsync(NmtCommand command, CancellationToken ct)
    {
        NmtState before = State;
        switch (command)
        {
            case NmtCommand.Start:
                lock (_lock) _state = NmtState.Operational;
                break;
            case NmtCommand.Stop:
                lock (_lock) _state = NmtState.Stopped;
                break;
            case NmtCommand.EnterPreOperational:
                lock (_lock) _state = NmtState.PreOperational;
                break;
            case NmtCommand.ResetNode or NmtCommand.ResetCommunication:
                if (command == NmtCommand.ResetNode) ResetValues();
                lock (_lock) _state = NmtState.PreOperational;
                await SendAsync(CanFrame.Classic(CanOpen.HeartbeatBase + NodeId, new byte[] { 0x00 }), ct).ConfigureAwait(false);
                return;
            default:
                return;
        }

        // Report a change at once instead of waiting for the next heartbeat.
        if (State != before) await SendHeartbeatAsync(ct).ConfigureAwait(false);
    }

    private Task SendHeartbeatAsync(CancellationToken ct) => SendAsync(CanFrame.Classic(CanOpen.HeartbeatBase + NodeId, new[] { (byte)State }), ct);

    private async Task TimerLoopAsync(CancellationToken ct)
    {
        TimeSpan nextHeartbeat = TimeSpan.Zero;
        TimeSpan nextPdo = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
                TimeSpan now = _clock.Elapsed;
                int heartbeatMs, eventMs, type;
                NmtState state;
                lock (_lock)
                {
                    heartbeatMs = U16(0x1017, 0);
                    eventMs = U16(0x1800, 5);
                    type = U8(0x1800, 2);
                    state = _state;
                }

                if (heartbeatMs > 0 && now >= nextHeartbeat)
                {
                    nextHeartbeat = now + TimeSpan.FromMilliseconds(heartbeatMs);
                    await SendHeartbeatAsync(ct).ConfigureAwait(false);
                }

                if (state == NmtState.Operational && type >= 254 && eventMs > 0 && now >= nextPdo)
                {
                    nextPdo = now + TimeSpan.FromMilliseconds(eventMs);
                    await SendTpdoAsync(ct).ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException)
            {
                return; // the channel closed
            }
        }
    }

    private async Task SendTpdoAsync(CancellationToken ct)
    {
        uint cobId;
        byte[] data;
        lock (_lock)
        {
            cobId = U32(0x1800, 1);
            if ((cobId & 0x8000_0000) != 0) return; // PDO switched off
            UpdateInputs();
            using var pdo = new MemoryStream(8);
            int count = U8(0x1A00, 0);
            for (byte i = 1; i <= count; i++)
            {
                PdoEntry e = PdoEntry.FromRaw(U32(0x1A00, i));
                if (_values.TryGetValue((e.Index, e.SubIndex), out byte[]? v)) pdo.Write(v, 0, Math.Min(v.Length, e.Bits / 8));
            }

            data = pdo.ToArray();
        }

        if (data.Length <= 8) await SendAsync(CanFrame.Classic(cobId & 0x7FF, data), ct).ConfigureAwait(false);
    }

    private async Task ReceiveRpdoAsync(byte[] data, CancellationToken ct)
    {
        bool overloadNow;
        bool changed;
        lock (_lock)
        {
            int offset = 0;
            int count = U8(0x1600, 0);
            for (byte i = 1; i <= count; i++)
            {
                PdoEntry e = PdoEntry.FromRaw(U32(0x1600, i));
                int n = e.Bits / 8;
                if (offset + n > data.Length) break;
                if (_values.ContainsKey((e.Index, e.SubIndex))) _values[(e.Index, e.SubIndex)] = data.AsSpan(offset, n).ToArray();
                offset += n;
            }

            overloadNow = U8(0x6200, 1) == 0xFF;
            changed = overloadNow != _overloaded;
            _overloaded = overloadNow;
            _values[(0x1001, 0)] = [(byte)(overloadNow ? 0x03 : 0x00)]; // generic + current
        }

        if (changed)
        {
            byte[] emcy = new byte[8];
            BinaryPrimitives.WriteUInt16LittleEndian(emcy, overloadNow ? OverloadCode : (ushort)0);
            emcy[2] = (byte)(overloadNow ? 0x03 : 0x00);
            await SendAsync(CanFrame.Classic(CanOpen.EmergencyBase + NodeId, emcy), ct).ConfigureAwait(false);
        }
    }

    /// <summary>One SDO request in, one response out (expedited and segmented, both directions).</summary>
    private byte[]? AnswerSdo(byte[] request)
    {
        int ccs = request[0] >> 5;
        ushort index = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(1));
        byte sub = request[3];
        switch (ccs)
        {
            case 2: // initiate upload
            {
                _upload = null;
                if (Check(index, sub, read: true) is uint abort) return Abort(index, sub, abort);
                UpdateInputs();
                byte[] value = _values[(index, sub)];
                byte[] r = Response(0x40, index, sub);
                if (value.Length <= 4)
                {
                    r[0] = (byte)(0x43 | ((4 - value.Length) << 2));
                    value.CopyTo(r, 4);
                }
                else
                {
                    r[0] = 0x41;
                    BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)value.Length);
                    _upload = (index, sub, value, 0, 0);
                }

                return r;
            }

            case 3: // upload segment
            {
                if (_upload is not { } u) return Abort(index, sub, 0x0504_0001);
                if ((request[0] & 0x10) != u.Toggle)
                {
                    _upload = null;
                    return Abort(u.Index, u.Sub, 0x0503_0000);
                }

                int n = Math.Min(7, u.Data.Length - u.Offset);
                bool last = u.Offset + n >= u.Data.Length;
                byte[] r = new byte[8];
                r[0] = (byte)(u.Toggle | ((7 - n) << 1) | (last ? 1 : 0));
                u.Data.AsSpan(u.Offset, n).CopyTo(r.AsSpan(1));
                _upload = last ? null : (u.Index, u.Sub, u.Data, u.Offset + n, (byte)(u.Toggle ^ 0x10));
                return r;
            }

            case 1: // initiate download
            {
                _download = null;
                if (Check(index, sub, read: false) is uint abort) return Abort(index, sub, abort);
                bool expedited = (request[0] & 0x02) != 0;
                bool sized = (request[0] & 0x01) != 0;
                if (expedited)
                {
                    int length = sized ? 4 - ((request[0] >> 2) & 0x03) : 4;
                    return Store(index, sub, request.AsSpan(4, length).ToArray()) is uint bad ? Abort(index, sub, bad) : Response(0x60, index, sub);
                }

                int size = sized ? (int)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(4)) : -1;
                if (size > 4096) return Abort(index, sub, 0x0504_0005);
                _download = (index, sub, new MemoryStream(), size, 0);
                return Response(0x60, index, sub);
            }

            case 0: // download segment
            {
                if (_download is not { } dl) return Abort(index, sub, 0x0504_0001);
                if ((request[0] & 0x10) != dl.Toggle)
                {
                    _download = null;
                    return Abort(dl.Index, dl.Sub, 0x0503_0000);
                }

                int n = 7 - ((request[0] >> 1) & 0x07);
                dl.Data.Write(request, 1, n);
                byte[] ack = new byte[8];
                ack[0] = (byte)(0x20 | dl.Toggle);
                if ((request[0] & 0x01) != 0)
                {
                    _download = null;
                    byte[] value = dl.Data.ToArray();
                    if (dl.Size >= 0 && value.Length != dl.Size) return Abort(dl.Index, dl.Sub, 0x0607_0010);
                    if (Store(dl.Index, dl.Sub, value) is uint bad) return Abort(dl.Index, dl.Sub, bad);
                }
                else
                {
                    _download = (dl.Index, dl.Sub, dl.Data, dl.Size, (byte)(dl.Toggle ^ 0x10));
                }

                return ack;
            }

            case 4: // abort from the client
                _upload = null;
                _download = null;
                return null;
            default:
                return Abort(index, sub, 0x0504_0001);
        }
    }

    private uint? Check(ushort index, byte sub, bool read)
    {
        ObjectEntry? entry = _od.Find(index, sub);
        if (entry is null)
        {
            return _od.Entries.Any(e => e.Index == index) || _od.ObjectName(index) is not null ? 0x0609_0011u : 0x0602_0000u;
        }

        if (read && !entry.CanRead) return 0x0601_0001;
        if (!read && !entry.CanWrite) return 0x0601_0002;
        return null;
    }

    private uint? Store(ushort index, byte sub, byte[] value)
    {
        ObjectEntry entry = _od.Find(index, sub)!;
        if (CanOpenValue.Size(entry.DataType) is int size)
        {
            if (value.Length > size) return 0x0607_0012;
            if (value.Length < size) return 0x0607_0013;
        }

        _values[(index, sub)] = value;
        return null;
    }

    private static byte[] Response(byte command, ushort index, byte sub)
    {
        byte[] r = new byte[8];
        r[0] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(1), index);
        r[3] = sub;
        return r;
    }

    private static byte[] Abort(ushort index, byte sub, uint code)
    {
        byte[] r = Response(0x80, index, sub);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), code);
        return r;
    }
}
