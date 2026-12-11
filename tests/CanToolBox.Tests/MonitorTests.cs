using System.Diagnostics;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class FrameFilterTests
{
    private static readonly CanFrame Std123 = CanFrame.Classic(0x123, new byte[] { 0x11, 0x22, 0x33 });
    private static readonly CanFrame Std200 = CanFrame.Classic(0x200, new byte[] { 0x00 });
    private static readonly CanFrame Ext123 = CanFrame.Classic(0x123, new byte[] { 0x11 }, extended: true);
    private static readonly CanFrame Fd300 = CanFrame.Fd(0x300, new byte[12]);
    private static readonly CanFrame Rtr = CanFrame.Remote(0x123, 2);
    private static readonly CanFrame Error = CanFrame.ErrorFrame();
    private static readonly CanFrame Tx = Std200 with { Direction = FrameDirection.TxEcho, Channel = 2 };

    private static bool M(string filter, CanFrame f) => FrameFilter.Parse(filter).Matches(f);

    [Fact]
    public void EmptyMatchesEverything()
    {
        Assert.True(FrameFilter.Parse("  ").IsEmpty);
        Assert.True(M("", Error));
    }

    [Fact]
    public void ShortIdMeansElevenBitAndEightDigitsMeansTwentyNine()
    {
        Assert.True(M("123", Std123));
        Assert.False(M("123", Ext123));
        Assert.True(M("00000123", Ext123));
        Assert.False(M("00000123", Std123));
    }

    [Fact]
    public void RangesAndExclusions()
    {
        Assert.True(M("100-1FF", Std123));
        Assert.False(M("100-1FF", Std200));
        Assert.True(M("1FF-100", Std123)); // reversed range is fine
        Assert.False(M("!123", Std123));
        Assert.True(M("!123", Std200));
        Assert.False(M("100-2FF !200", Std200));
    }

    [Fact]
    public void KindsAreAlternativesAndCombineWithIds()
    {
        Assert.True(M("fd", Fd300));
        Assert.False(M("fd", Std123));
        Assert.True(M("fd classic", Std123));
        Assert.True(M("classic", Rtr));
        Assert.True(M("rtr", Rtr));
        Assert.False(M("rtr", Std123));
        Assert.True(M("err", Error));
        Assert.False(M("123", Error));
        Assert.True(M("ext", Ext123));
        Assert.False(M("std", Ext123));
        Assert.False(M("fd 123", Std123)); // kind AND id
    }

    [Fact]
    public void DirectionChannelAndData()
    {
        Assert.True(M("tx", Tx));
        Assert.False(M("rx", Tx));
        Assert.True(M("ch2", Tx));
        Assert.False(M("ch1", Tx));
        Assert.True(M("data=11..33", Std123));
        Assert.False(M("data=11..34", Std123));
        Assert.True(M("data=11", Ext123));
        Assert.False(M("data=11223344", Std123)); // longer than the payload
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("123456789")]
    [InlineData("data=1")]
    [InlineData("data=GG")]
    [InlineData("ch")]
    public void BadTermsAreReported(string text)
    {
        Assert.False(FrameFilter.TryParse(text, out _, out string? error));
        Assert.Contains("'", error);
    }
}

public class MessageStatisticsTests
{
    [Fact]
    public void TracksCountCycleAndDataChanges()
    {
        var stats = new MessageStatistics();
        stats.OnFrame(CanFrame.Classic(0x100, new byte[] { 1 }) with { TimestampNs = 0 });
        stats.OnFrame(CanFrame.Classic(0x100, new byte[] { 1 }) with { TimestampNs = 10_000_000 });
        stats.OnFrame(CanFrame.Classic(0x100, new byte[] { 2 }) with { TimestampNs = 30_000_000 });
        stats.OnFrame(CanFrame.Classic(0x100, new byte[] { 2 }, extended: true) with { TimestampNs = 1 });

        IReadOnlyList<MessageStats> all = stats.Snapshot();
        Assert.Equal(2, all.Count);
        MessageStats s = all.Single(x => !x.Key.Extended);
        Assert.Equal(3, s.Count);
        Assert.Equal(20_000_000, s.LastCycleNs);
        Assert.Equal(10_000_000, s.MinCycleNs);
        Assert.Equal(20_000_000, s.MaxCycleNs);
        Assert.Equal(15_000_000, s.AverageCycleNs);
        Assert.Equal(30_000_000, s.DataChangedNs);
        Assert.Equal(2, s.LastFrame.Data.Span[0]);
    }

    [Fact]
    public void RxAndTxAreSeparateStreams()
    {
        var stats = new MessageStatistics();
        stats.OnFrame(CanFrame.Classic(0x100, ReadOnlyMemory<byte>.Empty));
        stats.OnFrame(CanFrame.Classic(0x100, ReadOnlyMemory<byte>.Empty) with { Direction = FrameDirection.TxEcho });
        Assert.Equal(2, stats.Count);
    }
}

public class BusLoadTests
{
    [Fact]
    public void ClassicFrameBitsStayWithinTheTextbookBounds()
    {
        var rnd = new Random(1);
        for (int n = 0; n < 500; n++)
        {
            byte[] data = new byte[8];
            rnd.NextBytes(data);
            int std = FrameBitCounter.Count(CanFrame.Classic((uint)rnd.Next(0x800), data)).NominalBits;
            int ext = FrameBitCounter.Count(CanFrame.Classic((uint)rnd.Next(0x2000_0000), data, extended: true)).NominalBits;
            // 8n + 47 without stuffing; worst case adds floor((34 + 8n - 1) / 4) (11-bit) or floor((54 + 8n - 1) / 4) (29-bit).
            Assert.InRange(std, 111, 135);
            Assert.InRange(ext, 131, 160);
        }
    }

    [Fact]
    public void RunsOfEqualBitsCostStuffBits()
    {
        int zeros = FrameBitCounter.Count(CanFrame.Classic(0x000, new byte[8])).NominalBits;
        int alternating = FrameBitCounter.Count(CanFrame.Classic(0x555, Enumerable.Repeat((byte)0x55, 8).ToArray())).NominalBits;
        Assert.True(zeros > alternating + 10, $"all zeros {zeros} bits, alternating {alternating} bits");
    }

    [Fact]
    public void EmptyStandardFrameIsAtLeastFortySevenBits() =>
        Assert.InRange(FrameBitCounter.Count(CanFrame.Classic(0x555, ReadOnlyMemory<byte>.Empty)).NominalBits, 47, 60);

    [Fact]
    public void FdWithBitRateSwitchMovesThePayloadToTheDataPhase()
    {
        byte[] data = new byte[64];
        FrameBits brs = FrameBitCounter.Count(CanFrame.Fd(0x100, data, bitRateSwitch: true));
        FrameBits noBrs = FrameBitCounter.Count(CanFrame.Fd(0x100, data, bitRateSwitch: false));
        Assert.True(brs.DataBits > 512);
        Assert.Equal(0, noBrs.DataBits);
        Assert.Equal(brs.NominalBits + brs.DataBits, noBrs.NominalBits);
        // At 500k/2M the switched frame is much shorter on the wire.
        Assert.True(brs.Seconds(500_000, 2_000_000) < noBrs.Seconds(500_000, 2_000_000) / 2);
    }

    [Fact]
    public void MeterReportsShareOfTheWindow()
    {
        var meter = new BusLoadMeter();
        meter.SetBitrates(1, 500_000, 2_000_000);
        long t0 = HostClock.NowNs;
        meter.TakeLoad(t0);

        CanFrame frame = CanFrame.Classic(0x555, Enumerable.Repeat((byte)0x55, 8).ToArray());
        double frameSeconds = FrameBitCounter.Count(frame).Seconds(500_000, 2_000_000);
        for (int i = 0; i < 1000; i++) meter.OnFrame(frame);
        meter.OnFrame(frame with { Channel = 9 });                 // unknown channel: ignored
        meter.OnFrame(frame with { Direction = FrameDirection.Tx }); // not yet on the bus: ignored

        double load = meter.TakeLoad(t0 + 1_000_000_000)[1];
        Assert.Equal(1000 * frameSeconds, load, 6);
        Assert.InRange(load, 0.2, 0.3);
    }
}

public class FrameReplayerTests
{
    private static List<CanFrame> Spaced(int count, long stepNs) =>
        Enumerable.Range(0, count).Select(i => CanFrame.Classic((uint)i, ReadOnlyMemory<byte>.Empty) with { TimestampNs = 1_000_000_000 + i * stepNs }).ToList();

    [Fact]
    public async Task KeepsTheOriginalSpacing()
    {
        List<CanFrame> frames = Spaced(6, 20_000_000); // 100 ms in all
        var times = new List<double>();
        var sw = Stopwatch.StartNew();
        long n = await FrameReplayer.RunAsync(() => frames, (_, _) => { times.Add(sw.Elapsed.TotalMilliseconds); return ValueTask.CompletedTask; },
            new ReplayOptions(), CancellationToken.None);

        Assert.Equal(6, n);
        // Frame i is due i × 20 ms after the replay starts. A frame can be late but never early, so the start
        // is taken as the earliest that fits every frame: a late first frame on a busy test machine (thread
        // start, JIT) then doesn't make the frames after it look early. Sending them all at once still fails,
        // since the first frame would then be 100 ms "late".
        double start = Enumerable.Range(0, times.Count).Min(i => times[i] - (i * 20));
        for (int i = 0; i < times.Count; i++) Assert.InRange(times[i] - start - (i * 20), 0, 80);
        Assert.InRange(times[^1] - times[0], 15, 180);
    }

    [Fact]
    public async Task SpeedZeroIsAsFastAsPossibleAndFilterApplies()
    {
        List<CanFrame> frames = Spaced(100, 1_000_000_000); // 99 s of log
        var got = new List<uint>();
        var sw = Stopwatch.StartNew();
        await FrameReplayer.RunAsync(() => frames, (f, _) => { got.Add(f.Id); return ValueTask.CompletedTask; },
            new ReplayOptions { Speed = 0, Filter = FrameFilter.Parse("00A-013") }, CancellationToken.None);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(Enumerable.Range(10, 10).Select(i => (uint)i), got);
    }

    [Fact]
    public async Task LoopRunsUntilCancelled()
    {
        List<CanFrame> frames = Spaced(3, 1_000_000);
        long seen = 0;
        using var cts = new CancellationTokenSource();
        Task<long> run = FrameReplayer.RunAsync(() => frames, (_, _) =>
        {
            if (Interlocked.Increment(ref seen) == 30) cts.Cancel();
            return ValueTask.CompletedTask;
        }, new ReplayOptions { Loop = true, Speed = 0 }, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(Interlocked.Read(ref seen) >= 30);
    }
}
