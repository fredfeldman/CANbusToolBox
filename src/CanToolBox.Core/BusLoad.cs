namespace CanToolBox.Core;

/// <summary>How long a frame occupies the bus.</summary>
/// <param name="NominalBits">Bits sent at the nominal (arbitration) bitrate, including stuff bits and the 3-bit interframe space.</param>
/// <param name="DataBits">Bits sent at the data bitrate (CAN FD with BRS only).</param>
public readonly record struct FrameBits(int NominalBits, int DataBits)
{
    public double Seconds(int nominalBitrate, int dataBitrate) =>
        (double)NominalBits / nominalBitrate + (DataBits == 0 ? 0 : (double)DataBits / dataBitrate);
}

/// <summary>
/// Counts the bits a frame takes on the wire.
/// </summary>
/// <remarks>
/// Classic CAN is exact: the frame's bit stream (including its CRC-15) is built and the stuff bits
/// counted. CAN FD counts dynamic stuff bits exactly from SOF to the end of the data field, then adds
/// the fixed-stuffed stuff-count and CRC fields (ISO 11898-1:2015). CAN XL is estimated from its length.
/// The bit stream is built on the stack, so counting allocates nothing.
/// </remarks>
public static class FrameBitCounter
{
    private const int InterframeSpace = 3;

    /// <summary>SOF to the end of the data field of the longest Classic frame (extended ID, 8 bytes) is 119 bits.</summary>
    private const int ClassicMaxBits = 128;

    /// <summary>SOF to the end of the data field of the longest CAN FD frame (extended ID, 64 bytes) is 554 bits.</summary>
    private const int FdMaxBits = 576;

    public static FrameBits Count(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsError)
        {
            // Error flag (6) + up to 6 echo + delimiter (8) + interframe space; the broken frame's own bits are unknown.
            return new FrameBits(20 + InterframeSpace, 0);
        }

        return frame.Format switch
        {
            FrameFormat.Fd => CountFd(frame),
            FrameFormat.Xl => CountXl(frame),
            FrameFormat.Lin => CountLin(frame),
            _ => CountClassic(frame),
        };
    }

    private static FrameBits CountClassic(CanFrame f)
    {
        var bits = new BitBuffer(stackalloc byte[ClassicMaxBits]);
        bits.Add(0, 1); // SOF
        if (f.IsExtended)
        {
            bits.Add(f.Id >> 18, 11);   // base ID
            bits.Add(1, 1);             // SRR
            bits.Add(1, 1);             // IDE
            bits.Add(f.Id & 0x3FFFF, 18);
            bits.Add(f.IsRemote ? 1u : 0u, 1); // RTR
            bits.Add(0, 2);             // r1, r0
        }
        else
        {
            bits.Add(f.Id, 11);
            bits.Add(f.IsRemote ? 1u : 0u, 1); // RTR
            bits.Add(0, 2);             // IDE, r0
        }

        bits.Add((uint)f.Dlc, 4);
        foreach (byte b in f.Data.Span) bits.Add(b, 8);
        bits.Add(Crc15(bits.Bits), 15);

        int stuffed = bits.Count + CountStuffBits(bits.Bits, out _);
        // CRC delimiter, ACK slot, ACK delimiter, EOF (7): never stuffed.
        return new FrameBits(stuffed + 1 + 1 + 1 + 7 + InterframeSpace, 0);
    }

    private static FrameBits CountFd(CanFrame f)
    {
        var bits = new BitBuffer(stackalloc byte[FdMaxBits]);
        bits.Add(0, 1); // SOF
        if (f.IsExtended)
        {
            bits.Add(f.Id >> 18, 11);
            bits.Add(1, 1);             // SRR
            bits.Add(1, 1);             // IDE
            bits.Add(f.Id & 0x3FFFF, 18);
            bits.Add(0, 1);             // RRS
        }
        else
        {
            bits.Add(f.Id, 11);
            bits.Add(0, 1);             // RRS
            bits.Add(0, 1);             // IDE
        }

        bits.Add(1, 1);                 // FDF
        bits.Add(0, 1);                 // res
        bits.Add(f.BitRateSwitch ? 1u : 0u, 1); // BRS: the data phase starts after its sample point
        int arbitrationEnd = bits.Count;
        bits.Add(f.ErrorStateIndicator ? 1u : 0u, 1);
        bits.Add((uint)f.Dlc, 4);
        foreach (byte b in f.Data.Span) bits.Add(b, 8);

        int stuffBits = CountStuffBits(bits.Bits, out int stuffInArbitration, arbitrationEnd);
        int crcLength = f.Length <= 16 ? 17 : 21;
        int fixedStuffBits = crcLength == 17 ? 6 : 7; // one before the stuff count, then one every 4 bits
        const int stuffCount = 4;                     // 3-bit Gray-coded count + parity

        int arbitrationBits = arbitrationEnd + stuffInArbitration;
        int dataPhaseBits = (bits.Count - arbitrationEnd) + (stuffBits - stuffInArbitration) + stuffCount + crcLength + fixedStuffBits + 1; // + CRC delimiter
        int tailBits = 1 + 1 + 7 + InterframeSpace;   // ACK, ACK delimiter, EOF, IFS

        return f.BitRateSwitch
            ? new FrameBits(arbitrationBits + tailBits, dataPhaseBits)
            : new FrameBits(arbitrationBits + dataPhaseBits + tailBits, 0);
    }

    private static FrameBits CountLin(CanFrame f)
    {
        // Header: break (13) + delimiter (1) + sync byte (10) + protected ID (10). Response: data and checksum,
        // 10 bits a byte. The spaces LIN allows between bytes are not counted.
        int response = f.IsRemote ? 0 : (f.Length + 1) * 10;
        return new FrameBits(34 + response, 0);
    }

    private static FrameBits CountXl(CanFrame f)
    {
        // Estimate: about 60 arbitration-phase bits, and the data phase is header + payload + CRC with
        // fixed stuff bits (one per 10). Good enough for a load figure until an XL adapter exists.
        int dataPhase = (int)Math.Ceiling((40 + 8 * f.Length + 32) * 1.1);
        return new FrameBits(60 + InterframeSpace, dataPhase);
    }

    /// <summary>
    /// Counts the stuff bits a transmitter inserts after five equal bits in a row
    /// (the stuff bit itself starts the next run).
    /// </summary>
    private static int CountStuffBits(ReadOnlySpan<byte> bits, out int stuffBefore, int boundary = int.MaxValue)
    {
        int count = 0;
        stuffBefore = 0;
        int run = 0;
        int last = -1;
        for (int i = 0; i < bits.Length; i++)
        {
            int bit = bits[i];
            if (bit == last)
            {
                run++;
            }
            else
            {
                run = 1;
                last = bit;
            }

            if (run == 5)
            {
                count++;
                if (i < boundary) stuffBefore++;
                last = 1 - bit; // the stuff bit has the opposite value
                run = 1;
            }
        }

        return count;
    }

    /// <summary>CAN CRC-15 (polynomial 0x4599) over the unstuffed bits from SOF to the end of the data field.</summary>
    internal static uint Crc15(ReadOnlySpan<byte> bits)
    {
        uint crc = 0;
        for (int i = 0; i < bits.Length; i++)
        {
            uint nxt = (uint)bits[i] ^ ((crc >> 14) & 1);
            crc = (crc << 1) & 0x7FFF;
            if (nxt != 0) crc ^= 0x4599;
        }

        return crc;
    }

    /// <summary>A frame's bits, one per byte, in a buffer the caller provides (on the stack).</summary>
    private ref struct BitBuffer(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;

        public int Count { get; private set; }

        public readonly ReadOnlySpan<byte> Bits => _buffer[..Count];

        /// <summary>Adds the low <paramref name="width"/> bits of <paramref name="value"/>, most significant first.</summary>
        public void Add(uint value, int width)
        {
            for (int i = width - 1; i >= 0; i--) _buffer[Count++] = (byte)((value >> i) & 1);
        }
    }
}

/// <summary>
/// Measures bus load per channel over one-second windows, from the frames the tool sees.
/// The load is the share of the window the bus was busy sending them.
/// </summary>
public sealed class BusLoadMeter : IFrameSink
{
    private readonly object _lock = new();
    private readonly Dictionary<int, ChannelState> _channels = [];

    /// <summary>Tells the meter a channel's bitrates. Frames on channels it does not know are ignored.</summary>
    public void SetBitrates(int channel, int nominalBitrate, int dataBitrate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrate);
        lock (_lock)
        {
            _channels[channel] = new ChannelState(nominalBitrate, dataBitrate > 0 ? dataBitrate : nominalBitrate)
            {
                WindowStartNs = HostClock.NowNs,
            };
        }
    }

    public void RemoveChannel(int channel)
    {
        lock (_lock) _channels.Remove(channel);
    }

    public void OnFrame(CanFrame frame)
    {
        // TxEcho frames were on the bus too; Tx (not yet confirmed) would be counted twice.
        if (frame.Direction == FrameDirection.Tx) return;
        // Counting the bits needs no state, so it runs outside the lock; only the totals are shared.
        FrameBits bits = FrameBitCounter.Count(frame);
        lock (_lock)
        {
            if (!_channels.TryGetValue(frame.Channel, out ChannelState? state)) return;
            state.BusySeconds += bits.Seconds(state.NominalBitrate, state.DataBitrate);
            state.Frames++;
        }
    }

    /// <summary>
    /// Ends the current window for every channel and returns each channel's load (0–1) over it.
    /// Call it about once a second.
    /// </summary>
    public IReadOnlyDictionary<int, double> TakeLoad(long nowNs)
    {
        var result = new Dictionary<int, double>();
        lock (_lock)
        {
            foreach ((int channel, ChannelState s) in _channels)
            {
                double window = s.WindowStartNs == 0 ? 0 : (nowNs - s.WindowStartNs) / 1e9;
                result[channel] = window <= 0 ? 0 : Math.Min(1.0, s.BusySeconds / window);
                s.WindowStartNs = nowNs;
                s.BusySeconds = 0;
                s.Frames = 0;
            }
        }

        return result;
    }

    private sealed class ChannelState(int nominalBitrate, int dataBitrate)
    {
        public int NominalBitrate { get; } = nominalBitrate;
        public int DataBitrate { get; } = dataBitrate;
        public long WindowStartNs { get; set; }
        public double BusySeconds { get; set; }
        public long Frames { get; set; }
    }
}
