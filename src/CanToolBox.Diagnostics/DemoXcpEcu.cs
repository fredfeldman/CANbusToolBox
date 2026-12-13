using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>
/// A pretend engine controller for trying measurement and calibration without an ECU: XCP on CAN on
/// <see cref="XcpMasterId"/>/<see cref="XcpSlaveId"/> and CCP on <see cref="CcpCroId"/>/<see cref="CcpDtoId"/>
/// (station <see cref="CcpStation"/>), over the memory samples/demo-xcp.a2l describes. Engine speed follows the
/// idle target and a slow sine, the coolant warms up at a rate the TempGain characteristic sets, and DAQ runs on a
/// 10 ms event (0) and a 100 ms event (1).
/// </summary>
public sealed class DemoXcpEcu : IAsyncDisposable
{
    public const uint XcpMasterId = 0x7F0;
    public const uint XcpSlaveId = 0x7F1;
    public const uint CcpCroId = 0x6E0;
    public const uint CcpDtoId = 0x6E1;
    public const ushort CcpStation = 0x0039;

    /// <summary>The demo's RAM: 256 bytes from here.</summary>
    public const uint RamStart = 0x2000_0000;
    public const int RamSize = 0x100;

    // Addresses, as in samples/demo-xcp.a2l.
    public const uint EngineSpeedAddress = RamStart + 0x00;   // FLOAT32 rpm
    public const uint CoolantTempAddress = RamStart + 0x04;   // UBYTE, −40 °C offset
    public const uint GearAddress = RamStart + 0x05;          // UBYTE P R N D
    public const uint CounterAddress = RamStart + 0x06;       // UWORD
    public const uint ThrottleAddress = RamStart + 0x08;      // SWORD 0.01 %
    public const uint IdleTargetAddress = RamStart + 0x10;    // UWORD rpm
    public const uint TempGainAddress = RamStart + 0x12;      // UWORD 0.01
    public const uint FanCurveAddress = RamStart + 0x14;      // 8 × UBYTE %
    public const uint RevLimitsAddress = RamStart + 0x20;     // 4 × UWORD rpm
    public const uint EcuNameAddress = RamStart + 0x30;       // 16 characters
    public const uint SpeedMapAddress = RamStart + 0x40;      // 4 × 4 UBYTE

    private const int DaqLists = 4;
    private const int CcpOdtsPerList = 8;

    private readonly IBusChannel _channel;
    private readonly byte[] _ram = new byte[RamSize];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task[] _loops;

    // XCP state.
    private bool _xcpConnected;
    private uint _xcpMta;
    private readonly List<DaqList> _xcpLists = [];
    private (int List, int Odt, int Entry) _xcpPtr;

    // CCP state.
    private bool _ccpConnected;
    private uint _ccpMta;
    private readonly DaqList[] _ccpLists = [.. Enumerable.Range(0, 2).Select(i => new DaqList { FirstPid = i * CcpOdtsPerList, Odts = [.. Enumerable.Range(0, CcpOdtsPerList).Select(_ => new List<(uint, int)>())] })];
    private (int List, int Odt, int Entry) _ccpPtr;
    private double _coolant = 20;
    private long _tick;

    public DemoXcpEcu(IBusChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        Reset();
        _loops = [Task.Run(() => ReadFramesAsync(_cts.Token)), Task.Run(() => RunAsync(_cts.Token))];
    }

    /// <summary>A copy of the ECU's RAM, for tests.</summary>
    public byte[] Memory
    {
        get
        {
            lock (_lock) return [.. _ram];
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

    private void Reset()
    {
        lock (_lock)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(Ram(IdleTargetAddress), 800);
            BinaryPrimitives.WriteUInt16LittleEndian(Ram(TempGainAddress), 100);
            byte[] fan = [0, 0, 10, 25, 40, 60, 80, 100];
            fan.CopyTo(Ram(FanCurveAddress));
            ushort[] limits = [6500, 6000, 5500, 5000];
            for (int i = 0; i < limits.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(Ram(RevLimitsAddress + (uint)(2 * i)), limits[i]);
            Encoding.ASCII.GetBytes("DEMO-ECU 1.0").CopyTo(Ram(EcuNameAddress));
            for (int i = 0; i < 16; i++) _ram[SpeedMapAddress - RamStart + i] = (byte)(20 + (5 * i));
            Step();
        }
    }

    /// <summary>One 10 ms step of the simulation; call it holding the lock.</summary>
    private void Step()
    {
        _tick++;
        double t = _clock.Elapsed.TotalSeconds;
        ushort idle = BinaryPrimitives.ReadUInt16LittleEndian(Ram(IdleTargetAddress));
        double gain = BinaryPrimitives.ReadUInt16LittleEndian(Ram(TempGainAddress)) / 100.0;
        float rpm = (float)(idle + (1200 * (1 + Math.Sin(t / 2))));
        _coolant = Math.Min(110, _coolant + (0.05 * gain));
        if (_coolant >= 95) _coolant = 85;
        BinaryPrimitives.WriteSingleLittleEndian(Ram(EngineSpeedAddress), rpm);
        Ram(CoolantTempAddress)[0] = (byte)Math.Round(_coolant + 40);
        Ram(GearAddress)[0] = (byte)((long)(t / 5) % 4);
        BinaryPrimitives.WriteUInt16LittleEndian(Ram(CounterAddress), (ushort)_tick);
        BinaryPrimitives.WriteInt16LittleEndian(Ram(ThrottleAddress), (short)(5000 + (4000 * Math.Sin(t))));
    }

    private Span<byte> Ram(uint address) => _ram.AsSpan((int)(address - RamStart));

    private static bool InRam(uint address, int length) => address >= RamStart && length >= 0 && address - RamStart + (ulong)length <= RamSize;

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var packets = new List<(uint Id, byte[] Data)>();
            lock (_lock)
            {
                Step();

                // Event 0 every 10 ms, event 1 every 100 ms.
                foreach (int ev in _tick % 10 == 0 ? new[] { 0, 1 } : new[] { 0 })
                {
                    if (_xcpConnected) Collect(_xcpLists, ev, XcpSlaveId, packets);
                    if (_ccpConnected) Collect(_ccpLists, ev, CcpDtoId, packets);
                }
            }

            foreach ((uint id, byte[] data) in packets)
            {
                await SendAsync(id, data, ct).ConfigureAwait(false);
            }
        }
    }

    private void Collect(IEnumerable<DaqList> lists, int ev, uint id, List<(uint, byte[])> packets)
    {
        foreach (DaqList list in lists)
        {
            if (!list.Running || list.Event != ev || ++list.Count % Math.Max(1, list.Prescaler) != 0) continue;
            int odts = list.LastOdt >= 0 ? list.LastOdt + 1 : list.Odts.Count;
            for (int odt = 0; odt < odts && odt < list.Odts.Count; odt++)
            {
                if (list.Odts[odt].Count == 0 && list.LastOdt < 0) continue;
                byte[] packet = new byte[8];
                packet[0] = (byte)(list.FirstPid + odt);
                int at = 1;
                foreach ((uint address, int size) in list.Odts[odt])
                {
                    if (at + size > 8 || !InRam(address, size)) break;
                    Ram(address)[..size].CopyTo(packet.AsSpan(at));
                    at += size;
                }

                packets.Add((id, packet));
            }
        }
    }

    private async Task ReadFramesAsync(CancellationToken ct)
    {
        await foreach (CanFrame frame in _channel.Received.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (frame.Direction != FrameDirection.Rx || frame.IsError || frame.IsRemote || frame.IsExtended || frame.Length == 0) continue;
            byte[] data = frame.Data.ToArray();
            byte[]? answer;
            uint answerId;
            lock (_lock)
            {
                (answer, answerId) = frame.Id switch
                {
                    XcpMasterId => (Xcp(data), XcpSlaveId),
                    CcpCroId => (Ccp(data), CcpDtoId),
                    _ => (null, 0u),
                };
            }

            if (answer is not null) await SendAsync(answerId, answer, ct).ConfigureAwait(false);
        }
    }

    private ValueTask SendAsync(uint id, byte[] data, CancellationToken ct)
    {
        byte[] padded = data.Length >= 8 ? data : [.. data, .. new byte[8 - data.Length]];
        return _channel.SendAsync(CanFrame.Classic(id, padded), ct);
    }

    // ---- XCP (Intel byte order, MAX_CTO 8, MAX_DTO 8, dynamic DAQ) ----

    private byte[]? Xcp(byte[] c)
    {
        static byte[] Ok(params byte[] data) => [0xFF, .. data];
        static byte[] Error(byte code) => [0xFE, code];
        if (!_xcpConnected && c[0] != 0xFF) return null; // silent until CONNECT
        ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(c.AsSpan(at));
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(c.AsSpan(at));
        switch (c[0])
        {
            case 0xFF: // CONNECT
                _xcpConnected = true;
                return Ok(0x05, 0x80, 8, 8, 0, 1, 1); // CAL/PAG + DAQ, Intel, byte granularity, MAX_CTO 8, MAX_DTO 8, versions
            case 0xFE: // DISCONNECT
                _xcpConnected = false;
                StopAll(_xcpLists);
                _xcpLists.Clear();
                return Ok();
            case 0xFD: // GET_STATUS
                return Ok(_xcpLists.Any(l => l.Running) ? (byte)0x40 : (byte)0, 0, 0, 0, 0);
            case 0xF6: // SET_MTA
                _xcpMta = U32(4);
                return Ok();
            case 0xF5: // UPLOAD
            {
                int n = c[1];
                if (n > 7 || !InRam(_xcpMta, n)) return Error(0x22);
                byte[] r = Ok([.. Ram(_xcpMta)[..n]]);
                _xcpMta += (uint)n;
                return r;
            }

            case 0xF4: // SHORT_UPLOAD
            {
                int n = c[1];
                uint address = U32(4);
                if (n > 7 || !InRam(address, n)) return Error(0x22);
                _xcpMta = address + (uint)n;
                return Ok([.. Ram(address)[..n]]);
            }

            case 0xF0: // DOWNLOAD
            {
                int n = c[1];
                if (n > 6 || !InRam(_xcpMta, n)) return Error(0x22);
                c.AsSpan(2, n).CopyTo(Ram(_xcpMta));
                _xcpMta += (uint)n;
                return Ok();
            }

            case 0xDA: // GET_DAQ_PROCESSOR_INFO: dynamic, prescaler, MAX_DAQ, 2 events, MIN_DAQ 0, absolute ODT numbers
                return Ok(0x03, DaqLists, 0, 2, 0, 0, 0x00);
            case 0xD6: // FREE_DAQ
                StopAll(_xcpLists);
                _xcpLists.Clear();
                return Ok();
            case 0xD5: // ALLOC_DAQ
            {
                int count = U16(2);
                if (count > DaqLists) return Error(0x30);
                for (int i = 0; i < count; i++) _xcpLists.Add(new DaqList());
                return Ok();
            }

            case 0xD4: // ALLOC_ODT
            {
                int list = U16(2);
                if (list >= _xcpLists.Count) return Error(0x22);
                for (int i = 0; i < c[4]; i++) _xcpLists[list].Odts.Add([]);
                int pid = 0;
                foreach (DaqList l in _xcpLists)
                {
                    l.FirstPid = pid;
                    pid += l.Odts.Count;
                }

                return pid > 0xFB ? Error(0x30) : Ok();
            }

            case 0xD3: // ALLOC_ODT_ENTRY
            {
                int list = U16(2);
                return list < _xcpLists.Count && c[4] < _xcpLists[list].Odts.Count ? Ok() : Error(0x22);
            }

            case 0xE2: // SET_DAQ_PTR
            {
                int list = U16(2);
                if (list >= _xcpLists.Count || c[4] >= _xcpLists[list].Odts.Count) return Error(0x22);
                _xcpPtr = (list, c[4], c[5]);
                return Ok();
            }

            case 0xE1: // WRITE_DAQ
            {
                int size = c[2];
                uint address = U32(4);
                if (size is < 1 or > 7 || !InRam(address, size)) return Error(0x22);
                List<(uint, int)> odt = _xcpLists[_xcpPtr.List].Odts[_xcpPtr.Odt];
                if (odt.Sum(e => e.Item2) + size > 7) return Error(0x2A);
                odt.Add((address, size));
                _xcpPtr.Entry++;
                return Ok();
            }

            case 0xE0: // SET_DAQ_LIST_MODE
            {
                int list = U16(2);
                if (list >= _xcpLists.Count) return Error(0x22);
                int ev = U16(4);
                if (ev > 1) return Error(0x22);
                _xcpLists[list].Event = ev;
                _xcpLists[list].Prescaler = Math.Max((byte)1, c[6]);
                return Ok();
            }

            case 0xDE: // START_STOP_DAQ_LIST
            {
                int list = U16(2);
                if (list >= _xcpLists.Count) return Error(0x22);
                DaqList l = _xcpLists[list];
                switch (c[1])
                {
                    case 0: l.Running = false; break;
                    case 1: l.Running = true; break;
                    default: l.Selected = true; break;
                }

                return Ok((byte)l.FirstPid);
            }

            case 0xDD: // START_STOP_SYNCH
                foreach (DaqList l in _xcpLists)
                {
                    if (c[1] == 0) l.Running = false;
                    else if (l.Selected) l.Running = c[1] == 1;
                    l.Selected = false;
                }

                return Ok();
            default:
                return Error(0x20);
        }
    }

    // ---- CCP 2.1 (addresses Motorola, two static DAQ lists of 8 ODTs) ----

    private byte[]? Ccp(byte[] c)
    {
        if (c.Length < 8) return null;
        byte ctr = c[1];
        byte[] Crm(byte error, params byte[] data)
        {
            byte[] r = new byte[8];
            r[0] = 0xFF;
            r[1] = error;
            r[2] = ctr;
            data.AsSpan(0, Math.Min(5, data.Length)).CopyTo(r.AsSpan(3));
            return r;
        }

        uint Be32(int at) => BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(at));
        if (c[0] == 0x01) // CONNECT: only to our station address
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(c.AsSpan(2)) != CcpStation) return null;
            _ccpConnected = true;
            return Crm(0);
        }

        if (!_ccpConnected) return null;
        switch (c[0])
        {
            case 0x1B: // GET_CCP_VERSION
                return Crm(0, 2, 1);
            case 0x07: // DISCONNECT
                if (BinaryPrimitives.ReadUInt16LittleEndian(c.AsSpan(4)) != CcpStation) return null;
                StopAll(_ccpLists);
                if (c[2] == 1) _ccpConnected = false;
                return Crm(0);
            case 0x02: // SET_MTA
                if (c[2] != 0) return Crm(0x32);
                _ccpMta = Be32(4);
                return Crm(0);
            case 0x04: // UPLOAD
            {
                int n = c[2];
                if (n is < 1 or > 5 || !InRam(_ccpMta, n)) return Crm(0x32);
                byte[] r = Crm(0, [.. Ram(_ccpMta)[..n]]);
                _ccpMta += (uint)n;
                return r;
            }

            case 0x0F: // SHORT_UP
            {
                int n = c[2];
                uint address = Be32(4);
                if (n is < 1 or > 5 || !InRam(address, n)) return Crm(0x32);
                return Crm(0, [.. Ram(address)[..n]]);
            }

            case 0x03: // DNLOAD
            {
                int n = c[2];
                if (n is < 1 or > 5 || !InRam(_ccpMta, n)) return Crm(0x32);
                c.AsSpan(3, n).CopyTo(Ram(_ccpMta));
                _ccpMta += (uint)n;
                return Crm(0, 0, (byte)(_ccpMta >> 24), (byte)(_ccpMta >> 16), (byte)(_ccpMta >> 8), (byte)_ccpMta);
            }

            case 0x14: // GET_DAQ_SIZE: clears the list
            {
                if (c[2] >= _ccpLists.Length) return Crm(0x32);
                DaqList l = _ccpLists[c[2]];
                l.Running = false;
                l.Selected = false;
                foreach (List<(uint, int)> odt in l.Odts) odt.Clear();
                return Crm(0, CcpOdtsPerList, (byte)l.FirstPid);
            }

            case 0x15: // SET_DAQ_PTR
                if (c[2] >= _ccpLists.Length || c[3] >= CcpOdtsPerList || c[4] > 6) return Crm(0x32);
                _ccpPtr = (c[2], c[3], c[4]);
                return Crm(0);
            case 0x16: // WRITE_DAQ
            {
                int size = c[2];
                uint address = Be32(4);
                if (size is not (1 or 2 or 4) || !InRam(address, size)) return Crm(0x32);
                List<(uint, int)> odt = _ccpLists[_ccpPtr.List].Odts[_ccpPtr.Odt];
                if (odt.Sum(e => e.Item2) + size > 7) return Crm(0x32);
                odt.Add((address, size));
                return Crm(0);
            }

            case 0x06: // START_STOP
            {
                if (c[3] >= _ccpLists.Length || c[4] >= CcpOdtsPerList || c[5] > 1) return Crm(0x32);
                DaqList l = _ccpLists[c[3]];
                l.LastOdt = c[4];
                l.Event = c[5];
                l.Prescaler = Math.Max(1, (int)BinaryPrimitives.ReadUInt16BigEndian(c.AsSpan(6)));
                l.Running = c[2] == 1;
                l.Selected = c[2] == 2;
                return Crm(0);
            }

            case 0x08: // START_STOP_ALL
                foreach (DaqList l in _ccpLists)
                {
                    if (c[2] == 0) l.Running = false;
                    else if (l.Selected) l.Running = true;
                }

                return Crm(0);
            default:
                return Crm(0x30);
        }
    }

    private static void StopAll(IEnumerable<DaqList> lists)
    {
        foreach (DaqList l in lists) l.Running = false;
    }

    private sealed class DaqList
    {
        public List<List<(uint Address, int Size)>> Odts { get; init; } = [];

        public int FirstPid { get; set; }

        public int Event { get; set; }

        public int Prescaler { get; set; } = 1;

        public int LastOdt { get; set; } = -1;

        public bool Running { get; set; }

        public bool Selected { get; set; }

        public long Count { get; set; }
    }
}
