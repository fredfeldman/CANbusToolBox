using System.Collections.Concurrent;
using System.Diagnostics;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class BitTimingToleranceTests
{
    private static readonly BitTimingConstraints Fd80 = new(80_000_000, 1, 1024, 1, 256, 1, 128, 128);

    [Fact]
    public void ExactBitrateIsStillRequiredByDefault() =>
        Assert.Null(BitTimingCalculator.Calculate(new BitTimingConstraints(8_000_000, 1, 64, 1, 16, 1, 8, 4), 83_333, 0.875));

    [Fact]
    public void ToleranceAllowsNearBitrates()
    {
        BitTimingSegments s = BitTimingCalculator.Calculate(Fd80, 83_333, 0.875, 0.005)!.Value;
        double actual = s.Bitrate(80_000_000);
        Assert.InRange(actual, 83_333 * 0.995, 83_333 * 1.005);
    }

    [Fact]
    public void ExactSolutionsWinOverNearOnes()
    {
        BitTimingSegments s = BitTimingCalculator.Calculate(Fd80, 500_000, 0.8, 0.01)!.Value;
        Assert.Equal(500_000, s.Bitrate(80_000_000));
        Assert.Equal(0.8, s.SamplePoint, 3);
    }
}

public class HardwareClockTests
{
    [Fact]
    public void FirstTimestampIsPinnedAndDeviceTimeGivesTheSpacing()
    {
        var clock = new HardwareClock(1000); // microseconds
        long first = clock.ToHostNs(5_000_000, 1_000_000_000);
        long second = clock.ToHostNs(5_000_250, 1_009_000_000); // arrived 9 ms later, happened 250 µs later
        Assert.Equal(1_000_000_000, first);
        Assert.Equal(1_000_250_000, second);
    }

    [Fact]
    public void NeverLaterThanArrival()
    {
        var clock = new HardwareClock(1000);
        clock.ToHostNs(0, 10_000_000); // first frame arrived late (USB delay)
        long t = clock.ToHostNs(5_000, 11_000_000); // device says 5 ms later, but it arrived 1 ms later
        Assert.Equal(11_000_000, t);
        Assert.Equal(11_500_000, clock.ToHostNs(5_500, 12_000_000)); // the mapping moved earlier and stays there
    }

    [Fact]
    public void ThirtyTwoBitCounterUnwrapsAcrossLongSilences()
    {
        var clock = new HardwareClock(1000, 32);
        const long wrapNs = (1L << 32) * 1000; // 71.6 minutes
        long a = clock.ToHostNs(uint.MaxValue - 1000, 0);
        // Three wraps and a bit later, with nothing in between.
        long hostLater = (3 * wrapNs) + 2_000_000 + 1_001_000;
        long b = clock.ToHostNs(2_000, hostLater + 500_000);
        Assert.Equal(a + (3 * wrapNs) + 3_001_000, b);
    }
}

public class WireFrameTests
{
    [Fact]
    public void BuildsEachKind()
    {
        byte[] buf = Enumerable.Range(1, 64).Select(i => (byte)i).ToArray();
        CanFrame fd = WireFrame.FromFields(0x123, false, false, true, true, false, 9, buf);
        Assert.Equal(FrameFormat.Fd, fd.Format);
        Assert.Equal(12, fd.Length);
        Assert.True(fd.BitRateSwitch);

        CanFrame rtr = WireFrame.FromFields(0x1FFFFFFF, true, true, false, false, false, 4, buf);
        Assert.True(rtr.IsRemote && rtr.IsExtended);
        Assert.Equal(4, rtr.Dlc);
        Assert.Equal(0, rtr.Length);

        CanFrame large = WireFrame.FromFields(0x10, false, false, false, false, false, 15, buf);
        Assert.Equal(15, large.Dlc);
        Assert.Equal(8, large.Length);

        CanFrame byLength = WireFrame.FromLength(0x10, false, false, true, false, false, 10, buf); // rounds up to 12
        Assert.Equal(12, byLength.Length);
    }
}

public class PeriodicTransmitterTests
{
    [Fact]
    public async Task SendsOnItsCycleWithBurstsAndStopsAfterTheTriggers()
    {
        var times = new ConcurrentQueue<double>();
        var sw = Stopwatch.StartNew();
        using var tx = new PeriodicTransmitter((_, _) =>
        {
            times.Enqueue(sw.Elapsed.TotalMilliseconds);
            return ValueTask.CompletedTask;
        });

        PeriodicJob job = tx.Start(CanFrame.Classic(0x100, new byte[] { 1 }), TimeSpan.FromMilliseconds(20), burst: 2, triggers: 5);
        for (int i = 0; i < 100 && job.IsRunning; i++) await Task.Delay(10);

        Assert.False(job.IsRunning);
        Assert.Equal(10, job.Sent);
        double[] t = times.ToArray();
        Assert.Equal(10, t.Length);
        Assert.InRange(t[^1] - t[0], 70, 130); // four 20 ms gaps
    }

    [Fact]
    public async Task FrameCanChangeWhileRunningAndStopEndsIt()
    {
        var ids = new ConcurrentQueue<uint>();
        using var tx = new PeriodicTransmitter((f, _) =>
        {
            ids.Enqueue(f.Id);
            return ValueTask.CompletedTask;
        });

        PeriodicJob job = tx.Start(CanFrame.Classic(0x100, ReadOnlyMemory<byte>.Empty), TimeSpan.FromMilliseconds(5));
        await Task.Delay(60);
        job.Frame = CanFrame.Classic(0x200, ReadOnlyMemory<byte>.Empty);
        await Task.Delay(60);
        tx.Stop(job);
        long sent = job.Sent;
        await Task.Delay(40);

        Assert.Equal(sent, job.Sent);
        Assert.Contains(0x100u, ids);
        Assert.Contains(0x200u, ids);
        Assert.False(job.IsRunning);
    }

    [Fact]
    public async Task FailuresAreCountedNotThrown()
    {
        using var tx = new PeriodicTransmitter((_, _) => throw new IOException("bus off"));
        PeriodicJob job = tx.Start(CanFrame.Classic(0x1, ReadOnlyMemory<byte>.Empty), TimeSpan.FromMilliseconds(5), triggers: 3);
        for (int i = 0; i < 100 && job.IsRunning; i++) await Task.Delay(10);
        Assert.Equal(3, job.Failures);
        Assert.Equal(0, job.Sent);
        Assert.Equal("bus off", job.LastError?.Message);
    }
}

public class TransmitSequenceTests
{
    private static readonly CanFrame A = CanFrame.Classic(0xA, ReadOnlyMemory<byte>.Empty);
    private static readonly CanFrame B = CanFrame.Classic(0xB, ReadOnlyMemory<byte>.Empty);

    [Fact]
    public void TimelineFollowsDelaysBurstsAndRepeats()
    {
        var steps = new[] { new SequenceStep(A, TimeSpan.FromMilliseconds(10), Burst: 2), new SequenceStep(B, TimeSpan.FromMilliseconds(30)) };
        List<CanFrame> t = TransmitSequence.Timeline(steps, 2).ToList();
        Assert.Equal([0xA, 0xA, 0xB, 0xA, 0xA, 0xB], t.Select(f => (int)f.Id));
        Assert.Equal([0L, 0, 10_000_000, 40_000_000, 40_000_000, 50_000_000], t.Select(f => f.TimestampNs));
    }

    [Fact]
    public async Task RunsWithTheRightSpacing()
    {
        var times = new List<double>();
        var sw = Stopwatch.StartNew();
        long sent = await TransmitSequence.RunAsync(
            [new SequenceStep(A, TimeSpan.FromMilliseconds(30)), new SequenceStep(B, TimeSpan.FromMilliseconds(30))],
            2,
            (_, _) =>
            {
                times.Add(sw.Elapsed.TotalMilliseconds);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(4, sent);
        Assert.InRange(times[^1] - times[0], 80, 140); // three 30 ms pauses
    }

    [Fact]
    public void EndlessSequenceWithoutDelaysIsRefused() =>
        Assert.Throws<ArgumentException>(() => { _ = TransmitSequence.RunAsync([new SequenceStep(A, TimeSpan.Zero)], 0, (_, _) => ValueTask.CompletedTask, CancellationToken.None); });
}
