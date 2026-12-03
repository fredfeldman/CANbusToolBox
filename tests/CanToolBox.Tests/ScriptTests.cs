using System.Collections.Concurrent;
using System.Threading.Channels;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Scripting;

namespace CanToolBox.Tests;

internal sealed class RecordingChannel : IBusChannel
{
    private readonly Channel<CanFrame> _received = Channel.CreateUnbounded<CanFrame>();

    public ConcurrentQueue<(CanFrame Frame, double Seconds)> Sent { get; } = new();

    public System.Diagnostics.Stopwatch Clock { get; } = System.Diagnostics.Stopwatch.StartNew();

    public DeviceInfo Device { get; } = new("test", "rec", "Recording channel", new AdapterCapabilities { SupportsFd = true });

    public BusConfig Config { get; } = new() { FdEnabled = true };

    public ChannelReader<CanFrame> Received => _received.Reader;

    public BusStatus Status => new(BusState.ErrorActive, null, null, 0, 0);

    public event EventHandler<BusStatus>? StatusChanged
    {
        add { }
        remove { }
    }

    public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        Sent.Enqueue((frame, Clock.Elapsed.TotalSeconds));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class TestScriptHost : IScriptHost
{
    public IBusChannel? Channel { get; set; } = new RecordingChannel();

    public DbcSet Dbc { get; } = new();

    public ConcurrentQueue<ScriptOutput> Output { get; } = new();

    public RecordingChannel Recorder => (RecordingChannel)Channel!;

    public void Write(ScriptOutput output) => Output.Enqueue(output);

    public string Text(ScriptOutputKind? kind = null) =>
        string.Join("\n", Output.Where(o => kind is null || o.Kind == kind).Select(o => o.Text));
}

public class ScriptRunnerTests
{
    private static async Task WaitFor(Func<bool> condition, TestScriptHost? host = null, int timeoutMs = 10_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met; script output: " + host?.Text());
            await Task.Delay(10);
        }
    }

    private static TestScriptHost HostWithDemoDbc()
    {
        var host = new TestScriptHost();
        host.Dbc.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        return host;
    }

    [Fact]
    public async Task CompileErrorsGiveLineAndColumn()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Broken.csx", host);
        Assert.False(await runner.StartAsync("Print(1);\nSend(undefinedThing);"));
        Assert.Equal(ScriptRunState.Failed, runner.State);
        Assert.Contains("line 2, column 6: CS0103", host.Text(ScriptOutputKind.Error));
        Assert.Empty(ScriptRunner.Check("Print(\"ok\");", "Ok.csx"));
    }

    [Fact]
    public async Task ScriptFinishesWhenItsCodeEndsAndNothingIsLeft()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Seq.csx", host);
        Assert.True(await runner.StartAsync("""
            for (int i = 0; i < 3; i++) { Send($"100#{i:X2}"); await Delay(20); }
            Print("done");
            """));
        await WaitFor(() => runner.State == ScriptRunState.Finished);
        Assert.Equal(["100#00", "100#01", "100#02"], host.Recorder.Sent.Select(s => CandumpText.Format(s.Frame)));
        Assert.Contains("done", host.Text(ScriptOutputKind.Print));
        double[] t = host.Recorder.Sent.Select(s => s.Seconds).ToArray();
        Assert.InRange(t[2] - t[0], 0.030, 0.120);
    }

    [Fact]
    public async Task HandlersSeeReceivedFramesAndTheScriptKeepsRunning()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Echo.csx", host);
        Assert.True(await runner.StartAsync("""
            OnFrame(0x123, f => Send(CanFrame.Classic(0x124, f.Data)));
            int all = 0;
            OnFrame(f => { all++; if (all == 3) Print("three"); });
            """));
        runner.OnFrame(CanFrame.Classic(0x123, new byte[] { 1, 2 }));
        runner.OnFrame(CanFrame.Classic(0x200, new byte[] { 3 }));
        runner.OnFrame(CanFrame.Classic(0x123, new byte[] { 4 }) with { Direction = FrameDirection.Tx }); // own frames are not handled
        runner.OnFrame(CanFrame.Classic(0x123, new byte[] { 5 }));
        await WaitFor(() => host.Recorder.Sent.Count == 2);
        await WaitFor(() => host.Text(ScriptOutputKind.Print).Contains("three", StringComparison.Ordinal));
        Assert.Equal(["124#0102", "124#05"], host.Recorder.Sent.Select(s => CandumpText.Format(s.Frame)));
        Assert.Equal(ScriptRunState.Running, runner.State);
        runner.Stop();
        Assert.Equal(ScriptRunState.Stopped, runner.State);
    }

    [Fact]
    public async Task EveryKeepsItsPeriod()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Every.csx", host);
        Assert.True(await runner.StartAsync("int n = 0; Every(10, () => { Send(\"001#\"); if (++n == 30) Stop(); });"));
        await WaitFor(() => runner.State == ScriptRunState.Stopped && host.Recorder.Sent.Count == 30, host); // its own Stop still sends what it queued
        double[] t = host.Recorder.Sent.Select(s => s.Seconds).ToArray();
        double[] gaps = t.Zip(t.Skip(1), (a, b) => b - a).Order().ToArray();
        Assert.InRange(gaps[gaps.Length / 2], 0.008, 0.012); // the median gap is the 10 ms period
    }

    [Fact]
    public async Task ExceptionsStopTheScriptAndNameTheLine()
    {
        var host = new TestScriptHost();
        using var runner = new ScriptRunner("Throws.csx", host);
        Assert.True(await runner.StartAsync("""
            Print("first");
            After(10, () =>
            {
                throw new InvalidOperationException("boom");
            });
            """));
        await WaitFor(() => runner.State == ScriptRunState.Failed);
        Assert.Contains("InvalidOperationException: boom (line 4)", host.Text(ScriptOutputKind.Error));
    }

    [Fact]
    public async Task DbcMessagesAndSignals()
    {
        TestScriptHost host = HostWithDemoDbc();
        using var runner = new ScriptRunner("Dbc.csx", host);
        Assert.True(await runner.StartAsync("""
            var m = Message("VehicleSpeed");
            m["Speed"] = 61.5;
            m["Gear"] = 3;
            Send(m);
            Send("MultiplexedInfo", new { Page = 2, Odometer = 123456 });
            OnMessage("EngineData", e => { Print($"rpm {e["EngineSpeed"]} coolant {e["CoolantTemp"]} {e.Has("Checksum")}"); Stop(); });
            """));
        DbcMessage engine = host.Dbc.Databases[0].FindByName("EngineData")!;
        runner.OnFrame(engine.ToFrame(engine.Encode(new Dictionary<string, double> { ["EngineSpeed"] = 1500 })));
        await WaitFor(() => runner.State == ScriptRunState.Stopped, host);
        Assert.Contains("rpm 1500 coolant 90 True", host.Text(ScriptOutputKind.Print));
        Assert.Equal(["1A0#061803000000", "310#0240E20100000000"], host.Recorder.Sent.Select(s => CandumpText.Format(s.Frame)));
    }

    [Fact]
    public async Task ConsoleKeepsVariablesBetweenEntries()
    {
        TestScriptHost host = HostWithDemoDbc();
        using var runner = new ScriptRunner("console", host, interactive: true);
        await runner.EvaluateAsync("int x = 20;");
        await runner.EvaluateAsync("x * 2 + 2");
        await runner.EvaluateAsync("Send(\"7DF#02010D\")");
        await runner.EvaluateAsync("nonsense(");
        await runner.EvaluateAsync("Signal(\"VehicleSpeed.Speed\")");
        runner.OnFrame(CanFrame.Classic(0x1A0, new byte[] { 0x06, 0x18, 3, 0, 0, 0 }));
        await Task.Delay(50);
        await runner.EvaluateAsync("Signal(\"Speed\")");
        Assert.Equal(["42", "61.5"], host.Output.Where(o => o.Kind == ScriptOutputKind.Result).Select(o => o.Text));
        Assert.Contains("CS1026", host.Text(ScriptOutputKind.Error));
        await WaitFor(() => host.Recorder.Sent.Count == 1);
        Assert.Equal(ScriptRunState.Running, runner.State);
    }

    [Fact]
    public async Task SendingWhileNotConnectedWarnsOnce()
    {
        var host = new TestScriptHost { Channel = null };
        using var runner = new ScriptRunner("Offline.csx", host);
        Assert.True(await runner.StartAsync("Send(\"001#\"); Send(\"002#\"); await Delay(50);"));
        await WaitFor(() => runner.State == ScriptRunState.Finished, host);
        Assert.Single(host.Output, o => o.Text.StartsWith("Not connected", StringComparison.Ordinal));
    }

    [Fact]
    public void ExampleScriptsCompile()
    {
        foreach ((string name, string code) in ScriptLibrary.Examples)
        {
            Assert.True(ScriptRunner.Check(code, name + ".csx").Count == 0, $"{name}: {string.Join("; ", ScriptRunner.Check(code, name + ".csx"))}");
        }
    }

    [Fact]
    public void ReadmeExampleCompiles()
    {
        const string code = """
            OnFrame(0x7DF, request => Send("VehicleSpeed", new { Speed = 50, Gear = 3 }));
            var engine = Message("EngineData");
            int counter = 0;
            Every(10, () =>
            {
                engine["EngineSpeed"] = 2000 + 1000 * Math.Sin(Now);
                engine["AliveCounter"] = counter++ & 0x0F;
                engine.Data[7] = (byte)(engine.Data.Take(7).Sum(b => b) ^ 0xFF);
                Send(engine);
            });
            """;
        Assert.Empty(ScriptRunner.Check(code, "Readme.csx"));
    }

    [Fact]
    public void LibraryKeepsScriptsAsFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cantoolbox-scripts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new ScriptLibrary(folder);
            library.AddExamplesOnce();
            Assert.Equal(ScriptLibrary.Examples.Count, library.List().Count);
            library.Delete("Hello");
            library.AddExamplesOnce(); // only once: the deleted example stays deleted
            Assert.DoesNotContain("Hello", library.List());

            library.Save("Mine", "Print(1);");
            Assert.Equal("New script", library.FreeName());
            library.Save("New script", string.Empty);
            Assert.Equal("New script 2", library.FreeName());
            library.Rename("Mine", "Ours");
            Assert.Equal("Print(1);", library.Load("Ours"));
            Assert.Throws<ArgumentException>(() => library.Save("a/b", string.Empty));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
