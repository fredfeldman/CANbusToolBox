using CanToolBox.Core;

namespace CanToolBox.Tests;

public class DlcTests
{
    [Theory]
    [InlineData(8, 8)]
    [InlineData(9, 12)]
    [InlineData(12, 24)]
    [InlineData(13, 32)]
    [InlineData(15, 64)]
    public void FdDlcMapsToLength(int dlc, int length)
    {
        Assert.Equal(length, Dlc.ToLength(dlc, FrameFormat.Fd));
        Assert.Equal(dlc, Dlc.FromLength(length, FrameFormat.Fd));
    }

    [Fact]
    public void ClassicDlcAboveEightStillMeansEightBytes()
    {
        Assert.Equal(8, Dlc.ToLength(15, FrameFormat.Classic));
    }

    [Fact]
    public void XlDlcIsLengthMinusOne()
    {
        Assert.Equal(2048, Dlc.ToLength(2047, FrameFormat.Xl));
        Assert.Equal(0, Dlc.FromLength(1, FrameFormat.Xl));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(9, 12)]
    [InlineData(33, 48)]
    [InlineData(64, 64)]
    public void RoundsUpToNextFdLength(int length, int expected) => Assert.Equal(expected, Dlc.RoundUpFdLength(length));

    [Fact]
    public void NineBytesIsNotAnFdLength() => Assert.Throws<ArgumentOutOfRangeException>(() => Dlc.FromLength(9, FrameFormat.Fd));
}

public class CanFrameTests
{
    [Fact]
    public void RejectsStandardIdAboveElevenBits() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CanFrame.Classic(0x800, new byte[1]));

    [Fact]
    public void AcceptsTwentyNineBitIdWhenExtended() =>
        Assert.Equal(0x1FFFFFFFu, CanFrame.Classic(0x1FFFFFFF, new byte[1], extended: true).Id);

    [Fact]
    public void RejectsClassicFrameLongerThanEightBytes() =>
        Assert.Throws<ArgumentException>(() => CanFrame.Classic(0x100, new byte[9]));

    [Fact]
    public void ClassicFrameCanCarryDlcAboveEightWithEightBytes()
    {
        CanFrame frame = CanFrame.Classic(0x100, new byte[8], dlc: 15);
        Assert.Equal(15, frame.Dlc);
        Assert.Equal(8, frame.Length);
    }

    [Fact]
    public void RejectsFdFrameWithInvalidLength() =>
        Assert.Throws<ArgumentException>(() => CanFrame.Fd(0x100, new byte[9]));

    [Fact]
    public void PadFdFillsUpToValidLength()
    {
        byte[] padded = CanFrame.PadFd([1, 2, 3, 4, 5, 6, 7, 8, 9], 0xCC);
        Assert.Equal(12, padded.Length);
        Assert.Equal(0xCC, padded[11]);
        Assert.Equal(9, CanFrame.Fd(0x100, padded).Dlc);
    }

    [Fact]
    public void XlFrameChecksPriorityAndLength()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CanFrame.XlFrame(0x800, new byte[1], default));
        Assert.Throws<ArgumentException>(() => CanFrame.XlFrame(0x100, ReadOnlyMemory<byte>.Empty, default));
        CanFrame frame = CanFrame.XlFrame(0x100, new byte[2048], new XlFields(1, 2, 3));
        Assert.Equal(2047, frame.Dlc);
        Assert.Equal(FrameFormat.Xl, frame.Format);
    }

    [Fact]
    public void ContentEqualsIgnoresMetadataButComparesBytes()
    {
        CanFrame a = CanFrame.Classic(0x123, new byte[] { 1, 2 });
        CanFrame b = CanFrame.Classic(0x123, new byte[] { 1, 2 }) with { Channel = 2, TimestampNs = 99 };
        CanFrame c = CanFrame.Classic(0x123, new byte[] { 1, 3 });
        Assert.True(a.ContentEquals(b));
        Assert.False(a.ContentEquals(c));
    }
}

public class CandumpTextTests
{
    [Theory]
    [InlineData("123#DEADBEEF")]
    [InlineData("1F334455#11")]
    [InlineData("123#")]
    [InlineData("123#R")]
    [InlineData("123#R4")]
    [InlineData("123##1AABB")]
    [InlineData("123##3")]
    [InlineData("123#1122334455667788_F")]
    public void RoundTrips(string text) => Assert.Equal(text, CandumpText.Format(CandumpText.Parse(text)));

    [Fact]
    public void AcceptsDotsAndLowerCase()
    {
        CanFrame frame = CandumpText.Parse("7df#02.01.0c");
        Assert.Equal(0x7DFu, frame.Id);
        Assert.Equal(new byte[] { 2, 1, 0x0C }, frame.Data.ToArray());
    }

    [Fact]
    public void ParsesFdFlags()
    {
        CanFrame frame = CandumpText.Parse("123##2" + new string('0', 24));
        Assert.Equal(FrameFormat.Fd, frame.Format);
        Assert.False(frame.BitRateSwitch);
        Assert.True(frame.ErrorStateIndicator);
        Assert.Equal(12, frame.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12#00")]
    [InlineData("123#0")]
    [InlineData("123#XYZW")]
    [InlineData("800#00")]
    [InlineData("123#112233445566778899")]
    [InlineData("123##1" + "000000000000000000")] // 9 bytes: not an FD length
    public void RejectsBadInput(string text)
    {
        Assert.False(CandumpText.TryParse(text, out _, out string? error));
        Assert.False(string.IsNullOrEmpty(error));
    }
}

public class BitTimingTests
{
    // SJA1000-style registers on an 8 MHz CAN clock.
    private static readonly BitTimingConstraints Sja1000 = new(8_000_000, 1, 64, 1, 16, 1, 8, 4);

    // M_CAN data-phase registers on an 80 MHz clock.
    private static readonly BitTimingConstraints MCanData = new(80_000_000, 1, 32, 1, 32, 1, 16, 16);

    [Fact]
    public void FindsExactNominalTiming()
    {
        BitTimingSegments s = BitTimingCalculator.Calculate(Sja1000, 500_000, 0.875)!.Value;
        Assert.Equal(500_000, s.Bitrate(Sja1000.ClockHz));
        Assert.Equal(0.875, s.SamplePoint, 3);
        Assert.Equal(16, s.QuantaPerBit);
    }

    [Fact]
    public void FindsExactFdDataTiming()
    {
        BitTimingSegments s = BitTimingCalculator.Calculate(MCanData, 2_000_000, 0.75)!.Value;
        Assert.Equal(2_000_000, s.Bitrate(MCanData.ClockHz));
        Assert.Equal(0.75, s.SamplePoint, 3);
        Assert.Equal(1, s.Brp); // most quanta wins
        Assert.True(s.Sjw <= s.Tseg2);
    }

    [Fact]
    public void ReturnsNullWhenClockCannotDivideExactly() =>
        Assert.Null(BitTimingCalculator.Calculate(Sja1000, 33_333, 0.875));
}

public class TraceBufferTests
{
    private static CanFrame F(uint id) => CanFrame.Classic(id, ReadOnlyMemory<byte>.Empty);

    [Fact]
    public void ReadsOnlyNewFrames()
    {
        var buffer = new TraceBuffer(10);
        buffer.Add(F(1));
        buffer.Add(F(2));
        var got = new List<CanFrame>();
        buffer.CopySince(0, got, out long next, out long lost);
        Assert.Equal(2, got.Count);
        Assert.Equal(0, lost);

        buffer.Add(F(3));
        got.Clear();
        buffer.CopySince(next, got, out next, out _);
        Assert.Equal([3u], got.Select(f => f.Id));
        Assert.Equal(3, next);
    }

    [Fact]
    public void ReportsFramesOverwrittenBeforeTheyWereRead()
    {
        var buffer = new TraceBuffer(4);
        for (uint i = 0; i < 10; i++) buffer.Add(F(i));
        var got = new List<CanFrame>();
        buffer.CopySince(0, got, out long next, out long lost);
        Assert.Equal(6, lost);
        Assert.Equal([6u, 7u, 8u, 9u], got.Select(f => f.Id));
        Assert.Equal(10, next);
    }

    [Fact]
    public void ClearHidesOldFramesWithoutCountingThemLost()
    {
        var buffer = new TraceBuffer(10);
        buffer.Add(F(1));
        buffer.Clear();
        buffer.Add(F(2));
        var got = new List<CanFrame>();
        buffer.CopySince(0, got, out _, out long lost);
        Assert.Equal([2u], got.Select(f => f.Id));
        Assert.Equal(0, lost);
    }

    [Fact]
    public void RespectsMaxCount()
    {
        var buffer = new TraceBuffer(10);
        for (uint i = 0; i < 5; i++) buffer.Add(F(i));
        var got = new List<CanFrame>();
        buffer.CopySince(0, got, out long next, out _, maxCount: 2);
        Assert.Equal(2, got.Count);
        Assert.Equal(2, next);
    }
}
