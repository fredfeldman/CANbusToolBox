using System.Buffers.Binary;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// A pretend ECU that sends periodic messages with changing values onto a virtual bus,
/// so the tool has something to show without hardware.
/// </summary>
public sealed class DemoTrafficGenerator : IAsyncDisposable
{
    private static readonly DeviceInfo GeneratorDevice = new("virtual", "demo-ecu", "Demo ECU", new AdapterCapabilities { SupportsFd = true, SupportsXl = true });

    private readonly VirtualChannel _node;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly List<Message> _messages;

    /// <param name="includeFd">Also send CAN FD frames.</param>
    /// <param name="includeXl">Also send CAN XL frames.</param>
    public DemoTrafficGenerator(VirtualBus bus, bool includeFd, bool includeXl)
    {
        // Queue capacity 1: the generator never reads what others send; overflow is only counted.
        _node = new VirtualChannel(bus, GeneratorDevice, new BusConfig { FdEnabled = true, XlEnabled = true, ReceiveOwnMessages = false }, queueCapacity: 1);
        _messages =
        [
            new(10, EngineData),
            new(20, VehicleSpeed),
            new(100, J1939Ccvs),
            new(500, Status),
            new(100, Multiplexed),
        ];
        if (includeFd) _messages.Add(new(50, FdSensorBlock));
        if (includeXl) _messages.Add(new(200, XlBlock));

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _node.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        long start = HostClock.NowNs;
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            long nowMs = (HostClock.NowNs - start) / 1_000_000;
            foreach (Message message in _messages)
            {
                if (nowMs < message.DueMs) continue;

                // After a stall (debugger, sleep) skip ahead instead of sending a burst.
                message.DueMs = nowMs - message.DueMs > message.PeriodMs * 10 ? nowMs + message.PeriodMs : message.DueMs + message.PeriodMs;
                message.Counter++;
                await _node.SendAsync(message.Build(nowMs, message.Counter), cancellationToken).ConfigureAwait(false);
            }

        }
    }

    private static CanFrame EngineData(long ms, int counter)
    {
        byte[] d = new byte[8];
        ushort rpm = (ushort)(2000 + 1500 * Math.Sin(ms / 2000.0)); // 500–3500 rpm
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)(rpm * 4));        // 0.25 rpm/bit
        d[2] = (byte)(90 + 40);                                                // coolant 90 °C, offset −40
        d[3] = (byte)(50 + 50 * Math.Sin(ms / 700.0));                         // throttle %
        d[6] = (byte)(counter & 0x0F);
        d[7] = Checksum(d.AsSpan(0, 7));
        return CanFrame.Classic(0x0C0, d);
    }

    private static CanFrame VehicleSpeed(long ms, int counter)
    {
        byte[] d = new byte[6];
        ushort speed = (ushort)(60 + 40 * Math.Sin(ms / 5000.0)); // 20–100 km/h
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)(speed * 100));
        d[2] = (byte)(ms / 1000 % 4);   // gear-ish
        d[5] = (byte)counter;
        return CanFrame.Classic(0x1A0, d);
    }

    private static CanFrame J1939Ccvs(long ms, int counter)
    {
        // PGN 65265 (0xFEF1) from source address 0x00, priority 6.
        byte[] d = [0xFF, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        ushort speed = (ushort)((60 + 40 * Math.Sin(ms / 5000.0)) * 256);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(1), speed);
        return CanFrame.Classic(0x18FEF100, d, extended: true);
    }

    private static CanFrame Status(long ms, int counter)
    {
        byte[] d = [0x01, (byte)(counter & 0xFF), 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(2), (ushort)(ms / 1000));
        return CanFrame.Classic(0x3E8, d);
    }

    /// <summary>A multiplexed message: byte 0 is the page, and each page carries different values.</summary>
    private static CanFrame Multiplexed(long ms, int counter)
    {
        byte[] d = new byte[8];
        int page = counter % 3;
        d[0] = (byte)page;
        switch (page)
        {
            case 0:
                BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(1), (ushort)((13.8 + 0.4 * Math.Sin(ms / 3000.0)) * 100)); // battery, 0.01 V
                break;
            case 1:
                d[1] = (byte)(21 + 40); // ambient 21 °C, offset −40
                break;
            default:
                uint odometer = 123_456 + (uint)(ms / 1000);
                d[1] = (byte)odometer;
                d[2] = (byte)(odometer >> 8);
                d[3] = (byte)(odometer >> 16);
                break;
        }

        return CanFrame.Classic(0x310, d);
    }

    private static CanFrame FdSensorBlock(long ms, int counter)
    {
        byte[] d = new byte[64];
        for (int i = 0; i < 32; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(i * 2), (short)(1000 * Math.Sin(ms / 300.0 + i * 0.2)));
        }

        d[63] = (byte)counter;
        return CanFrame.Fd(0x200, d, bitRateSwitch: true);
    }

    private static CanFrame XlBlock(long ms, int counter)
    {
        byte[] d = new byte[256];
        for (int i = 0; i < d.Length; i++) d[i] = (byte)(i + counter);
        return CanFrame.XlFrame(0x050, d, new XlFields(Sdt: 0x01, Vcid: 0x00, AcceptanceField: 0x0000_1234));
    }

    private static byte Checksum(ReadOnlySpan<byte> data)
    {
        int sum = 0;
        foreach (byte b in data) sum += b;
        return (byte)(sum ^ 0xFF);
    }

    private sealed class Message(int periodMs, Func<long, int, CanFrame> build)
    {
        public int PeriodMs { get; } = periodMs;
        public long DueMs { get; set; }
        public int Counter { get; set; }
        public CanFrame Build(long ms, int counter) => build(ms, counter);
    }
}
