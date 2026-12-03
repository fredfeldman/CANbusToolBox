using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class VirtualAdapterTests
{
    private static readonly AdapterCapabilities Caps = new() { SupportsFd = true, SupportsXl = true, ListenOnly = true };

    private static (VirtualChannel A, VirtualChannel B) Pair(BusConfig? a = null, BusConfig? b = null)
    {
        var bus = new VirtualBus("test");
        return (
            new VirtualChannel(bus, new DeviceInfo("virtual", "a", "A", Caps), a ?? new BusConfig { Channel = 1 }),
            new VirtualChannel(bus, new DeviceInfo("virtual", "b", "B", Caps), b ?? new BusConfig { Channel = 2 }));
    }

    private static async Task<CanFrame> ReadOneAsync(IBusChannel channel)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await channel.Received.ReadAsync(cts.Token);
    }

    [Fact]
    public async Task FrameSentOnOneChannelArrivesOnTheOther()
    {
        var (a, b) = Pair();
        await using var ownA = a;
        await using var ownB = b;

        await a.SendAsync(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }));

        CanFrame received = await ReadOneAsync(b);
        Assert.Equal(0x123u, received.Id);
        Assert.Equal(FrameDirection.Rx, received.Direction);
        Assert.Equal(2, received.Channel);

        CanFrame echo = await ReadOneAsync(a);
        Assert.Equal(FrameDirection.TxEcho, echo.Direction);
        Assert.Equal(1, echo.Channel);
    }

    [Fact]
    public async Task NoEchoWhenReceiveOwnMessagesIsOff()
    {
        var (a, b) = Pair(new BusConfig { ReceiveOwnMessages = false });
        await using var ownA = a;
        await using var ownB = b;

        await a.SendAsync(CanFrame.Classic(0x1, ReadOnlyMemory<byte>.Empty));
        await ReadOneAsync(b);
        Assert.False(a.Received.TryRead(out CanFrame? _));
    }

    [Fact]
    public async Task ClassicOnlyNodeDoesNotReceiveFdFrames()
    {
        var (a, b) = Pair(new BusConfig { FdEnabled = true }, new BusConfig { FdEnabled = false });
        await using var ownA = a;
        await using var ownB = b;

        await a.SendAsync(CanFrame.Fd(0x10, new byte[12]));
        Assert.False(b.Received.TryRead(out CanFrame? _));
        Assert.Equal(1, b.Status.AdapterErrors);
    }

    [Fact]
    public async Task ListenOnlyChannelRefusesToSend()
    {
        var (a, b) = Pair(new BusConfig { ListenOnly = true });
        await using var ownA = a;
        await using var ownB = b;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendAsync(CanFrame.Classic(0x1, ReadOnlyMemory<byte>.Empty)).AsTask());
    }

    [Fact]
    public async Task FdFrameRefusedWhenFdIsOff()
    {
        var (a, b) = Pair();
        await using var ownA = a;
        await using var ownB = b;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendAsync(CanFrame.Fd(0x1, new byte[8])).AsTask());
    }

    [Fact]
    public async Task DisposedChannelCompletesItsQueueAndStops()
    {
        var (a, b) = Pair();
        await using var ownB = b;
        await a.DisposeAsync();
        Assert.True(a.Received.Completion.IsCompleted);
        Assert.Equal(BusState.Stopped, a.Status.State);
        Assert.Equal(1, b.Bus.MemberCount);
    }

    [Fact]
    public async Task DemoDeviceProducesTrafficIncludingFd()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo demo = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.DemoDeviceId);
        await using IBusChannel channel = await adapter.OpenAsync(demo, new BusConfig { FdEnabled = true });

        var seen = new HashSet<uint>();
        bool sawFd = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(sawFd && seen.Count >= 3))
        {
            CanFrame f = await channel.Received.ReadAsync(cts.Token);
            seen.Add(f.Id);
            sawFd |= f.Format == FrameFormat.Fd;
        }

        Assert.Contains(0x0C0u, seen);
    }

    [Fact]
    public async Task DispatcherFeedsSinksFromAttachedChannel()
    {
        var (a, b) = Pair();
        await using var ownA = a;
        await using var ownB = b;
        await using var dispatcher = new FrameDispatcher();
        var trace = new TraceBuffer(100);
        dispatcher.AddSink(trace);
        dispatcher.Attach(b);

        for (uint i = 0; i < 10; i++) await a.SendAsync(CanFrame.Classic(i, ReadOnlyMemory<byte>.Empty));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (trace.TotalCount < 10 && DateTime.UtcNow < deadline) await Task.Delay(10);

        var got = new List<CanFrame>();
        trace.CopySince(0, got, out _, out _);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (uint)i), got.Select(f => f.Id));
    }
}
