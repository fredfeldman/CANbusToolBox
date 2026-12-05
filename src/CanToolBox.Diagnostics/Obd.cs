using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Diagnostics;

/// <summary>One OBD-II PID: its name and how to turn its bytes into a value.</summary>
public sealed record ObdPid(byte Pid, string Name, string Unit, int Bytes, Func<byte[], double> Decode)
{
    public string Format(byte[] data) =>
        data.Length < Bytes ? "(too short)" : $"{Decode(data).ToString("0.##", CultureInfo.InvariantCulture)} {Unit}".TrimEnd();
}

/// <summary>An answer from one ECU to an OBD request.</summary>
public sealed record ObdResponse(uint EcuId, byte[] Data);

/// <summary>A decoded PID value from one ECU.</summary>
public sealed record ObdValue(uint EcuId, byte Pid, string Name, string Text, double? Value);

/// <summary>OBD-II (SAE J1979 / ISO 15031-5) over CAN, 11-bit IDs: requests to 7DF, answers from 7E8–7EF.</summary>
public static class Obd
{
    public const uint FunctionalRequestId = 0x7DF;
    public const uint FirstResponseId = 0x7E8;

    private static readonly Dictionary<byte, ObdPid> PidTable = new ObdPid[]
    {
        new(0x04, "Calculated engine load", "%", 1, d => d[0] / 2.55),
        new(0x05, "Coolant temperature", "°C", 1, d => d[0] - 40),
        new(0x06, "Short-term fuel trim bank 1", "%", 1, d => d[0] / 1.28 - 100),
        new(0x07, "Long-term fuel trim bank 1", "%", 1, d => d[0] / 1.28 - 100),
        new(0x0B, "Intake manifold pressure", "kPa", 1, d => d[0]),
        new(0x0C, "Engine speed", "rpm", 2, d => ((d[0] << 8) | d[1]) / 4.0),
        new(0x0D, "Vehicle speed", "km/h", 1, d => d[0]),
        new(0x0E, "Timing advance", "° before TDC", 1, d => d[0] / 2.0 - 64),
        new(0x0F, "Intake air temperature", "°C", 1, d => d[0] - 40),
        new(0x10, "Mass air flow", "g/s", 2, d => ((d[0] << 8) | d[1]) / 100.0),
        new(0x11, "Throttle position", "%", 1, d => d[0] / 2.55),
        new(0x1F, "Run time since engine start", "s", 2, d => (d[0] << 8) | d[1]),
        new(0x21, "Distance with MIL on", "km", 2, d => (d[0] << 8) | d[1]),
        new(0x2F, "Fuel tank level", "%", 1, d => d[0] / 2.55),
        new(0x31, "Distance since codes cleared", "km", 2, d => (d[0] << 8) | d[1]),
        new(0x33, "Barometric pressure", "kPa", 1, d => d[0]),
        new(0x42, "Control module voltage", "V", 2, d => ((d[0] << 8) | d[1]) / 1000.0),
        new(0x46, "Ambient air temperature", "°C", 1, d => d[0] - 40),
        new(0x5C, "Engine oil temperature", "°C", 1, d => d[0] - 40),
    }.ToDictionary(p => p.Pid);

    /// <summary>The PIDs this tool can decode.</summary>
    public static IReadOnlyCollection<ObdPid> Pids => PidTable.Values;

    public static ObdPid? FindPid(byte pid) => PidTable.GetValueOrDefault(pid);

    /// <summary>A two-byte DTC as SAE J2012 text, such as P0301 or U0100.</summary>
    public static string FormatDtc(ushort code)
    {
        char system = "PCBU"[code >> 14];
        return string.Create(CultureInfo.InvariantCulture, $"{system}{(code >> 12) & 0x3}{code & 0xFFF:X3}");
    }

    /// <summary>Parses "P0301" back to its two bytes.</summary>
    public static ushort ParseDtc(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length != 5) throw new FormatException($"'{text}' is not a DTC like P0301.");
        int system = "PCBU".IndexOf(char.ToUpperInvariant(text[0]), StringComparison.Ordinal);
        if (system < 0 || text[1] is < '0' or > '3') throw new FormatException($"'{text}' is not a DTC like P0301.");
        return (ushort)((system << 14) | ((text[1] - '0') << 12) | int.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    /// <summary>The supported-PID bitmaps (PIDs 00, 20, 40 …) turned into a list of PIDs.</summary>
    public static IEnumerable<byte> SupportedPids(byte basePid, ReadOnlySpan<byte> bitmap)
    {
        var list = new List<byte>();
        for (int i = 0; i < 32 && i / 8 < bitmap.Length; i++)
        {
            if ((bitmap[i / 8] & (0x80 >> (i % 8))) != 0) list.Add((byte)(basePid + i + 1));
        }

        return list;
    }

    /// <summary>The bitmap answer to a supported-PIDs request for <paramref name="basePid"/>.</summary>
    public static byte[] SupportedBitmap(byte basePid, IEnumerable<byte> pids)
    {
        byte[] bitmap = new byte[4];
        foreach (byte pid in pids)
        {
            int i = pid - basePid - 1;
            if (i is >= 0 and < 32) bitmap[i / 8] |= (byte)(0x80 >> (i % 8));
        }

        return bitmap;
    }
}

/// <summary>
/// Asks every OBD-II ECU at once (functional request on 7DF) and gathers the answers from 7E8–7EF,
/// with flow control for the long ones such as the VIN.
/// </summary>
public sealed class ObdClient : IFrameSink, IDisposable
{
    private readonly FrameSender _send;
    private readonly IsoTpChannel[] _ecus;

    public ObdClient(FrameSender send, IsoTpOptions? template = null)
    {
        _send = send;
        IsoTpOptions t = template ?? new IsoTpOptions { TxId = 0x7E0, RxId = Obd.FirstResponseId };
        _ecus = Enumerable.Range(0, 8)
            .Select(i => new IsoTpChannel(t with { TxId = (uint)(0x7E0 + i), RxId = (uint)(Obd.FirstResponseId + i), Fd = false, Extended = false }, send))
            .ToArray();
        Padding = t.Padding;
    }

    /// <summary>How long to collect answers after a request.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>How long an ECU that answered responsePending (7F mode 78) gets for its answer from then on (P2*).</summary>
    public TimeSpan PendingTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public byte? Padding { get; }

    /// <summary>Each request and the answers it got, for a log.</summary>
    public event EventHandler<(byte[] Request, IReadOnlyList<ObdResponse> Responses)>? Exchanged;

    public void OnFrame(CanFrame frame)
    {
        foreach (IsoTpChannel ecu in _ecus) ecu.OnFrame(frame);
    }

    public void Dispose()
    {
        foreach (IsoTpChannel ecu in _ecus) ecu.Dispose();
    }

    /// <summary>Sends a request (mode and parameters) and returns every positive answer within <see cref="Window"/>.</summary>
    public async Task<IReadOnlyList<ObdResponse>> QueryAsync(byte[] request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Length is 0 or > 7) throw new ArgumentException("An OBD request has 1–7 bytes.", nameof(request));
        foreach (IsoTpChannel ecu in _ecus) ecu.DiscardReceived();
        byte[] data = [(byte)request.Length, .. request];
        if (Padding is byte p) data = [.. data, .. Enumerable.Repeat(p, 8 - data.Length)];
        await _send(CanFrame.Classic(Obd.FunctionalRequestId, data), cancellationToken).ConfigureAwait(false);

        var gathered = await Task.WhenAll(_ecus.Select(e => CollectAsync(e, request[0], cancellationToken))).ConfigureAwait(false);
        List<ObdResponse> responses = gathered.SelectMany(r => r).ToList();
        Exchanged?.Invoke(this, (request, responses));
        return responses;
    }

    /// <summary>Mode 01 PIDs every ECU supports, by ECU.</summary>
    public async Task<IReadOnlyDictionary<uint, IReadOnlyList<byte>>> SupportedPidsAsync(CancellationToken cancellationToken = default)
    {
        var result = new SortedDictionary<uint, List<byte>>();
        for (byte basePid = 0; ; basePid += 0x20)
        {
            bool more = false;
            foreach (ObdResponse r in await QueryAsync([0x01, basePid], cancellationToken).ConfigureAwait(false))
            {
                if (r.Data.Length < 6 || r.Data[1] != basePid) continue;
                List<byte> list = result.TryGetValue(r.EcuId, out List<byte>? l) ? l : result[r.EcuId] = [];
                list.AddRange(Obd.SupportedPids(basePid, r.Data.AsSpan(2, 4)));
                more |= (r.Data[5] & 1) != 0;
            }

            if (!more || basePid >= 0xC0) break;
        }

        return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<byte>)kv.Value.Where(p => p % 0x20 != 0).ToList());
    }

    /// <summary>Current value of a PID (mode 01), from each ECU that answers.</summary>
    public async Task<IReadOnlyList<ObdValue>> ReadPidAsync(byte pid, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ObdResponse> responses = await QueryAsync([0x01, pid], cancellationToken).ConfigureAwait(false);
        return responses.Where(r => r.Data.Length >= 2 && r.Data[1] == pid).Select(r => Decode(r.EcuId, pid, r.Data[2..])).ToList();
    }

    /// <summary>A PID as stored in a freeze frame (mode 02).</summary>
    public async Task<IReadOnlyList<ObdValue>> ReadFreezeFrameAsync(byte pid, byte frame = 0, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ObdResponse> responses = await QueryAsync([0x02, pid, frame], cancellationToken).ConfigureAwait(false);
        return responses.Where(r => r.Data.Length >= 3 && r.Data[1] == pid).Select(r => Decode(r.EcuId, pid, r.Data[3..])).ToList();
    }

    /// <summary>DTCs by ECU: mode 03 stored, 07 pending, 0A permanent.</summary>
    public async Task<IReadOnlyList<(uint EcuId, string Dtc)>> ReadDtcsAsync(byte mode = 0x03, CancellationToken cancellationToken = default)
    {
        if (mode is not (0x03 or 0x07 or 0x0A)) throw new ArgumentOutOfRangeException(nameof(mode), "DTC modes are 03, 07 and 0A.");
        var list = new List<(uint, string)>();
        foreach (ObdResponse r in await QueryAsync([mode], cancellationToken).ConfigureAwait(false))
        {
            // CAN answers carry a count byte after the mode.
            for (int i = 2; i + 1 < r.Data.Length; i += 2)
            {
                ushort code = (ushort)((r.Data[i] << 8) | r.Data[i + 1]);
                if (code != 0) list.Add((r.EcuId, Obd.FormatDtc(code)));
            }
        }

        return list;
    }

    /// <summary>Clears DTCs and freeze frames (mode 04). Returns the ECUs that confirmed.</summary>
    public async Task<IReadOnlyList<uint>> ClearDtcsAsync(CancellationToken cancellationToken = default) =>
        (await QueryAsync([0x04], cancellationToken).ConfigureAwait(false)).Select(r => r.EcuId).ToList();

    /// <summary>The VIN (mode 09, PID 02) from the first ECU that answers, or null.</summary>
    public async Task<string?> ReadVinAsync(CancellationToken cancellationToken = default)
    {
        foreach (ObdResponse r in await QueryAsync([0x09, 0x02], cancellationToken).ConfigureAwait(false))
        {
            if (r.Data.Length < 3 || r.Data[1] != 0x02) continue;
            return System.Text.Encoding.ASCII.GetString(r.Data, 3, r.Data.Length - 3).Trim('\0', ' ');
        }

        return null;
    }

    private static ObdValue Decode(uint ecu, byte pid, byte[] data)
    {
        if (Obd.FindPid(pid) is { } known && data.Length >= known.Bytes)
        {
            return new ObdValue(ecu, pid, known.Name, known.Format(data), known.Decode(data));
        }

        if (pid == 0x01 && data.Length >= 1)
        {
            int count = data[0] & 0x7F;
            return new ObdValue(ecu, pid, "Monitor status", $"MIL {((data[0] & 0x80) != 0 ? "on" : "off")}, {count} DTC{(count == 1 ? "" : "s")}", count);
        }

        return new ObdValue(ecu, pid, $"PID {pid:X2}", UdsClient.Hex(data), null);
    }

    private async Task<List<ObdResponse>> CollectAsync(IsoTpChannel ecu, byte mode, CancellationToken ct)
    {
        var list = new List<ObdResponse>();
        DateTime end = DateTime.UtcNow + Window;
        while (true)
        {
            TimeSpan left = end - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            byte[] data;
            try
            {
                data = await ecu.ReceiveAsync(left, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }

            if (data.Length > 0 && data[0] == mode + 0x40)
            {
                list.Add(new ObdResponse(ecu.Options.RxId, data));
                break; // one answer per ECU and request
            }

            if (data is [Uds.NegativeResponse, _, Uds.ResponsePending, ..] && data[1] == mode)
            {
                // This ECU is working on it: give it up to P2* from now, as ISO 15765-4 does.
                DateTime pending = DateTime.UtcNow + PendingTimeout;
                if (pending > end) end = pending;
            }
        }

        return list;
    }
}
