using System.Diagnostics;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>
/// A pretend engine ECU for trying the diagnostic tools without a car. On its own bus node it answers
/// UDS on 7E0→7E8 (sessions, security access with <see cref="SeedKeyAlgorithms.DemoSeedKey"/>, DIDs,
/// DTCs, a routine), OBD-II on 7DF/7E0 (plus a transmission ECU on 7E9), and J1939 at address 0
/// (address claim, DM1 every second by BAM, DM2/DM3 and the VIN on request). In the programming session,
/// unlocked, it can be flashed: <see cref="FlashStart"/>–<see cref="FlashEnd"/> in 4 KB sectors, erased by
/// routine FF00, written by RequestDownload/TransferData, read by RequestUpload or ReadMemoryByAddress,
/// and checked by routine FF01. A second ECU, a body controller, uses extended addressing: requests on
/// <see cref="BodyRequestId"/> start with its address <see cref="BodyAddress"/>, and its answers on
/// <see cref="BodyResponseId"/> start with the tester's address <see cref="TesterAddress"/>.
/// </summary>
public sealed class DemoEcu : IAsyncDisposable
{
    public const string Vin = "CTBDEMO0123456789";
    public const uint RequestId = 0x7E0;
    public const uint ResponseId = 0x7E8;

    /// <summary>The body controller, reached with extended addressing.</summary>
    public const uint BodyRequestId = 0x6F1;
    public const uint BodyResponseId = 0x640;
    public const byte BodyAddress = 0x40;
    public const byte TesterAddress = 0xF1;
    public const byte J1939Address = 0x00;
    public static readonly J1939Name J1939EngineName = J1939Name.Build(identity: 12345, manufacturer: 0x7FF, function: 0, industryGroup: 0, arbitraryAddressCapable: false);

    /// <summary>The demo's flash memory: 192 KB from 0x00010000.</summary>
    public const uint FlashStart = 0x0001_0000;
    public const uint FlashEnd = 0x0004_0000;
    public const int SectorSize = 0x1000;

    /// <summary>maxNumberOfBlockLength the demo announces: 1024 data bytes per TransferData.</summary>
    public const int MaxBlockLength = 1026;

    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(5);

    private readonly IBusChannel _channel;
    private readonly IsoTpChannel _uds;
    private readonly IsoTpChannel _body;
    private byte _bodySession = 1;
    private readonly J1939Node _j1939;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _random = new();
    private readonly Dictionary<ushort, byte[]> _writable = new() { [0xF198] = Encoding.ASCII.GetBytes("WORKSHOP01"), [0x0300] = [0x01, 0x00, 0x2A, 0x00] };
    private readonly List<UdsDtc> _dtcs = [];
    private readonly List<J1939Dtc> _activeJ1939 = [];
    private readonly List<J1939Dtc> _previousJ1939 = [];
    private readonly Task[] _loops;

    private byte _session = 1;
    private bool _unlocked;
    private byte[]? _seed;
    private int _failedKeys;
    private TimeSpan _lastRequest;
    private bool _routineDone;

    // Flash memory and the transfer in progress.
    private readonly byte[] _flash = CreateFlash();
    private readonly bool[] _erased = new bool[(FlashEnd - FlashStart) / SectorSize];
    private Transfer? _transfer;
    private bool _programmed;

    public DemoEcu(IBusChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        FrameSender send = (f, ct) => _channel.SendAsync(f, ct);
        _uds = new IsoTpChannel(new IsoTpOptions { TxId = ResponseId, RxId = RequestId, Timeout = TimeSpan.FromSeconds(1) }, send);
        _body = new IsoTpChannel(
            new IsoTpOptions
            {
                TxId = BodyResponseId,
                RxId = BodyRequestId,
                Addressing = IsoTpAddressing.Extended,
                TargetAddress = TesterAddress,
                SourceAddress = BodyAddress,
                Timeout = TimeSpan.FromSeconds(1),
            },
            send);
        _j1939 = new J1939Node(send, J1939EngineName, J1939Address) { BamGap = TimeSpan.FromMilliseconds(50) };
        _j1939.MessageReceived += OnJ1939Message;
        ResetFaults();
        _loops =
        [
            Task.Run(() => ReadFramesAsync(_cts.Token)),
            Task.Run(() => ServeUdsAsync(_cts.Token)),
            Task.Run(() => ServeBodyAsync(_cts.Token)),
            Task.Run(() => J1939LoopAsync(_cts.Token)),
        ];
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

        _uds.Dispose();
        _body.Dispose();
        _j1939.Dispose();
        await _channel.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // Simulated live values, the same shape as the demo traffic.
    private double Seconds => _clock.Elapsed.TotalSeconds;

    private double Rpm => 2000 + 1500 * Math.Sin(Seconds / 2);

    private double Speed => 60 + 40 * Math.Sin(Seconds / 5);

    private void ResetFaults()
    {
        lock (_dtcs)
        {
            _dtcs.Clear();
            _dtcs.Add(new UdsDtc(0x030100, 0xAF)); // P0301-00 misfire cylinder 1, confirmed, warning lamp
            _dtcs.Add(new UdsDtc(0xC10000, 0x08)); // U0100-00 lost communication with ECM, confirmed
            _dtcs.Add(new UdsDtc(0x523400, 0x04)); // C1234-00 pending
            _activeJ1939.Clear();
            _activeJ1939.Add(new J1939Dtc(110, 0, 3, false)); // coolant temperature high
            _activeJ1939.Add(new J1939Dtc(100, 1, 1, false)); // oil pressure low
            _previousJ1939.Clear();
            _previousJ1939.Add(new J1939Dtc(190, 2, 5, false)); // engine speed erratic
        }
    }

    private async Task ReadFramesAsync(CancellationToken ct)
    {
        await foreach (CanFrame frame in _channel.Received.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (frame.Direction != FrameDirection.Rx || frame.IsError) continue;
            if (!frame.IsExtended && frame.Id == Obd.FunctionalRequestId && frame.Length >= 2)
            {
                ReadOnlySpan<byte> d = frame.Data.Span;
                int length = d[0] & 0x0F;
                if (d[0] >> 4 == 0 && length >= 1 && length < d.Length)
                {
                    byte[] request = d.Slice(1, length).ToArray();
                    if (AnswerObd(request) is { } answer) _ = SendQuietlyAsync(_uds.SendAsync(answer, ct));
                    if (AnswerTransmissionObd(request) is { } tcm) _ = SendQuietlyAsync(_channel.SendAsync(CanFrame.Classic(0x7E9, Pad([(byte)tcm.Length, .. tcm])), ct).AsTask());
                    if (request[0] == 0x3E) _lastRequest = _clock.Elapsed; // functional TesterPresent keeps the session
                }

                continue;
            }

            _uds.OnFrame(frame);
            _body.OnFrame(frame);
            _j1939.OnFrame(frame);
        }
    }

    private async Task ServeUdsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] request;
            try
            {
                request = await _uds.ReceiveAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                continue;
            }

            try
            {
                byte[]? answer = request[0] is >= 0x01 and <= 0x0A ? AnswerObd(request) : await AnswerUdsAsync(request, ct).ConfigureAwait(false);
                if (answer is not null) await _uds.SendAsync(answer, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IsoTpException or TimeoutException)
            {
                // The tester went away mid-answer; nothing to do.
            }
        }
    }

    private async Task ServeBodyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] request;
            try
            {
                request = await _body.ReceiveAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                continue;
            }

            try
            {
                if (AnswerBody(request) is { } answer) await _body.SendAsync(answer, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IsoTpException or TimeoutException)
            {
            }
        }
    }

    /// <summary>The body controller: sessions, TesterPresent, a few DIDs (one long), a reset; nothing else.</summary>
    private byte[]? AnswerBody(byte[] r)
    {
        byte sid = r[0];
        byte[] Negative(byte code) => [Uds.NegativeResponse, sid, code];
        byte sub = r.Length >= 2 ? (byte)(r[1] & 0x7F) : (byte)0;
        bool suppress = r.Length >= 2 && (r[1] & 0x80) != 0;
        byte[] positive;
        switch (sid)
        {
            case 0x10 when r.Length == 2:
                if (sub is not (1 or 3)) return Negative(0x12);
                _bodySession = sub;
                positive = [0x50, sub, 0x00, 0x32, 0x01, 0xF4];
                break;
            case 0x11 when r.Length == 2:
                _bodySession = 1;
                positive = [0x51, sub];
                break;
            case 0x3E when r.Length == 2:
                positive = [0x7E, 0x00];
                break;
            case 0x22 when r.Length == 3:
                ushort did = (ushort)((r[1] << 8) | r[2]);
                byte[]? value = did switch
                {
                    0xF186 => [_bodySession],
                    0xF187 => Encoding.ASCII.GetBytes("CTB-BODY-7"),
                    0xF190 => Encoding.ASCII.GetBytes(Vin),
                    0xF197 => Encoding.ASCII.GetBytes("Demo body controller"),
                    0x0300 => [0x01, 0x00, 0x01, 0x00], // doors: driver open, the rest closed
                    0x0301 => Enumerable.Range(0, 120).Select(i => (byte)(0xA0 + (i % 16))).ToArray(), // long: multi-frame with the address byte
                    _ => null,
                };
                if (value is null) return Negative(0x31);
                return [0x62, r[1], r[2], .. value];
            case 0x10 or 0x11 or 0x3E or 0x22:
                return Negative(0x13);
            default:
                return Negative(0x11);
        }

        return suppress ? null : positive;
    }

    private async Task<byte[]?> AnswerUdsAsync(byte[] r, CancellationToken ct)
    {
        byte sid = r[0];
        TimeSpan now = _clock.Elapsed;
        if (_session != 1 && now - _lastRequest > SessionTimeout)
        {
            _session = 1;
            _unlocked = false;
            _transfer = null;
        }

        _lastRequest = now;
        byte[] Negative(byte code) => [Uds.NegativeResponse, sid, code];
        bool suppress = r.Length >= 2 && (r[1] & 0x80) != 0 && sid is 0x10 or 0x11 or 0x3E or 0x31 or 0x85 or 0x28;
        byte sub = r.Length >= 2 ? (byte)(r[1] & 0x7F) : (byte)0;

        byte[]? positive;
        switch (sid)
        {
            case 0x10:
                if (r.Length != 2) return Negative(0x13);
                if (sub is not (1 or 2 or 3)) return Negative(0x12);
                if (sub == 2 && _session != 3) return Negative(0x22);
                if (sub != _session)
                {
                    _unlocked = false;
                    _transfer = null;
                }

                _session = sub;
                positive = [0x50, sub, 0x00, 0x32, 0x01, 0xF4]; // P2 50 ms, P2* 5000 ms
                break;
            case 0x11:
                if (r.Length != 2) return Negative(0x13);
                if (sub is not (1 or 2 or 3)) return Negative(0x12);
                _session = 1;
                _unlocked = false;
                _seed = null;
                _transfer = null;
                positive = [0x51, sub];
                break;
            case 0x3E:
                if (r.Length != 2) return Negative(0x13);
                if (sub != 0) return Negative(0x12);
                positive = [0x7E, 0x00];
                break;
            case 0x27:
                return SecurityAccess(r, Negative);
            case 0x22:
                return ReadDids(r, Negative);
            case 0x2E:
                if (r.Length < 4) return Negative(0x13);
                ushort did = (ushort)((r[1] << 8) | r[2]);
                if (!_writable.TryGetValue(did, out byte[]? old)) return Negative(0x31);
                if (_session == 1) return Negative(0x7F);
                if (!_unlocked) return Negative(0x33);
                if (r.Length - 3 != old.Length) return Negative(0x13);
                _writable[did] = r[3..];
                return [0x6E, r[1], r[2]];
            case 0x19:
                return ReadDtcInformation(r, Negative);
            case 0x14:
                if (r.Length != 4) return Negative(0x13);
                ClearFaults();
                return [0x54];
            case 0x31:
                if (r.Length < 4) return Negative(0x13);
                ushort routine = (ushort)((r[2] << 8) | r[3]);
                if (routine is 0xFF00 or 0xFF01)
                {
                    byte[]? flashAnswer = await FlashRoutineAsync(r, sub, routine, Negative, ct).ConfigureAwait(false);
                    if (flashAnswer is null || suppress) return null;
                    return flashAnswer;
                }

                if (routine != 0x0202) return Negative(0x31);
                if (_session != 3) return Negative(0x7F);
                switch (sub)
                {
                    case 1:
                        // A self test that takes a moment: tell the tester to wait.
                        await _uds.SendAsync(Negative(Uds.ResponsePending), ct).ConfigureAwait(false);
                        await Task.Delay(300, ct).ConfigureAwait(false);
                        _routineDone = true;
                        positive = [0x71, 0x01, 0x02, 0x02, 0x00];
                        break;
                    case 3:
                        if (!_routineDone) return Negative(0x24);
                        positive = [0x71, 0x03, 0x02, 0x02, 0x00, 0x01]; // passed
                        break;
                    default:
                        return Negative(0x12);
                }

                break;
            case 0x34 or 0x35:
                return RequestTransfer(r, Negative);
            case 0x36:
                return TransferData(r, Negative);
            case 0x37:
                if (_transfer is null) return Negative(0x24);
                if (_transfer.Remaining != 0) return Negative(0x24);
                if (_transfer.Download) _programmed = true;
                _transfer = null;
                return [0x77];
            case 0x23:
                return ReadMemory(r, Negative);
            case 0x85:
                if (r.Length < 2) return Negative(0x13);
                if (_session == 1) return Negative(0x7F);
                if (sub is not (1 or 2)) return Negative(0x12);
                positive = [0xC5, sub];
                break;
            case 0x28:
                if (r.Length < 3) return Negative(0x13);
                if (_session == 1) return Negative(0x7F);
                if (sub > 3) return Negative(0x12);
                positive = [0x68, sub];
                break;
            default:
                return Negative(0x11);
        }

        return suppress ? null : positive;
    }

    private static byte[] CreateFlash()
    {
        // As shipped: the first sector holds a small "application" so there is something to read back.
        byte[] flash = new byte[FlashEnd - FlashStart];
        flash.AsSpan().Fill(0xFF);
        Encoding.ASCII.GetBytes("CTB demo application 5.0.3").CopyTo(flash, 0);
        return flash;
    }

    /// <summary>Reads ALFID, address and size from <paramref name="r"/> at <paramref name="at"/>; null when malformed.</summary>
    private static (uint Address, uint Size)? ParseRange(byte[] r, int at)
    {
        if (r.Length <= at) return null;
        int addressBytes = r[at] & 0x0F;
        int sizeBytes = r[at] >> 4;
        if (addressBytes is < 1 or > 4 || sizeBytes is < 1 or > 4 || r.Length != at + 1 + addressBytes + sizeBytes) return null;
        uint address = 0;
        uint size = 0;
        for (int i = 0; i < addressBytes; i++) address = (address << 8) | r[at + 1 + i];
        for (int i = 0; i < sizeBytes; i++) size = (size << 8) | r[at + 1 + addressBytes + i];
        return (address, size);
    }

    private static bool InFlash(uint address, uint size) => size > 0 && address >= FlashStart && (ulong)address + size <= FlashEnd;

    private bool CanProgram(out byte code)
    {
        code = _session != 2 ? (byte)0x7F : !_unlocked ? (byte)0x33 : (byte)0;
        return code == 0;
    }

    private async Task<byte[]?> FlashRoutineAsync(byte[] r, byte sub, ushort routine, Func<byte, byte[]> negative, CancellationToken ct)
    {
        if (sub != 1) return negative(0x12);
        if (!CanProgram(out byte code)) return negative(code);
        if (routine == 0xFF01)
        {
            // checkProgrammingDependencies: fine once something was written since the last erase.
            return [0x71, 0x01, 0xFF, 0x01, _programmed ? (byte)0x00 : (byte)0x01];
        }

        if (ParseRange(r, 4) is not (uint address, uint size)) return negative(0x13);
        if (!InFlash(address, size)) return negative(0x31);
        await _uds.SendAsync(negative(Uds.ResponsePending), ct).ConfigureAwait(false);
        int first = (int)((address - FlashStart) / SectorSize);
        int last = (int)((address + size - 1 - FlashStart) / SectorSize);
        await Task.Delay(20 * (last - first + 1), ct).ConfigureAwait(false); // erasing takes a while
        for (int s = first; s <= last; s++)
        {
            _flash.AsSpan(s * SectorSize, SectorSize).Fill(0xFF);
            _erased[s] = true;
        }

        _programmed = false;
        _lastRequest = _clock.Elapsed;
        return [0x71, 0x01, 0xFF, 0x00, 0x00];
    }

    private byte[] RequestTransfer(byte[] r, Func<byte, byte[]> negative)
    {
        bool download = r[0] == 0x34;
        if (r.Length < 3) return negative(0x13);
        if (!CanProgram(out byte code)) return negative(code);
        if (_transfer is not null) return negative(0x22);
        if (ParseRange(r, 2) is not (uint address, uint size)) return negative(0x13);
        if (r[1] != 0x00) return negative(0x31); // no compression or encryption
        if (!InFlash(address, size)) return negative(0x31);
        if (download)
        {
            for (uint s = (address - FlashStart) / SectorSize; s <= (address + size - 1 - FlashStart) / SectorSize; s++)
            {
                if (!_erased[s]) return negative(0x70); // write only into erased sectors
            }
        }

        _transfer = new Transfer(download, address, size);
        return [(byte)(download ? 0x74 : 0x75), 0x20, MaxBlockLength >> 8, MaxBlockLength & 0xFF];
    }

    private byte[] TransferData(byte[] r, Func<byte, byte[]> negative)
    {
        if (r.Length < 2) return negative(0x13);
        Transfer? t = _transfer;
        if (t is null) return negative(0x24);
        byte counter = r[1];
        int offset = (int)(t.Address - FlashStart);
        if (counter == t.LastCounter && t.LastLength >= 0)
        {
            // The tester sent the last block again (its answer got lost): answer again, change nothing.
            return t.Download ? [0x76, counter] : [0x76, counter, .. _flash.AsSpan(offset + t.Done - t.LastLength, t.LastLength)];
        }

        if (counter != (byte)(t.LastCounter + 1)) return negative(0x73);
        int length;
        if (t.Download)
        {
            length = r.Length - 2;
            if (length == 0 || length > MaxBlockLength - 2) return negative(0x13);
            if (length > t.Remaining) return negative(0x71);
            r.AsSpan(2).CopyTo(_flash.AsSpan(offset + t.Done));
        }
        else
        {
            if (r.Length != 2) return negative(0x13);
            if (t.Remaining == 0) return negative(0x24);
            length = Math.Min(MaxBlockLength - 2, t.Remaining);
        }

        t.Done += length;
        t.LastCounter = counter;
        t.LastLength = length;
        return t.Download ? [0x76, counter] : [0x76, counter, .. _flash.AsSpan(offset + t.Done - length, length)];
    }

    private byte[] ReadMemory(byte[] r, Func<byte, byte[]> negative)
    {
        if (ParseRange(r, 1) is not (uint address, uint size)) return negative(0x13);
        if (_session == 1) return negative(0x7F);
        if (!InFlash(address, size) || size > 0xFFF - 1) return negative(0x31);
        return [0x63, .. _flash.AsSpan((int)(address - FlashStart), (int)size)];
    }

    private sealed class Transfer(bool download, uint address, uint size)
    {
        public bool Download { get; } = download;

        public uint Address { get; } = address;

        public int Size { get; } = (int)size;

        public int Done { get; set; }

        public int Remaining => Size - Done;

        public byte LastCounter { get; set; }

        public int LastLength { get; set; } = -1;
    }

    private byte[] SecurityAccess(byte[] r, Func<byte, byte[]> negative)
    {
        if (r.Length < 2) return negative(0x13);
        byte level = r[1];
        if (_session == 1) return negative(0x7F);
        if (level is not (1 or 2)) return negative(0x12);
        if (level == 1)
        {
            if (_failedKeys >= 3) return negative(0x37);
            if (_unlocked) return [0x67, 0x01, 0, 0, 0, 0];
            _seed = new byte[4];
            do _random.NextBytes(_seed);
            while (_seed.All(b => b == 0));
            return [0x67, 0x01, .. _seed];
        }

        if (_seed is null) return negative(0x24);
        byte[] expected = new SeedKeyAlgorithms.DemoSeedKey().ComputeKey(1, _seed);
        _seed = null;
        if (!r.AsSpan(2).SequenceEqual(expected))
        {
            _failedKeys++;
            return negative(_failedKeys >= 3 ? (byte)0x36 : (byte)0x35);
        }

        _failedKeys = 0;
        _unlocked = true;
        return [0x67, 0x02];
    }

    private byte[] ReadDids(byte[] r, Func<byte, byte[]> negative)
    {
        if (r.Length < 3 || (r.Length - 1) % 2 != 0) return negative(0x13);
        var answer = new List<byte> { 0x62 };
        for (int i = 1; i < r.Length; i += 2)
        {
            ushort did = (ushort)((r[i] << 8) | r[i + 1]);
            byte[]? value = ReadDid(did);
            if (value is null) continue;
            answer.Add(r[i]);
            answer.Add(r[i + 1]);
            answer.AddRange(value);
        }

        return answer.Count == 1 ? negative(0x31) : answer.ToArray();
    }

    private byte[]? ReadDid(ushort did)
    {
        if (_writable.TryGetValue(did, out byte[]? stored)) return stored;
        return did switch
        {
            0xF186 => [_session],
            0xF187 => Encoding.ASCII.GetBytes("CTB-0815-A"),
            0xF189 => Encoding.ASCII.GetBytes("SW 5.0.3"),
            0xF18A => Encoding.ASCII.GetBytes("CANbus Tool Box demo"),
            0xF18C => Encoding.ASCII.GetBytes("SN20261203-0042"),
            0xF190 => Encoding.ASCII.GetBytes(Vin),
            0xF197 => Encoding.ASCII.GetBytes("Demo engine ECU"),
            0x0100 => [(byte)((int)(Rpm * 4) >> 8), (byte)(Rpm * 4)],          // engine speed, 0.25 rpm/bit
            0x0101 => [(byte)Speed],                                           // vehicle speed, km/h
            0x0200 => Enumerable.Range(0, 300).Select(i => (byte)i).ToArray(), // a long record, to see multi-frame transfers
            _ => null,
        };
    }

    private byte[] ReadDtcInformation(byte[] r, Func<byte, byte[]> negative)
    {
        if (r.Length < 2) return negative(0x13);
        const byte availability = 0xAF;
        lock (_dtcs)
        {
            switch (r[1])
            {
                case 0x01 when r.Length == 3:
                    int count = _dtcs.Count(d => (d.Status & r[2]) != 0);
                    return [0x59, 0x01, availability, 0x01, (byte)(count >> 8), (byte)count];
                case 0x02 when r.Length == 3:
                    return [0x59, 0x02, availability, .. _dtcs.Where(d => (d.Status & r[2]) != 0).SelectMany(d => new[] { (byte)(d.Code >> 16), (byte)(d.Code >> 8), (byte)d.Code, d.Status })];
                case 0x01 or 0x02:
                    return negative(0x13);
                default:
                    return negative(0x12);
            }
        }
    }

    private void ClearFaults()
    {
        lock (_dtcs)
        {
            _dtcs.Clear();
            _activeJ1939.Clear();
        }
    }

    private byte[]? AnswerObd(byte[] r)
    {
        byte mode = r[0];
        lock (_dtcs)
        {
            switch (mode)
            {
                case 0x01 when r.Length >= 2:
                    var answer = new List<byte> { 0x41 };
                    foreach (byte pid in r.Skip(1).Take(6))
                    {
                        byte[]? value = Pid(pid);
                        if (value is null) continue;
                        answer.Add(pid);
                        answer.AddRange(value);
                    }

                    return answer.Count > 1 ? answer.ToArray() : null;
                case 0x02 when r.Length >= 3:
                    // One freeze frame, taken when the misfire was stored: 2 800 rpm at 74 km/h, 96 °C.
                    if (r[2] != 0 || !_dtcs.Any(d => d.Code == 0x030100)) return null;
                    byte[]? frozen = r[1] switch
                    {
                        0x00 => Obd.SupportedBitmap(0x00, [0x02, 0x05, 0x0C, 0x0D]),
                        0x02 => [0x03, 0x01],
                        0x05 => [96 + 40],
                        0x0C => [(2800 * 4) >> 8, (2800 * 4) & 0xFF],
                        0x0D => [74],
                        _ => null,
                    };
                    return frozen is null ? null : [0x42, r[1], r[2], .. frozen];
                case 0x03:
                    return ObdDtcs(0x43, _dtcs.Where(d => (d.Status & 0x08) != 0));
                case 0x07:
                    return ObdDtcs(0x47, _dtcs.Where(d => (d.Status & 0x04) != 0));
                case 0x0A:
                    return ObdDtcs(0x4A, _dtcs.Where(d => d.Code == 0x030100));
                case 0x04:
                    _dtcs.Clear();
                    _activeJ1939.Clear();
                    return [0x44];
                case 0x09 when r.Length >= 2:
                    return r[1] switch
                    {
                        0x00 => [0x49, 0x00, .. Obd.SupportedBitmap(0x00, [0x02, 0x0A])],
                        0x02 => [0x49, 0x02, 0x01, .. Encoding.ASCII.GetBytes(Vin)],
                        0x0A => [0x49, 0x0A, 0x01, .. Encoding.ASCII.GetBytes("ECM-EngineControl\0\0\0")],
                        _ => null,
                    };
                default:
                    return null;
            }
        }
    }

    private byte[]? Pid(byte pid)
    {
        int count = _dtcs.Count(d => (d.Status & 0x08) != 0);
        bool mil = _dtcs.Any(d => (d.Status & 0x80) != 0);
        double t = Seconds;
        return pid switch
        {
            0x00 => Obd.SupportedBitmap(0x00, [0x01, 0x04, 0x05, 0x0C, 0x0D, 0x0F, 0x11, 0x1F, 0x20]),
            0x20 => Obd.SupportedBitmap(0x20, [0x2F, 0x40]),
            0x40 => Obd.SupportedBitmap(0x40, [0x42, 0x46]),
            0x01 => [(byte)((mil ? 0x80 : 0) | count), 0x07, 0xE5, 0x00],
            0x04 => [(byte)(2.55 * (35 + 25 * Math.Sin(t / 3)))],
            0x05 => [90 + 40],
            0x0C => [(byte)((int)(Rpm * 4) >> 8), (byte)(Rpm * 4)],
            0x0D => [(byte)Speed],
            0x0F => [25 + 40],
            0x11 => [(byte)(2.55 * (50 + 50 * Math.Sin(t * 1.4)))],
            0x1F => [(byte)((int)t >> 8), (byte)t],
            0x2F => [(byte)(2.55 * 63)],
            0x42 => [(14_100 >> 8) & 0xFF, 14_100 & 0xFF],
            0x46 => [18 + 40],
            _ => null,
        };
    }

    private static byte[] ObdDtcs(byte answer, IEnumerable<UdsDtc> dtcs)
    {
        byte[] codes = dtcs.SelectMany(d => new[] { (byte)(d.Code >> 16), (byte)(d.Code >> 8) }).ToArray();
        return [answer, (byte)(codes.Length / 2), .. codes];
    }

    /// <summary>A second, simpler ECU: the transmission, answering from 7E9 in single frames.</summary>
    private byte[]? AnswerTransmissionObd(byte[] r) => r switch
    {
        [0x01, 0x00, ..] => [0x41, 0x00, .. Obd.SupportedBitmap(0x00, [0x0D])],
        [0x01, 0x0D, ..] => [0x41, 0x0D, (byte)Speed],
        [0x03] => [0x43, 0x01, 0x07, 0x00], // P0700: transmission control system
        [0x04] => [0x44],
        _ => null,
    };

    private async Task J1939LoopAsync(CancellationToken ct)
    {
        await SendQuietlyAsync(_j1939.ClaimAddressAsync(ct)).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            byte[] dm1;
            lock (_dtcs) dm1 = J1939Dm.Build(_activeJ1939.Count > 0 ? (byte)0x04 : (byte)0x00, _activeJ1939.ToList()); // amber lamp while faults are active
            await SendQuietlyAsync(_j1939.SendAsync(J1939Dm.Dm1, dm1, J1939Node.Global, 6, ct)).ConfigureAwait(false);
        }
    }

    private void OnJ1939Message(object? sender, J1939Message m)
    {
        if (m.Pgn != J1939Node.RequestPgn || m.Data.Length < 3) return;
        uint pgn = (uint)(m.Data[0] | (m.Data[1] << 8) | (m.Data[2] << 16));
        byte to = m.Destination == J1939Node.Global ? J1939Node.Global : m.Source;
        byte[]? answer;
        lock (_dtcs)
        {
            switch (pgn)
            {
                case J1939Dm.Dm2:
                    answer = J1939Dm.Build(0x00, _previousJ1939.ToList());
                    break;
                case J1939Dm.Dm3:
                    _previousJ1939.Clear();
                    answer = null; // a real ECU sends an acknowledgement (PGN 59392); not modelled
                    break;
                case 0xFEEC:
                    answer = Encoding.ASCII.GetBytes(Vin + "*");
                    break;
                default:
                    answer = null;
                    break;
            }
        }

        if (answer is not null) _ = SendQuietlyAsync(_j1939.SendAsync(pgn, Pad(answer), to, 6, _cts.Token));
    }

    private static byte[] Pad(byte[] data) => data.Length >= 8 ? data : [.. data, .. Enumerable.Repeat((byte)0xFF, 8 - data.Length)];

    private static async Task SendQuietlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IsoTpException or TimeoutException or IOException or ObjectDisposedException)
        {
        }
    }
}
