using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using CanToolBox.Adapters.GsUsb;
using CanToolBox.Adapters.Network;
using CanToolBox.Adapters.Plin;
using CanToolBox.Adapters.Vector;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class ChannelBaseRobustnessTests
{
    private sealed class TestChannel(int capacity = 10)
        : BusChannelBase(new DeviceInfo("test", "t", "Test", new AdapterCapabilities()), new BusConfig(), capacity)
    {
        public TaskCompletionSource? SendGate { get; init; }

        public bool Closed { get; private set; }

        public bool Drained => SendsDrained;

        public void Push(CanFrame frame) => Publish(frame);

        public void SetState(BusState state) => UpdateStatus(s => s with { State = state });

        protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
        {
            if (SendGate is { } gate) await gate.Task.ConfigureAwait(false);
        }

        protected override ValueTask CloseCoreAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static readonly CanFrame Frame = CanFrame.Classic(0x123, new byte[] { 1, 2 });

    [Fact]
    public async Task AThrowingSubscriberReachesNeitherTheProducerNorTheOtherSubscribers()
    {
        await using var channel = new TestChannel();
        Exception? reported = null;
        int second = 0;
        channel.StatusChanged += (_, _) => throw new InvalidOperationException("boom");
        channel.StatusChanged += (_, _) => second++;
        channel.StatusHandlerFailed += (_, ex) => reported = ex;

        channel.SetState(BusState.ErrorPassive); // must not throw

        Assert.IsType<InvalidOperationException>(reported);
        Assert.Equal(1, second);
        Assert.Equal(BusState.ErrorPassive, channel.Status.State);
    }

    [Fact]
    public async Task DroppedFramesAreCountedAtOnceButReportedCoalescedOffTheProducerThread()
    {
        await using var channel = new TestChannel(capacity: 10);
        int producer = Environment.CurrentManagedThreadId;
        int events = 0;
        int onProducer = 0;
        long lastReported = 0;
        channel.StatusChanged += (_, s) =>
        {
            Interlocked.Increment(ref events);
            if (Environment.CurrentManagedThreadId == producer) Interlocked.Increment(ref onProducer);
            Interlocked.Exchange(ref lastReported, s.DroppedFrames);
        };

        for (int i = 0; i < 10_010; i++) channel.Push(Frame);

        Assert.Equal(10_000, channel.Status.DroppedFrames);
        for (int i = 0; i < 200 && Interlocked.Read(ref lastReported) != 10_000; i++) await Task.Delay(10);

        Assert.Equal(10_000, Interlocked.Read(ref lastReported));
        Assert.Equal(0, onProducer);
        Assert.InRange(events, 1, 5); // not one per drop
    }

    [Fact]
    public async Task CloseWaitsForASendInFlightAndRefusesNewOnes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new TestChannel { SendGate = gate };
        Task send = channel.SendAsync(Frame).AsTask();
        Task close = channel.DisposeAsync().AsTask();

        await Task.Delay(100);
        Assert.False(close.IsCompleted);
        Assert.False(channel.Closed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.SendAsync(Frame).AsTask());

        gate.SetResult();
        await send;
        await close;
        Assert.True(channel.Closed);
        Assert.True(channel.Drained);
        Assert.Equal(BusState.Stopped, channel.Status.State);
    }

    [Fact]
    public async Task CloseGivesUpOnAStuckSendAndSaysSo()
    {
        var channel = new TestChannel { SendGate = new TaskCompletionSource() };
        _ = channel.SendAsync(Frame).AsTask();
        await channel.DisposeAsync();
        Assert.True(channel.Closed);
        Assert.False(channel.Drained);
    }

    [Fact]
    public async Task VirtualBusRaisesStatusEventsOutsideItsLock()
    {
        var caps = new AdapterCapabilities { SupportsFd = true };
        var bus = new VirtualBus("lock-test");
        await using var a = new VirtualChannel(bus, new DeviceInfo("virtual", "a", "A", caps), new BusConfig { FdEnabled = true });
        await using var b = new VirtualChannel(bus, new DeviceInfo("virtual", "b", "B", caps), new BusConfig { Channel = 2, FdEnabled = false });
        bool sentFromHandler = false;
        b.StatusChanged += (_, s) =>
        {
            // Another thread sending on the bus would block forever if this ran under the bus lock.
            if (s.AdapterErrors == 1) sentFromHandler = Task.Run(() => a.SendAsync(CanFrame.Classic(0x2, ReadOnlyMemory<byte>.Empty)).AsTask()).Wait(TimeSpan.FromSeconds(2));
        };

        await a.SendAsync(CanFrame.Fd(0x10, new byte[12]));

        Assert.True(sentFromHandler);
        Assert.Equal(1, b.Status.AdapterErrors);
    }
}

public class HardwareClockDriftTests
{
    [Theory]
    [InlineData(-50)]
    [InlineData(50)]
    public void DeviceCrystalOffByFiftyPpmStaysWithinAFewMillisecondsForHours(int ppm)
    {
        var clock = new HardwareClock(1000, 32); // 32-bit microsecond counter: wraps twice in three hours
        var random = new Random(1000 + ppm);
        const long hostStart = 5_000_000_000;
        double rate = 1 + (ppm * 1e-6);
        long worst = 0;
        long last = long.MinValue;
        for (long hostEvent = 0; hostEvent < 3L * 3600 * 1_000_000_000; hostEvent += 10_000_000) // 100 frames/s
        {
            ulong device = (uint)(123_456_789 + (long)(hostEvent * rate / 1000));
            long arrival = hostStart + hostEvent + 100_000 + random.Next(0, 900_000); // 0.1–1 ms USB delay
            long t = clock.ToHostNs(device, arrival);

            Assert.True(t >= last, "timestamps went backwards");
            Assert.True(t <= arrival, "stamped later than it arrived");
            last = t;
            if (hostEvent > 60_000_000_000) worst = Math.Max(worst, Math.Abs(t - (hostStart + hostEvent)));
        }

        Assert.InRange(worst, 0, 3_000_000);
    }
}

public class ReplayAndBusLoadTests
{
    [Fact]
    public async Task LoopEndsWhenAPassSendsNothing()
    {
        List<CanFrame> frames = Enumerable.Range(0, 3).Select(i => CanFrame.Classic((uint)i, ReadOnlyMemory<byte>.Empty) with { TimestampNs = i * 1000L }).ToList();
        int passes = 0;
        Task<long> run = FrameReplayer.RunAsync(() => passes++ == 0 ? frames : Enumerable.Empty<CanFrame>(), (_, _) => ValueTask.CompletedTask,
            new ReplayOptions { Speed = 0, Loop = true }, CancellationToken.None);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Equal(3, await run);
        Assert.Equal(2, passes);
    }

    [Fact]
    public void CountingBitsAllocatesNothing()
    {
        CanFrame fd = CanFrame.Fd(0x1ABCDEF0, Enumerable.Range(0, 64).Select(i => (byte)i).ToArray(), extended: true);
        CanFrame classic = CanFrame.Classic(0x1FFFFFFF, new byte[] { 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF }, extended: true);
        FrameBitCounter.Count(fd);
        FrameBitCounter.Count(classic);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < 1000; i++)
        {
            total += FrameBitCounter.Count(fd).DataBits;
            total += FrameBitCounter.Count(classic).NominalBits;
        }

        // The old counter allocated a list per frame (about 1 MB for this loop). Allow a little for the
        // runtime itself (tiered JIT recompiling the loop can allocate on this thread).
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 16 * 1024);
        Assert.True(total > 0);
    }

    [Fact]
    public void BitTimingHonoursAPrescalerStep()
    {
        var limits = new BitTimingConstraints(80_000_000, 1, 1024, 1, 256, 1, 128, 128);
        BitTimingSegments s = BitTimingCalculator.Calculate(limits, 500_000, 0.875, 0.005, brpStep: 4)!.Value;
        Assert.Equal(0, s.Brp % 4);
        Assert.Equal(500_000, s.Bitrate(80_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => BitTimingCalculator.Calculate(limits, 500_000, 0.875, 0, brpStep: 0));
    }
}

public class Phase7VendorTests
{
    [Fact]
    public void GsUsbShortRepliesAreIoErrors()
    {
        Assert.Throws<IOException>(() => GsUsbProtocol.ParseDeviceConfig(new byte[4]));
        Assert.Throws<IOException>(() => GsUsbProtocol.ParseBtConst(new byte[20]));
    }

    [Fact]
    public void GsUsbPrescalerStepIsUsedInTheSearch()
    {
        var limits = new BitTimingConstraints(48_000_000, 1, 1024, 1, 16, 1, 8, 4);
        BitTimingSegments s = GsUsbProtocol.Segments(limits, 3, 500_000, 0.875, null, "nominal");
        Assert.Equal(0, s.Brp % 3);
    }

    [Fact]
    public void PlinValuesFollowTheHeader()
    {
        Assert.Equal(3, PlinNative.ErrRcvQueueEmpty);
        Assert.Equal(1, PlinNative.ErrXmtQueueFull);
        Assert.Equal(40, Marshal.SizeOf<PlinNative.LinRcvMsg>());
        Assert.Equal(32, (int)Marshal.OffsetOf<PlinNative.LinRcvMsg>(nameof(PlinNative.LinRcvMsg.HardwareHandle)));
    }

    [Fact]
    public void PlinOwnFramesFollowReceiveOwnMessages()
    {
        Assert.Equal(FrameDirection.TxEcho, PlinChannel.DirectionOf(PlinNative.DirPublisher, receiveOwnMessages: true));
        Assert.Null(PlinChannel.DirectionOf(PlinNative.DirPublisher, receiveOwnMessages: false));
        Assert.Equal(FrameDirection.Rx, PlinChannel.DirectionOf(PlinNative.DirSubscriberAutoLength, receiveOwnMessages: false));
    }

    private static VectorNative.ChannelConfig Owner(byte opMode, uint bitrate, uint dataBitrate) =>
        new("VN1630A Channel 1", 57, 0, 0, 0, 1, VectorNative.ChannelCanFdIsoSupport, VectorNative.BusActiveCapCan, 1, "")
        {
            BusParamsType = VectorNative.BusTypeCan,
            Bitrate = bitrate,
            DataBitrate = dataBitrate,
            CanOpMode = opMode,
        };

    [Fact]
    public void VectorWithoutInitAccessNeedsTheOwnerToRunFdWhenFdIsAskedFor()
    {
        var fd = new BusConfig { FdEnabled = true };
        Assert.Contains("cannot be confirmed", Assert.Throws<IOException>(() => VectorChannel.OwnerSettings(null, fd)).Message, StringComparison.Ordinal);
        Assert.Contains("Classic", Assert.Throws<IOException>(() => VectorChannel.OwnerSettings(Owner(VectorNative.CanOpModeCan20, 500_000, 0), fd)).Message, StringComparison.Ordinal);
        Assert.Equal(((int?)250_000, (int?)1_000_000), VectorChannel.OwnerSettings(Owner(VectorNative.CanOpModeCanFd, 250_000, 1_000_000), fd));

        // Classic CAN works on whatever the owner set up; the owner's bitrate is reported.
        Assert.Equal(((int?)125_000, (int?)null), VectorChannel.OwnerSettings(Owner(VectorNative.CanOpModeCan20, 125_000, 0), new BusConfig()));
        Assert.Equal(((int?)null, (int?)null), VectorChannel.OwnerSettings(null, new BusConfig()));
    }

    [Fact]
    public void VectorDriverConfigBusParamsAreRead()
    {
        byte[] config = new byte[VectorNative.DriverConfigChannelsOffset + VectorNative.ChannelConfigSize];
        BinaryPrimitives.WriteUInt32LittleEndian(config.AsSpan(4), 1);
        Span<byte> c = config.AsSpan(VectorNative.DriverConfigChannelsOffset, VectorNative.ChannelConfigSize);
        BinaryPrimitives.WriteUInt64LittleEndian(c[42..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(c[63..], VectorNative.BusTypeCan);
        BinaryPrimitives.WriteUInt32LittleEndian(c[67..], 500_000);
        BinaryPrimitives.WriteUInt32LittleEndian(c[79..], 2_000_000);
        c[83] = VectorNative.CanOpModeCanFd;

        VectorNative.ChannelConfig channel = Assert.Single(VectorNative.ParseDriverConfig(config));
        Assert.True(channel.IsFd);
        Assert.Equal(500_000u, channel.Bitrate);
        Assert.Equal(2_000_000u, channel.DataBitrate);
    }

    [Fact]
    public void SocketcandTurnsOnKeepAlive()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        SocketcandChannel.EnableKeepAlive(socket);
        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
    }
}
