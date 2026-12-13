using System.Buffers.Binary;
using System.Globalization;
using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>An XCP or CCP command the ECU refused or did not answer.</summary>
public sealed class CalibrationException(string message, byte? errorCode = null) : Exception(message)
{
    /// <summary>The protocol's error code, or null for a timeout or a local problem.</summary>
    public byte? ErrorCode { get; } = errorCode;
}

/// <summary>Where the master sends commands (CRO) and the ECU answers (DTO), and how long to wait.</summary>
public sealed record CalibrationOptions
{
    /// <summary>Master to ECU: XCP CAN_ID_MASTER, CCP CRO.</summary>
    public uint CommandId { get; init; }

    /// <summary>ECU to master: XCP CAN_ID_SLAVE, CCP DTO.</summary>
    public uint ResponseId { get; init; }

    public bool CommandExtended { get; init; }

    public bool ResponseExtended { get; init; }

    /// <summary>How long to wait for each answer (XCP t1).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Pad command frames to 8 bytes (CCP always does; many XCP slaves need MAX_DLC_REQUIRED).</summary>
    public bool PadTo8 { get; init; } = true;

    /// <summary>CCP station address.</summary>
    public ushort StationAddress { get; init; }
}

/// <summary>Part of an object a DAQ list carries: bytes <see cref="Offset"/>.. of entry <see cref="Entry"/>.</summary>
public sealed record DaqElement(int Entry, int Offset, int Size, uint Address, byte Extension);

/// <summary>One cycle of DAQ data: the bytes of every entry, as the ECU sent them in one go.</summary>
public sealed record DaqSample(long TimestampNs, IReadOnlyList<byte[]> Entries);

/// <summary>A memory area to measure by DAQ.</summary>
public sealed record DaqEntry(uint Address, byte Extension, int Size);

/// <summary>Measurement and calibration over CAN: read and write ECU memory, and have the ECU send values by DAQ.</summary>
public interface ICalibrationClient : IFrameSink, IDisposable
{
    /// <summary>"XCP" or "CCP".</summary>
    string Protocol { get; }

    bool IsConnected { get; }

    /// <summary>What the ECU said about itself on connecting.</summary>
    string Description { get; }

    /// <summary>Raised from the receiving thread for every complete DAQ cycle.</summary>
    event EventHandler<DaqSample>? DaqReceived;

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    Task<byte[]> ReadAsync(uint address, byte extension, int length, CancellationToken cancellationToken = default);

    Task WriteAsync(uint address, byte extension, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Sets up one DAQ list with <paramref name="entries"/> on <paramref name="eventChannel"/> and starts it.</summary>
    Task StartDaqAsync(IReadOnlyList<DaqEntry> entries, int eventChannel, int prescaler = 1, CancellationToken cancellationToken = default);

    Task StopDaqAsync(CancellationToken cancellationToken = default);
}

/// <summary>Sending commands, waiting for answers and assembling DAQ cycles, for XCP and CCP alike.</summary>
public abstract class CalibrationClientBase : ICalibrationClient
{
    private readonly FrameSender _send;
    private readonly Channel<byte[]> _responses = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _daqLock = new();
    private DaqPlan? _daq;
    private byte[][]? _cycle;

    protected CalibrationClientBase(CalibrationOptions options, FrameSender send)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        _send = send;
    }

    public CalibrationOptions Options { get; }

    public abstract string Protocol { get; }

    public bool IsConnected { get; protected set; }

    public string Description { get; protected set; } = string.Empty;

    public event EventHandler<DaqSample>? DaqReceived;

    /// <summary>Event and service messages from the ECU, as text.</summary>
    public event EventHandler<string>? Notice;

    public abstract Task ConnectAsync(CancellationToken cancellationToken = default);

    public abstract Task DisconnectAsync(CancellationToken cancellationToken = default);

    public abstract Task<byte[]> ReadAsync(uint address, byte extension, int length, CancellationToken cancellationToken = default);

    public abstract Task WriteAsync(uint address, byte extension, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    public abstract Task StartDaqAsync(IReadOnlyList<DaqEntry> entries, int eventChannel, int prescaler = 1, CancellationToken cancellationToken = default);

    public abstract Task StopDaqAsync(CancellationToken cancellationToken = default);

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Direction != FrameDirection.Rx || frame.IsRemote || frame.IsError || frame.Id != Options.ResponseId || frame.IsExtended != Options.ResponseExtended || frame.Length == 0) return;
        byte[] data = frame.Data.ToArray();
        switch (Classify(data))
        {
            case PacketKind.Response:
                _responses.Writer.TryWrite(data);
                break;
            case PacketKind.Notice:
                Notice?.Invoke(this, DescribeNotice(data));
                break;
            default:
                OnDaq(data, frame.TimestampNs);
                break;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing) _gate.Dispose();
    }

    protected enum PacketKind
    {
        Response,
        Notice,
        Daq,
    }

    protected abstract PacketKind Classify(byte[] packet);

    protected abstract string DescribeNotice(byte[] packet);

    /// <summary>Sends a command and returns the first answer <paramref name="isAnswer"/> accepts.</summary>
    protected async Task<byte[]> TransactAsync(byte[] command, Func<byte[], bool> isAnswer, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (_responses.Reader.TryRead(out _))
            {
                // Late answers to an earlier command that timed out.
            }

            byte[] payload = command;
            if (Options.PadTo8 && payload.Length < 8)
            {
                payload = new byte[8];
                command.CopyTo(payload, 0);
            }

            await _send(CanFrame.Classic(Options.CommandId, payload, Options.CommandExtended), ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Options.Timeout);
            try
            {
                while (true)
                {
                    byte[] answer = await _responses.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                    if (isAnswer(answer)) return answer;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new CalibrationException(string.Create(CultureInfo.InvariantCulture, $"{Protocol}: no answer to command 0x{command[0]:X2} within {Options.Timeout.TotalMilliseconds:0} ms."));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts assembling DAQ cycles of <paramref name="plan"/>.</summary>
    protected void BeginDaq(DaqPlan plan)
    {
        lock (_daqLock)
        {
            _daq = plan;
            _cycle = null;
        }
    }

    protected void EndDaq()
    {
        lock (_daqLock)
        {
            _daq = null;
            _cycle = null;
        }
    }

    private void OnDaq(byte[] packet, long timestampNs)
    {
        DaqSample? sample = null;
        lock (_daqLock)
        {
            if (_daq is not { } plan) return;
            int odt = packet[0] - plan.FirstPid;
            if (odt < 0 || odt >= plan.Odts.Count) return;
            if (odt == 0 || _cycle is null) _cycle = [.. plan.EntrySizes.Select(s => new byte[s])];
            int at = 1;
            foreach (DaqElement e in plan.Odts[odt])
            {
                if (at + e.Size > packet.Length) return;
                packet.AsSpan(at, e.Size).CopyTo(_cycle[e.Entry].AsSpan(e.Offset));
                at += e.Size;
            }

            if (odt == plan.Odts.Count - 1)
            {
                sample = new DaqSample(timestampNs, _cycle);
                _cycle = null;
            }
        }

        if (sample is not null) DaqReceived?.Invoke(this, sample);
    }

    /// <summary>How the entries are spread over ODTs, and the PID of the first.</summary>
    protected sealed record DaqPlan(IReadOnlyList<IReadOnlyList<DaqElement>> Odts, IReadOnlyList<int> EntrySizes, int FirstPid);

    /// <summary>
    /// Packs entries into ODTs of <paramref name="odtBytes"/> data bytes, splitting an entry into elements of the
    /// <paramref name="elementSizes"/> the protocol allows (largest first) so that none crosses an ODT.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<DaqElement>> Pack(IReadOnlyList<DaqEntry> entries, int odtBytes, IReadOnlyList<int> elementSizes)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(elementSizes);
        var odts = new List<IReadOnlyList<DaqElement>>();
        var current = new List<DaqElement>();
        int used = 0;
        for (int entry = 0; entry < entries.Count; entry++)
        {
            DaqEntry e = entries[entry];
            int offset = 0;
            while (offset < e.Size)
            {
                int left = e.Size - offset;
                int room = odtBytes - used;
                int size = elementSizes.Where(s => s <= left && s <= room).DefaultIfEmpty(0).Max();
                if (size == 0)
                {
                    // Nothing fits in what is left of this ODT: start the next one.
                    odts.Add(current);
                    current = [];
                    used = 0;
                    continue;
                }

                current.Add(new DaqElement(entry, offset, size, e.Address + (uint)offset, e.Extension));
                offset += size;
                used += size;
            }
        }

        if (current.Count > 0) odts.Add(current);
        return odts;
    }
}

/// <summary>An XCP on CAN master (ASAM MCD-1 XCP 1.x): connect, upload, download and dynamic DAQ.</summary>
public sealed class XcpClient(CalibrationOptions options, FrameSender send) : CalibrationClientBase(options, send)
{
    private const byte Connect = 0xFF;
    private const byte Disconnect = 0xFE;
    private const byte SetMta = 0xF6;
    private const byte Upload = 0xF5;
    private const byte Download = 0xF0;
    private const byte SetDaqPtr = 0xE2;
    private const byte WriteDaq = 0xE1;
    private const byte SetDaqListMode = 0xE0;
    private const byte StartStopDaqList = 0xDE;
    private const byte StartStopSynch = 0xDD;
    private const byte GetDaqProcessorInfo = 0xDA;
    private const byte FreeDaq = 0xD6;
    private const byte AllocDaq = 0xD5;
    private const byte AllocOdt = 0xD4;
    private const byte AllocOdtEntry = 0xD3;

    private bool _bigEndian;
    private int _maxCto = 8;
    private int _maxDto = 8;

    public override string Protocol => "XCP";

    /// <summary>The RESOURCE byte of CONNECT: 0x01 calibration, 0x04 DAQ, 0x08 STIM, 0x10 programming.</summary>
    public byte Resources { get; private set; }

    public static string ErrorName(byte code) => code switch
    {
        0x00 => "ERR_CMD_SYNCH",
        0x10 => "ERR_CMD_BUSY",
        0x11 => "ERR_DAQ_ACTIVE",
        0x12 => "ERR_PGM_ACTIVE",
        0x20 => "ERR_CMD_UNKNOWN",
        0x21 => "ERR_CMD_SYNTAX",
        0x22 => "ERR_OUT_OF_RANGE",
        0x23 => "ERR_WRITE_PROTECTED",
        0x24 => "ERR_ACCESS_DENIED",
        0x25 => "ERR_ACCESS_LOCKED",
        0x26 => "ERR_PAGE_NOT_VALID",
        0x27 => "ERR_MODE_NOT_VALID",
        0x28 => "ERR_SEGMENT_NOT_VALID",
        0x29 => "ERR_SEQUENCE",
        0x2A => "ERR_DAQ_CONFIG",
        0x30 => "ERR_MEMORY_OVERFLOW",
        0x31 => "ERR_GENERIC",
        0x32 => "ERR_VERIFY",
        _ => string.Create(CultureInfo.InvariantCulture, $"error 0x{code:X2}"),
    };

    public override async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        byte[] r = await CommandAsync([Connect, 0x00], cancellationToken).ConfigureAwait(false);
        if (r.Length < 8) throw new CalibrationException("XCP: CONNECT answer too short.");
        Resources = r[1];
        byte comm = r[2];
        _bigEndian = (comm & 0x01) != 0;
        if ((comm & 0x06) != 0) throw new CalibrationException("XCP: the ECU addresses words, not bytes; this tool needs byte granularity.");
        _maxCto = Math.Max(8, (int)r[3]);
        _maxDto = Math.Max(8, (int)U16(r, 4));
        IsConnected = true;
        Description = string.Create(CultureInfo.InvariantCulture,
            $"XCP {r[6]}.{r[7]}, {(_bigEndian ? "Motorola" : "Intel")} byte order, MAX_CTO {_maxCto}, MAX_DTO {_maxDto}, {ResourceText(Resources)}");
    }

    public override async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected) return;
        try
        {
            await CommandAsync([Disconnect], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            IsConnected = false;
            EndDaq();
        }
    }

    public override async Task<byte[]> ReadAsync(uint address, byte extension, int length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        RequireConnected();
        byte[] result = new byte[length];
        if (length == 0) return result;
        await CommandAsync(Mta(address, extension), cancellationToken).ConfigureAwait(false);
        int done = 0;
        while (done < length)
        {
            int n = Math.Min(_maxCto - 1, length - done);
            byte[] r = await CommandAsync([Upload, (byte)n], cancellationToken).ConfigureAwait(false);
            if (r.Length < 1 + n) throw new CalibrationException("XCP: UPLOAD answer too short.");
            r.AsSpan(1, n).CopyTo(result.AsSpan(done));
            done += n;
        }

        return result;
    }

    public override async Task WriteAsync(uint address, byte extension, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        RequireConnected();
        if (data.Length == 0) return;
        await CommandAsync(Mta(address, extension), cancellationToken).ConfigureAwait(false);
        int done = 0;
        while (done < data.Length)
        {
            int n = Math.Min(_maxCto - 2, data.Length - done);
            byte[] command = new byte[2 + n];
            command[0] = Download;
            command[1] = (byte)n;
            data.Span.Slice(done, n).CopyTo(command.AsSpan(2));
            await CommandAsync(command, cancellationToken).ConfigureAwait(false);
            done += n;
        }
    }

    public override async Task StartDaqAsync(IReadOnlyList<DaqEntry> entries, int eventChannel, int prescaler = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) throw new ArgumentException("Nothing to measure.", nameof(entries));
        RequireConnected();
        if ((Resources & 0x04) == 0) throw new CalibrationException("XCP: the ECU has no DAQ.");
        byte[] info = await CommandAsync([GetDaqProcessorInfo], cancellationToken).ConfigureAwait(false);
        if (info.Length < 8) throw new CalibrationException("XCP: GET_DAQ_PROCESSOR_INFO answer too short.");
        if ((info[1] & 0x01) == 0) throw new CalibrationException("XCP: the ECU has static DAQ lists only; this tool configures dynamic ones.");
        if ((info[7] >> 6) != 0) throw new CalibrationException("XCP: the ECU's DAQ packets do not use absolute ODT numbers.");
        ushort list = info[6]; // MIN_DAQ: the first dynamic list

        var odts = Pack(entries, _maxDto - 1, [8, 4, 2, 1]);
        await CommandAsync([FreeDaq], cancellationToken).ConfigureAwait(false);
        await CommandAsync([AllocDaq, 0, .. U16Bytes(1)], cancellationToken).ConfigureAwait(false);
        await CommandAsync([AllocOdt, 0, .. U16Bytes(list), (byte)odts.Count], cancellationToken).ConfigureAwait(false);
        for (int odt = 0; odt < odts.Count; odt++)
        {
            await CommandAsync([AllocOdtEntry, 0, .. U16Bytes(list), (byte)odt, (byte)odts[odt].Count], cancellationToken).ConfigureAwait(false);
        }

        for (int odt = 0; odt < odts.Count; odt++)
        {
            await CommandAsync([SetDaqPtr, 0, .. U16Bytes(list), (byte)odt, 0], cancellationToken).ConfigureAwait(false);
            foreach (DaqElement e in odts[odt])
            {
                await CommandAsync([WriteDaq, 0xFF, (byte)e.Size, e.Extension, .. U32Bytes(e.Address)], cancellationToken).ConfigureAwait(false);
            }
        }

        await CommandAsync([SetDaqListMode, 0x00, .. U16Bytes(list), .. U16Bytes((ushort)eventChannel), (byte)Math.Clamp(prescaler, 1, 255), 0], cancellationToken).ConfigureAwait(false);
        byte[] selected = await CommandAsync([StartStopDaqList, 0x02, .. U16Bytes(list)], cancellationToken).ConfigureAwait(false);
        BeginDaq(new DaqPlan(odts, [.. entries.Select(e => e.Size)], selected.Length > 1 ? selected[1] : 0));
        await CommandAsync([StartStopSynch, 0x01], cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopDaqAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected) return;
        try
        {
            await CommandAsync([StartStopSynch, 0x00], cancellationToken).ConfigureAwait(false);
            await CommandAsync([FreeDaq], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndDaq();
        }
    }

    protected override PacketKind Classify(byte[] packet) => packet[0] switch
    {
        0xFF or 0xFE => PacketKind.Response,
        0xFD or 0xFC => PacketKind.Notice,
        _ => PacketKind.Daq,
    };

    protected override string DescribeNotice(byte[] packet) => packet[0] == 0xFD
        ? string.Create(CultureInfo.InvariantCulture, $"XCP event 0x{(packet.Length > 1 ? packet[1] : 0):X2}")
        : string.Create(CultureInfo.InvariantCulture, $"XCP service request 0x{(packet.Length > 1 ? packet[1] : 0):X2}");

    private async Task<byte[]> CommandAsync(byte[] command, CancellationToken ct)
    {
        byte[] r = await TransactAsync(command, a => a[0] is 0xFF or 0xFE, ct).ConfigureAwait(false);
        if (r[0] == 0xFE)
        {
            byte code = r.Length > 1 ? r[1] : (byte)0x31;
            throw new CalibrationException(string.Create(CultureInfo.InvariantCulture, $"XCP: command 0x{command[0]:X2} refused: {ErrorName(code)}"), code);
        }

        return r;
    }

    private byte[] Mta(uint address, byte extension) => [SetMta, 0, 0, extension, .. U32Bytes(address)];

    private byte[] U16Bytes(ushort v)
    {
        byte[] b = new byte[2];
        if (_bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v);
        else BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        return b;
    }

    private byte[] U32Bytes(uint v)
    {
        byte[] b = new byte[4];
        if (_bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v);
        else BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private ushort U16(byte[] b, int at) => _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));

    private void RequireConnected()
    {
        if (!IsConnected) throw new CalibrationException("XCP: not connected.");
    }

    private static string ResourceText(byte r)
    {
        var parts = new List<string>();
        if ((r & 0x01) != 0) parts.Add("calibration");
        if ((r & 0x04) != 0) parts.Add("DAQ");
        if ((r & 0x08) != 0) parts.Add("STIM");
        if ((r & 0x10) != 0) parts.Add("programming");
        return parts.Count == 0 ? "no resources" : string.Join(", ", parts);
    }
}

/// <summary>A CCP 2.1 master (CAN Calibration Protocol): connect by station address, upload, download and DAQ lists.</summary>
public sealed class CcpClient(CalibrationOptions options, FrameSender send) : CalibrationClientBase(options, send)
{
    private const byte Connect = 0x01;
    private const byte SetMta = 0x02;
    private const byte Dnload = 0x03;
    private const byte Upload = 0x04;
    private const byte StartStop = 0x06;
    private const byte Disconnect = 0x07;
    private const byte StartStopAll = 0x08;
    private const byte GetDaqSize = 0x14;
    private const byte SetDaqPtr = 0x15;
    private const byte WriteDaq = 0x16;
    private const byte GetCcpVersion = 0x1B;

    private byte _counter;

    public override string Protocol => "CCP";

    public static string ErrorName(byte code) => code switch
    {
        0x01 => "DAQ processor overload",
        0x10 => "command processor busy",
        0x11 => "DAQ processor busy",
        0x12 => "internal timeout",
        0x13 => "key request",
        0x14 => "session status request",
        0x20 => "cold start request",
        0x21 => "calibration data initialisation request",
        0x22 => "DAQ list initialisation request",
        0x23 => "code update request",
        0x30 => "unknown command",
        0x31 => "command syntax",
        0x32 => "parameter out of range",
        0x33 => "access denied",
        0x34 => "overload",
        0x35 => "access locked",
        0x36 => "resource not available",
        _ => string.Create(CultureInfo.InvariantCulture, $"error 0x{code:X2}"),
    };

    public override async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ushort station = Options.StationAddress;
        await CommandAsync(Connect, [(byte)station, (byte)(station >> 8)], cancellationToken).ConfigureAwait(false);
        IsConnected = true;
        string version = "2.1";
        try
        {
            byte[] v = await CommandAsync(GetCcpVersion, [2, 1], cancellationToken).ConfigureAwait(false);
            version = string.Create(CultureInfo.InvariantCulture, $"{v[3]}.{v[4]}");
        }
        catch (CalibrationException)
        {
            // GET_CCP_VERSION is optional.
        }

        Description = string.Create(CultureInfo.InvariantCulture, $"CCP {version}, station 0x{station:X4}");
    }

    public override async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected) return;
        try
        {
            ushort station = Options.StationAddress;
            await CommandAsync(Disconnect, [1, 0, (byte)station, (byte)(station >> 8)], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            IsConnected = false;
            EndDaq();
        }
    }

    public override async Task<byte[]> ReadAsync(uint address, byte extension, int length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        RequireConnected();
        byte[] result = new byte[length];
        if (length == 0) return result;
        await CommandAsync(SetMta, [0, extension, .. Be32(address)], cancellationToken).ConfigureAwait(false);
        for (int done = 0; done < length;)
        {
            int n = Math.Min(5, length - done);
            byte[] r = await CommandAsync(Upload, [(byte)n], cancellationToken).ConfigureAwait(false);
            r.AsSpan(3, n).CopyTo(result.AsSpan(done));
            done += n;
        }

        return result;
    }

    public override async Task WriteAsync(uint address, byte extension, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        RequireConnected();
        if (data.Length == 0) return;
        await CommandAsync(SetMta, [0, extension, .. Be32(address)], cancellationToken).ConfigureAwait(false);
        for (int done = 0; done < data.Length;)
        {
            int n = Math.Min(5, data.Length - done);
            await CommandAsync(Dnload, [(byte)n, .. data.Span.Slice(done, n)], cancellationToken).ConfigureAwait(false);
            done += n;
        }
    }

    public override async Task StartDaqAsync(IReadOnlyList<DaqEntry> entries, int eventChannel, int prescaler = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) throw new ArgumentException("Nothing to measure.", nameof(entries));
        RequireConnected();
        const byte list = 0;
        byte[] size = await CommandAsync(GetDaqSize, [list, 0, .. Be32(Options.ResponseId | (Options.ResponseExtended ? 0x8000_0000u : 0))], cancellationToken).ConfigureAwait(false);
        int available = size[3];
        var odts = Pack(entries, 7, [4, 2, 1]);
        if (odts.Count > available)
        {
            throw new CalibrationException(string.Create(CultureInfo.InvariantCulture, $"CCP: the values need {odts.Count} ODTs and DAQ list 0 has {available}."));
        }

        for (int odt = 0; odt < odts.Count; odt++)
        {
            for (int element = 0; element < odts[odt].Count; element++)
            {
                DaqElement e = odts[odt][element];
                await CommandAsync(SetDaqPtr, [list, (byte)odt, (byte)element], cancellationToken).ConfigureAwait(false);
                await CommandAsync(WriteDaq, [(byte)e.Size, e.Extension, .. Be32(e.Address)], cancellationToken).ConfigureAwait(false);
            }
        }

        ushort pre = (ushort)Math.Clamp(prescaler, 1, ushort.MaxValue);
        BeginDaq(new DaqPlan(odts, [.. entries.Select(e => e.Size)], size[4]));
        await CommandAsync(StartStop, [1, list, (byte)(odts.Count - 1), (byte)eventChannel, (byte)(pre >> 8), (byte)pre], cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopDaqAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected) return;
        try
        {
            await CommandAsync(StartStopAll, [0], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndDaq();
        }
    }

    protected override PacketKind Classify(byte[] packet) => packet[0] switch
    {
        0xFF => PacketKind.Response,
        0xFE => PacketKind.Notice,
        _ => PacketKind.Daq,
    };

    protected override string DescribeNotice(byte[] packet) =>
        "CCP event: " + ErrorName(packet.Length > 1 ? packet[1] : (byte)0);

    private async Task<byte[]> CommandAsync(byte command, byte[] parameters, CancellationToken ct)
    {
        byte ctr = unchecked(++_counter);
        byte[] cro = new byte[8];
        cro[0] = command;
        cro[1] = ctr;
        parameters.AsSpan(0, Math.Min(6, parameters.Length)).CopyTo(cro.AsSpan(2));
        byte[] r = await TransactAsync(cro, a => a.Length >= 3 && a[2] == ctr, ct).ConfigureAwait(false);
        if (r.Length < 8) Array.Resize(ref r, 8);
        if (r[1] != 0)
        {
            throw new CalibrationException(string.Create(CultureInfo.InvariantCulture, $"CCP: command 0x{command:X2} refused: {ErrorName(r[1])}"), r[1]);
        }

        return r;
    }

    private static byte[] Be32(uint v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    private void RequireConnected()
    {
        if (!IsConnected) throw new CalibrationException("CCP: not connected.");
    }
}

/// <summary>A value read from the ECU, with its A2L description.</summary>
public sealed record A2lValue(A2lObject Object, double[] Values, string Text)
{
    public double Value => Values.Length > 0 ? Values[0] : double.NaN;
}

/// <summary>One DAQ or polling cycle: the physical value of each measured object.</summary>
public sealed record MeasurementSample(long TimestampNs, IReadOnlyList<A2lValue> Values);

/// <summary>
/// Measurement and calibration by name: an A2L file and an XCP or CCP client together. Reads and writes
/// measurements and characteristics with their conversions, and measures by DAQ (or by polling, when the ECU has
/// no DAQ or <c>poll</c> is asked for).
/// </summary>
public sealed class CalibrationSession : IAsyncDisposable
{
    private readonly object _lock = new();
    private IReadOnlyList<A2lObject> _measured = [];
    private CancellationTokenSource? _polling;
    private Task? _pollTask;

    public CalibrationSession(A2lFile a2l, ICalibrationClient client)
    {
        ArgumentNullException.ThrowIfNull(a2l);
        ArgumentNullException.ThrowIfNull(client);
        A2l = a2l;
        Client = client;
        Client.DaqReceived += OnDaq;
    }

    public A2lFile A2l { get; }

    public ICalibrationClient Client { get; }

    /// <summary>Raised for every cycle of values while measuring.</summary>
    public event EventHandler<MeasurementSample>? Sample;

    public bool IsMeasuring { get; private set; }

    /// <summary>Whether the running measurement polls (true) or uses DAQ (false).</summary>
    public bool IsPolling { get; private set; }

    /// <summary>Makes a client for the connection the A2L describes (XCP first, CCP when it has only that), or the one asked for.</summary>
    public static ICalibrationClient CreateClient(A2lFile a2l, FrameSender send, bool? ccp = null, CalibrationOptions? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(a2l);
        bool useCcp = ccp ?? (a2l.Xcp is null && a2l.Ccp is not null);
        CalibrationOptions options = overrides ?? new CalibrationOptions();
        if (useCcp)
        {
            if (overrides is null)
            {
                A2lCcp c = a2l.Ccp ?? throw new CalibrationException("The A2L has no CCP connection (IF_DATA ASAP1B_CCP); give the CRO and DTO IDs.");
                options = options with { CommandId = c.CroId, ResponseId = c.DtoId, CommandExtended = c.CroExtended, ResponseExtended = c.DtoExtended, StationAddress = c.StationAddress };
            }

            return new CcpClient(options, send);
        }

        if (overrides is null)
        {
            A2lXcpOnCan x = a2l.Xcp ?? throw new CalibrationException("The A2L has no XCP on CAN connection (IF_DATA XCP … XCP_ON_CAN); give the CAN IDs.");
            options = options with { CommandId = x.MasterId, ResponseId = x.SlaveId, CommandExtended = x.MasterExtended, ResponseExtended = x.SlaveExtended };
        }

        return new XcpClient(options, send);
    }

    public A2lObject Find(string name) => A2l.Find(name) ?? throw new CalibrationException($"The A2L has no measurement or characteristic called {name}.");

    public async Task<A2lValue> ReadAsync(string name, CancellationToken cancellationToken = default)
    {
        A2lObject o = Find(name);
        if (o is A2lCharacteristic { Unsupported: { } why }) throw new CalibrationException($"{o.Name} cannot be read: {why}.");
        byte[] bytes = await Client.ReadAsync(o.Address, o.AddressExtension, o.Size, cancellationToken).ConfigureAwait(false);
        return ToValue(o, bytes);
    }

    /// <summary>Writes physical values (one for a VALUE), checks the limits, reads back and returns what the ECU holds.</summary>
    public async Task<A2lValue> WriteAsync(string name, IReadOnlyList<double> values, CancellationToken cancellationToken = default)
    {
        A2lObject o = Find(name);
        switch (o)
        {
            case A2lCharacteristic { Unsupported: { } why }:
                throw new CalibrationException($"{o.Name} cannot be written: {why}.");
            case A2lCharacteristic { ReadOnly: true }:
                throw new CalibrationException($"{o.Name} is READ_ONLY.");
            case A2lMeasurement { Writable: false }:
                throw new CalibrationException($"{o.Name} is a measurement without READ_WRITE.");
        }

        byte[] bytes;
        try
        {
            bytes = o.Encode(values);
        }
        catch (ArgumentException ex)
        {
            throw new CalibrationException(ex.ParamName is null ? ex.Message : ex.Message.Replace($" (Parameter '{ex.ParamName}')", string.Empty, StringComparison.Ordinal));
        }

        await Client.WriteAsync(o.Address, o.AddressExtension, bytes, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes an ASCII characteristic, padded with zeros.</summary>
    public async Task<A2lValue> WriteTextAsync(string name, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Find(name) is not A2lCharacteristic { IsText: true } c) throw new CalibrationException($"{name} is not an ASCII characteristic.");
        byte[] bytes = System.Text.Encoding.Latin1.GetBytes(text);
        if (bytes.Length > c.Count) throw new CalibrationException($"{name} holds {c.Count} characters.");
        Array.Resize(ref bytes, c.Count);
        return await WriteAsync(name, [.. bytes.Select(b => (double)b)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts measuring <paramref name="names"/>: by DAQ on <paramref name="eventChannel"/>, or by reading them every
    /// <paramref name="pollPeriod"/> when that is given or the ECU's DAQ cannot be used.
    /// </summary>
    /// <returns>A line saying how it measures.</returns>
    public async Task<string> StartAsync(IReadOnlyList<string> names, int eventChannel = 0, int prescaler = 1, TimeSpan? pollPeriod = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (IsMeasuring) await StopAsync(cancellationToken).ConfigureAwait(false);
        A2lObject[] objects = [.. names.Select(Find)];
        if (objects.Length == 0) throw new CalibrationException("Nothing to measure.");
        lock (_lock) _measured = objects;
        string? daqProblem = null;
        if (pollPeriod is null)
        {
            try
            {
                await Client.StartDaqAsync([.. objects.Select(o => new DaqEntry(o.Address, o.AddressExtension, o.Size))], eventChannel, prescaler, cancellationToken).ConfigureAwait(false);
                IsMeasuring = true;
                IsPolling = false;
                string ev = A2l.Events.FirstOrDefault(e => e.Number == eventChannel) is { } e ? $" ({e.Name}{(e.PeriodMs > 0 ? string.Create(CultureInfo.InvariantCulture, $", {e.PeriodMs:G4} ms") : string.Empty)})" : string.Empty;
                return string.Create(CultureInfo.InvariantCulture, $"{Client.Protocol} DAQ on event {eventChannel}{ev}: {objects.Length} value{(objects.Length == 1 ? string.Empty : "s")}");
            }
            catch (CalibrationException ex)
            {
                daqProblem = ex.Message;
            }
        }

        TimeSpan period = pollPeriod ?? TimeSpan.FromMilliseconds(100);
        _polling = new CancellationTokenSource();
        CancellationToken token = _polling.Token;
        _pollTask = Task.Run(() => PollAsync(objects, period, token), CancellationToken.None);
        IsMeasuring = true;
        IsPolling = true;
        return string.Create(CultureInfo.InvariantCulture, $"Polling every {period.TotalMilliseconds:0} ms: {objects.Length} value{(objects.Length == 1 ? string.Empty : "s")}")
            + (daqProblem is null ? string.Empty : $" (no DAQ: {daqProblem})");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsMeasuring) return;
        IsMeasuring = false;
        if (_polling is { } cts)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            try
            {
                if (_pollTask is not null) await _pollTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            cts.Dispose();
            _polling = null;
            _pollTask = null;
        }
        else
        {
            await Client.StopDaqAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
            await Client.DisconnectAsync().ConfigureAwait(false);
        }
        catch (CalibrationException)
        {
            // The ECU went away; nothing more to tidy.
        }

        Client.DaqReceived -= OnDaq;
    }

    public static A2lValue ToValue(A2lObject o, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(bytes);
        if (o is A2lCharacteristic { IsText: true })
        {
            string text = System.Text.Encoding.Latin1.GetString(bytes).TrimEnd('\0');
            return new A2lValue(o, [.. bytes.Select(b => (double)b)], text);
        }

        return new A2lValue(o, o.Decode(bytes), o.FormatValue(bytes));
    }

    private void OnDaq(object? sender, DaqSample sample)
    {
        IReadOnlyList<A2lObject> measured;
        lock (_lock) measured = _measured;
        if (!IsMeasuring || IsPolling || sample.Entries.Count != measured.Count) return;
        Sample?.Invoke(this, new MeasurementSample(sample.TimestampNs, [.. measured.Select((o, i) => ToValue(o, sample.Entries[i]))]));
    }

    private async Task PollAsync(A2lObject[] objects, TimeSpan period, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        do
        {
            var values = new List<A2lValue>(objects.Length);
            try
            {
                foreach (A2lObject o in objects) values.Add(ToValue(o, await Client.ReadAsync(o.Address, o.AddressExtension, o.Size, ct).ConfigureAwait(false)));
            }
            catch (CalibrationException)
            {
                continue; // a missed answer: try again next period
            }

            Sample?.Invoke(this, new MeasurementSample(HostClock.NowNs, values));
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }
}
