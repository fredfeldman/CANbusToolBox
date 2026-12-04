using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CanToolBox.Adapters.Plin;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class LinFrameTests
{
    [Theory]
    [InlineData(0x00, 0x80)]
    [InlineData(0x01, 0xC1)]
    [InlineData(0x10, 0x50)]
    [InlineData(0x20, 0x20)]
    [InlineData(0x3C, 0x3C)]
    [InlineData(0x3D, 0x7D)]
    [InlineData(0x3F, 0xBF)]
    public void ProtectedIdsHaveTheRightParity(uint id, int pid)
    {
        Assert.Equal((byte)pid, LinBus.ProtectedId(id));
        Assert.Equal(id, LinBus.IdFromProtected((byte)pid));
        Assert.Null(LinBus.IdFromProtected((byte)(pid ^ 0x40)));
    }

    [Fact]
    public void ChecksumsClassicAndEnhanced()
    {
        // The example in the LIN specification: data 4A 55 93 E5 sums (with carry) to 0x19, inverted 0xE6.
        Assert.Equal(0xE6, LinBus.Checksum(0x3C, [0x4A, 0x55, 0x93, 0xE5], classic: false)); // 3C is always classic
        Assert.Equal(0xE6, LinBus.Checksum(0x10, [0x4A, 0x55, 0x93, 0xE5], classic: true));
        // Enhanced adds the protected ID (0x50 for ID 0x10): 0x19 + 0x50 = 0x69, inverted 0x96.
        Assert.Equal(0x96, LinBus.Checksum(0x10, [0x4A, 0x55, 0x93, 0xE5], classic: false));
        Assert.Equal(0xE6, LinBus.Checksum(CanFrame.Lin(0x10, new byte[] { 0x4A, 0x55, 0x93, 0xE5 }, classicChecksum: true)));
    }

    [Fact]
    public void FramesCheckTheirLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CanFrame.Lin(0x40, new byte[1]));
        Assert.Throws<ArgumentException>(() => CanFrame.Lin(0x10, new byte[9]));
        CanFrame diag = CanFrame.Lin(0x3D, new byte[8]);
        Assert.True(diag.Flags.HasFlag(FrameFlags.LinClassicChecksum));
        Assert.Equal("3D", diag.IdText);
        Assert.False(diag.IsCanData);
        Assert.Equal(LinError.Checksum, CanFrame.LinErrorFrame(0x20, LinError.Checksum).LinErrorKind);
    }

    [Theory]
    [InlineData("L12#0102")]
    [InlineData("L12#0102_c")]
    [InlineData("L3C#0A06B200FF7FFFFF")]
    [InlineData("L20#R")]
    [InlineData("L05#")]
    public void TextFormRoundTrips(string text)
    {
        CanFrame frame = CandumpText.Parse(text);
        Assert.True(frame.IsLin);
        Assert.Equal(text, CandumpText.Format(frame));
    }

    [Fact]
    public void FilterAndBusLoadKnowLin()
    {
        Assert.True(FrameFilter.TryParse("lin", out FrameFilter? filter, out _));
        Assert.True(filter.Matches(CanFrame.Lin(0x20, new byte[2])));
        Assert.False(filter.Matches(CanFrame.Classic(0x20, new byte[2])));
        Assert.True(FrameFilter.TryParse("30", out FrameFilter? byId, out _));
        Assert.True(byId.Matches(CanFrame.LinErrorFrame(0x30, LinError.NoResponse)));
        Assert.False(byId.Matches(CanFrame.ErrorFrame()));
        // Header 34 bits + (2 data + checksum) × 10.
        Assert.Equal(64, FrameBitCounter.Count(CanFrame.Lin(0x20, new byte[2])).NominalBits);
    }

    [Fact]
    public void CanXlTextFormRoundTrips()
    {
        CanFrame xl = CandumpText.Parse("45123#81:07:12345678#112233");
        Assert.Equal(FrameFormat.Xl, xl.Format);
        Assert.Equal(0x123u, xl.Id);
        Assert.Equal(new XlFields(0x07, 0x45, 0x12345678), xl.Xl);
        Assert.True(xl.Flags.HasFlag(FrameFlags.SimpleExtendedContent));
        Assert.Equal("45123#81:07:12345678#112233", CandumpText.Format(xl));
        Assert.False(CandumpText.TryParse("45923#80:00:00000000#11", out _, out _)); // priority ID above 7FF
    }

    [Fact]
    public unsafe void PlinStructuresHaveTheHeaderSizes()
    {
        Assert.Equal(13, sizeof(PlinNative.LinMsg));
        Assert.Equal(40, sizeof(PlinNative.LinRcvMsg));
        Assert.Equal(16, (int)Marshal.OffsetOf<PlinNative.LinRcvMsg>(nameof(PlinNative.LinRcvMsg.ErrorFlags)));
        Assert.Equal(24, (int)Marshal.OffsetOf<PlinNative.LinRcvMsg>(nameof(PlinNative.LinRcvMsg.TimeStamp)));
        Assert.Equal(14, sizeof(PlinNative.LinFrameEntry));
    }

    [Fact]
    public void PlinErrorsBecomeLinErrorFrames()
    {
        var msg = new PlinNative.LinRcvMsg { FrameId = LinBus.ProtectedId(0x21), ErrorFlags = PlinNative.ErrSlaveNotResponding };
        CanFrame frame = PlinChannel.ToFrame(msg)!;
        Assert.Equal(0x21u, frame.Id);
        Assert.Equal(LinError.NoResponse, frame.LinErrorKind);
    }
}

public class LinDemoTests
{
    private static async Task<(IBusChannel Channel, ConcurrentQueue<CanFrame> Frames, Task Pump)> OpenAsync()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo device = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.LinDemoDeviceId);
        Assert.True(device.Capabilities.IsLin);
        IBusChannel channel = await adapter.OpenAsync(device, new BusConfig { NominalBitrate = 19_200 });
        var frames = new ConcurrentQueue<CanFrame>();
        Task pump = Task.Run(async () =>
        {
            await foreach (CanFrame f in channel.Received.ReadAllAsync()) frames.Enqueue(f);
        });
        return (channel, frames, pump);
    }

    private static async Task<CanFrame> WaitForAsync(ConcurrentQueue<CanFrame> frames, Func<CanFrame, bool> match)
    {
        for (int i = 0; i < 300; i++)
        {
            CanFrame? hit = frames.FirstOrDefault(match);
            if (hit is not null) return hit;
            await Task.Delay(10);
        }

        throw new TimeoutException("The expected LIN frame never came.");
    }

    [Fact]
    public async Task ScheduleRunsAndHeadersGetAnswers()
    {
        (IBusChannel channel, ConcurrentQueue<CanFrame> frames, Task pump) = await OpenAsync();
        try
        {
            CanFrame sensor = await WaitForAsync(frames, f => f.IsLin && f.Id == 0x20 && !f.IsError);
            Assert.Equal(4, sensor.Length);
            CanFrame sw = await WaitForAsync(frames, f => f.IsLin && f.Id == 0x21);
            Assert.True(sw.Flags.HasFlag(FrameFlags.LinClassicChecksum));

            frames.Clear();
            await channel.SendAsync(CanFrame.LinHeader(0x30));
            CanFrame error = await WaitForAsync(frames, f => f.IsError && f.Id == 0x30);
            Assert.Equal(LinError.NoResponse, error.LinErrorKind);

            // Diagnostic request on 3C, then the header for 3D collects the slave's answer.
            await channel.SendAsync(CanFrame.Lin(0x3C, new byte[] { 0x0A, 0x06, 0xB2, 0x00, 0xFF, 0x7F, 0xFF, 0xFF }));
            await Task.Delay(50);
            await channel.SendAsync(CanFrame.LinHeader(0x3D));
            CanFrame response = await WaitForAsync(frames, f => f.Id == 0x3D && f.Direction == FrameDirection.Rx && !f.IsRemote);
            Assert.Equal(0xF2, response.Data.Span[2]);

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await channel.SendAsync(CanFrame.Classic(0x123, new byte[1])));
        }
        finally
        {
            await channel.DisposeAsync();
            await pump;
        }
    }

    [Fact]
    public async Task LinFramesCannotGoOnACanChannel()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo device = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == "1");
        await using IBusChannel channel = await adapter.OpenAsync(device, new BusConfig());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await channel.SendAsync(CanFrame.Lin(0x10, new byte[2])));
    }
}
