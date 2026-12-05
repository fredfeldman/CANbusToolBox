using System.Collections.Concurrent;
using System.Threading.Channels;
using CanToolBox.Core;
using CanToolBox.Scripting;

namespace CanToolBox.Tests;

/// <summary>A channel whose sends wait at a gate the test opens.</summary>
internal sealed class GatedChannel : IBusChannel
{
    private readonly Channel<CanFrame> _received = Channel.CreateUnbounded<CanFrame>();

    public SemaphoreSlim Gate { get; } = new(0);

    public ConcurrentQueue<CanFrame> Sent { get; } = new();

    public DeviceInfo Device { get; } = new("test", "gated", "Gated channel", new AdapterCapabilities());

    public BusConfig Config { get; } = new();

    public ChannelReader<CanFrame> Received => _received.Reader;

    public BusStatus Status => new(BusState.ErrorActive, null, null, 0, 0);

    public event EventHandler<BusStatus>? StatusChanged
    {
        add { }
        remove { }
    }

    public async ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        Sent.Enqueue(frame);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class Phase7ScriptTests
{
    private static async Task WaitFor(Func<bool> condition, TestScriptHost host, int timeoutMs = 10_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met; script output: " + host.Text());
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task StartReturnsWhenAScriptThatNeverAwaitsIsStopped()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Blocks.csx", host);

        // Blocks the script's own thread: the delay's timer runs on that thread too, so it never fires.
        Task<bool> start = runner.StartAsync("Delay(100).Wait();");
        await WaitFor(() => runner.State == ScriptRunState.Running, host);
        await Task.Delay(300);
        Assert.False(start.IsCompleted);

        runner.Stop();
        Task done = await Task.WhenAny(start, Task.Delay(2_000));
        Assert.Same(start, done);
        Assert.Equal(ScriptRunState.Stopped, runner.State);
    }

    [Fact]
    public async Task StopReturnsAndSaysSoWhenTheScriptThreadStaysBusy()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Busy.csx", host);
        Task<bool> start = runner.StartAsync("System.Threading.Thread.Sleep(2500);");
        await WaitFor(() => runner.State == ScriptRunState.Running, host);
        await Task.Delay(100);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        runner.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Stop took {sw.ElapsedMilliseconds} ms");
        Assert.Same(start, await Task.WhenAny(start, Task.Delay(1_000)));
        await WaitFor(() => host.Text(ScriptOutputKind.Error).Contains("still busy", StringComparison.Ordinal), host, 3_000);
    }

    [Fact]
    public async Task ConsoleEvaluationEndsWhenTheSessionIsReset()
    {
        var host = new TestScriptHost();
        var runner = new ScriptRunner("console", host, interactive: true);
        await runner.EvaluateAsync("int x = 1;");
        Task stuck = runner.EvaluateAsync("System.Threading.Thread.Sleep(2000);");
        await Task.Delay(300);
        Assert.False(stuck.IsCompleted);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        runner.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Dispose took {sw.ElapsedMilliseconds} ms");
        Assert.Same(stuck, await Task.WhenAny(stuck, Task.Delay(1_000)));
        await runner.EvaluateAsync("x"); // after a reset nothing runs, and nothing waits
    }

    [Fact]
    public async Task OpeningAClientAfterTheScriptEndedThrows()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Late.csx", host);
        Assert.True(await runner.StartAsync("await Delay(10_000);"));
        runner.Stop();
        Assert.Throws<InvalidOperationException>(() => runner.Api.OpenIsoTp(0x7E0, 0x7E8));
        Assert.Throws<InvalidOperationException>(() => runner.Api.OpenObd());
    }

    [Fact]
    public async Task ProtocolClientFramesGoAheadOfQueuedSends()
    {
        var channel = new GatedChannel();
        var host = new TestScriptHost { Channel = channel };
        using var runner = new ScriptRunner("Bulk.csx", host);
        Assert.True(await runner.StartAsync("""
            OnFrame(f => { });
            for (int i = 0; i < 100; i++) Send("100#00");
            """));

        // The first bulk frame is at the adapter, waiting at the gate; the rest are queued behind it.
        await Task.Delay(100);
        ValueTask flowControl = runner.SendForClientAsync(CanFrame.Classic(0x7E0, new byte[] { 0x30, 0, 0 }), CancellationToken.None);
        channel.Gate.Release(1_000);
        await flowControl;
        await WaitFor(() => channel.Sent.Count == 101, host);
        CanFrame[] sent = [.. channel.Sent];
        Assert.Equal(0x100u, sent[0].Id);
        Assert.Equal(0x7E0u, sent[1].Id);
        Assert.All(sent.Skip(2), f => Assert.Equal(0x100u, f.Id));
    }

    [Fact]
    public async Task ScriptsRunFromACollectibleContextAndKeepLineNumbers()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Unloadable.csx", host);
        Assert.True(await runner.StartAsync("""
            Print("hello");
            After(1, () =>
            {
                throw new InvalidOperationException("late");
            });
            """));
        Assert.True(runner.IsCollectible);
        await WaitFor(() => runner.State == ScriptRunState.Failed, host);
        Assert.Contains("hello", host.Text(ScriptOutputKind.Print));
        Assert.Contains("InvalidOperationException: late (line 4)", host.Text(ScriptOutputKind.Error));
    }
}
