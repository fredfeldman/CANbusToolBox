using System.Xml.Linq;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Cli;
using CanToolBox.Core;
using CanToolBox.Logging;
using CanToolBox.Scripting;

namespace CanToolBox.Tests;

/// <summary>The command line: values, arguments and every command, on virtual buses.</summary>
public sealed class CommandLineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ctb-cli-" + Guid.NewGuid().ToString("N"));
    private readonly VirtualBusNetwork _network = new();

    public CommandLineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private static string Dbc => DbcParserTests.SamplePath();

    private async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, _network);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>A log of <paramref name="count"/> frames of 0x100 and 0x200, 10 ms apart.</summary>
    private string WriteLog(string name, int count = 20)
    {
        string path = P(name);
        using ILogWriter w = LogFormats.CreateWriter(path, new LogWriterOptions(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), 0));
        for (int i = 0; i < count; i++)
        {
            w.Write(CanFrame.Classic(i % 2 == 0 ? 0x100u : 0x200u, new byte[] { (byte)i, 0, 0, 0, 0, 0, 0, 0 }) with { TimestampNs = i * 10_000_000L, Channel = 1 });
        }

        return path;
    }

    [Theory]
    [InlineData("30s", 30_000)]
    [InlineData("500ms", 500)]
    [InlineData("10m", 600_000)]
    [InlineData("2min", 120_000)]
    [InlineData("1.5h", 5_400_000)]
    [InlineData("2", 2_000)]
    public void DurationsAsTyped(string text, double ms)
    {
        Assert.True(CliValues.TryParseDuration(text, out TimeSpan t));
        Assert.Equal(ms, t.TotalMilliseconds, 3);
    }

    [Theory]
    [InlineData("500k", 500_000)]
    [InlineData("1M", 1_000_000)]
    [InlineData("19.2k", 19_200)]
    [InlineData("250000", 250_000)]
    public void BitratesAsTyped(string text, int bps)
    {
        Assert.True(CliValues.TryParseBitrate(text, out int v));
        Assert.Equal(bps, v);
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("-5s")]
    [InlineData("")]
    public void NotADuration(string text) => Assert.False(CliValues.TryParseDuration(text, out _));

    [Fact]
    public void ArgumentsAndOptions()
    {
        CliOption[] known = [new("device", "D", "d"), new("fd", null, "f"), new("dbc", "F", "x", Repeatable: true), new("output", "F", "o")];
        CliArgs a = CliArgs.Parse(["in.blf", "--device", "virtual:demo", "--fd", "--dbc=a.dbc", "--dbc", "b.dbc", "-o", "out.asc", "-5"], known);
        Assert.Equal(["in.blf", "-5"], a.Values); // a negative number is a value, not an option
        Assert.Equal("virtual:demo", a.Get("device"));
        Assert.True(a.Has("fd"));
        Assert.Equal(["a.dbc", "b.dbc"], a.All("dbc"));
        Assert.Equal("out.asc", a.Get("output"));

        Assert.Contains("Unknown option --colour", Assert.Throws<UsageException>(() => CliArgs.Parse(["--colour"], known)).Message);
        Assert.Contains("needs a value", Assert.Throws<UsageException>(() => CliArgs.Parse(["--device"], known)).Message);
        Assert.Contains("given twice", Assert.Throws<UsageException>(() => CliArgs.Parse(["--device", "a", "--device", "b"], known)).Message);
        Assert.Contains("takes no value", Assert.Throws<UsageException>(() => CliArgs.Parse(["--fd=yes"], known)).Message);
    }

    [Fact]
    public async Task HelpAndMistakes()
    {
        (int code, string output, _) = await Run();
        Assert.Equal(0, code);
        Assert.Contains("record", output);
        Assert.Contains("test", output);

        (code, output, _) = await Run("record", "--help");
        Assert.Equal(0, code);
        Assert.Contains("--split-mb", output);

        (code, _, string error) = await Run("fly");
        Assert.Equal(2, code);
        Assert.Contains("'fly' is not a command", error);

        (code, _, error) = await Run("record", "--device", "virtual:demo");
        Assert.Equal(2, code);
        Assert.Contains("--output is required", error);

        (code, _, error) = await Run("record", "--device", "virtual:nothing", "-o", P("x.blf"));
        Assert.Equal(3, code);
        Assert.Contains("virtual:demo", error); // lists the devices there are

        (code, _, error) = await Run("record", "--device", "virtual:demo", "-o", P("x.blf"), "--split-mb", "0.001");
        Assert.Equal(2, code);
        Assert.Contains("--split-mb", error);

        (code, _, error) = await Run("record", "--device", "virtual:demo", "-o", P("x.blf"), "--start", "Speed > 3");
        Assert.Equal(2, code);
        Assert.Contains("--dbc", error); // a signal trigger needs a DBC
    }

    [Fact]
    public async Task ListsDevices()
    {
        (int code, string output, _) = await Run("devices");
        Assert.Equal(0, code);
        Assert.Contains("virtual:demo", output);
        Assert.Contains("virtual:lin-demo", output);
    }

    [Fact]
    public async Task RecordsForAWhile()
    {
        (int code, string output, string error) = await Run("record", "--device", "virtual:demo", "-o", P("demo.blf"), "--duration", "1s", "--filter", "0C0");
        Assert.True(code == 0, error);
        Assert.Contains("Time is up", output);
        CanFrame[] frames = [.. LogFormats.ReadFrames(P("demo.blf"))];
        Assert.InRange(frames.Length, 20, 200); // EngineData every 10 ms
        Assert.All(frames, f => Assert.Equal(0x0C0u, f.Id));
    }

    [Fact]
    public async Task RecordStopsAtTheStopTrigger()
    {
        (int code, string output, string error) = await Run(
            "record", "--device", "virtual:demo", "-o", P("trig.asc"), "--start", "0C0", "--stop", "VehicleSpeed.Speed >= 0", "--dbc", Dbc, "--duration", "20s");
        Assert.True(code == 0, error);
        Assert.Contains("Stopped by the trigger", output);
        Assert.NotEmpty(LogFormats.ReadFrames(P("trig.asc")));
    }

    [Fact]
    public async Task ConvertsBetweenFormats()
    {
        string blf = WriteLog("in.blf");
        (int code, string output, string error) = await Run("convert", blf, P("out.asc"), "--filter", "100");
        Assert.True(code == 0, error);
        Assert.Contains("Wrote 10 of 20 frames", output);
        CanFrame[] frames = [.. LogFormats.ReadFrames(P("out.asc"))];
        Assert.Equal(10, frames.Length);
        Assert.Equal(20_000_000L, frames[1].TimestampNs); // times kept
        using ILogReader r = LogFormats.OpenReader(P("out.asc"));
        _ = r.ReadFrames().First();
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), r.StartTime!.Value.ToUniversalTime()); // start time kept

        (code, _, string err) = await Run("convert", blf, blf);
        Assert.Equal(2, code);
        Assert.Contains("cannot be the input", err);
        (code, _, err) = await Run("convert", blf, P("out.xyz"));
        Assert.Equal(2, code);
        Assert.Contains("not a known log format", err);
    }

    [Fact]
    public async Task ExportsSignals()
    {
        // EngineData (0C0) from the demo DBC: EngineSpeed is the first 16 bits × 0.25.
        string path = P("engine.trc");
        using (ILogWriter w = LogFormats.CreateWriter(path, LogWriterOptions.Now() with { StartNs = 0 }))
        {
            for (int i = 0; i < 5; i++) w.Write(CanFrame.Classic(0x0C0, new byte[] { 0x40, 0x1F, 90, 50, 0, 0, 0, 0 }) with { TimestampNs = i * 100_000_000L, Channel = 1 });
        }

        (int code, string output, string error) = await Run("export", path, P("sig.csv"), "--dbc", Dbc);
        Assert.True(code == 0, error);
        Assert.Contains("Exported 5 signals, 5 rows", output);
        string[] lines = File.ReadAllLines(P("sig.csv"));
        Assert.StartsWith("Time [s],EngineData.EngineSpeed [rpm]", lines[0]);
        Assert.StartsWith("0.100000,2000,", lines[2]);

        (code, _, error) = await Run("export", path, P("sig.csv"));
        Assert.Equal(2, code);
        Assert.Contains("--dbc", error);
        (code, _, _) = await Run("export", path, P("sig.mf4"), "--dbc", Dbc);
        Assert.Equal(0, code);
        Assert.True(new FileInfo(P("sig.mf4")).Length > 0);
    }

    [Fact]
    public async Task ReplaysOntoABus()
    {
        string log = WriteLog("replay.csv");
        await using VirtualChannel listener = new(_network.GetOrCreate(VirtualAdapter.SharedBusName), new DeviceInfo("virtual", "2", "Virtual 2", new AdapterCapabilities()), new BusConfig { Channel = 2 });
        (int code, string output, string error) = await Run("replay", log, "--device", "virtual:1", "--speed", "0", "--filter", "200");
        Assert.True(code == 0, error);
        Assert.Contains("10 frames sent", output);
        var got = new List<CanFrame>();
        while (listener.Received.TryRead(out CanFrame? f)) got.Add(f);
        Assert.Equal(10, got.Count(f => f.Id == 0x200 && f.Direction == FrameDirection.Rx));
    }

    [Fact]
    public async Task ReplayRefusesAListenOnlyBus()
    {
        (int code, _, string error) = await Run("replay", WriteLog("lo.blf"), "--device", "virtual:1", "--listen-only");
        Assert.Equal(2, code);
        Assert.Contains("listen-only", error);
    }

    [Fact]
    public async Task TestSequencePassesWithReports()
    {
        string script = P("ok.csx");
        File.WriteAllText(script, """
            await Test("engine data", async () => CheckEqual(8, (await WaitForFrame(0x0C0, 1000)).Data.Length, "length"));
            await Test("engine speed", async () => CheckRange(await WaitForSignal("EngineSpeed", 1000), 0, 8000, "EngineSpeed"));
            var uds = OpenUds();
            uds.ResponseTimeout = TimeSpan.FromSeconds(5); // slow CI runners have missed the 1 s default
            await Test("VIN", async () => CheckEqual("CTBDEMO0123456789", Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF190)), "VIN"));
            """);
        (int code, string output, string error) = await Run("test", script, "--device", "virtual:demo", "--dbc", Dbc, "--junit", P("r.xml"), "--html", P("r.html"), "--log", P("bus.blf"));
        Assert.True(code == 0, output + error);
        Assert.Contains("PASSED: 3 passed, 0 failed, 0 errors", output);

        XElement suite = XDocument.Load(P("r.xml")).Root!.Element("testsuite")!;
        Assert.Equal("3", (string?)suite.Attribute("tests"));
        Assert.Equal("0", (string?)suite.Attribute("failures"));
        Assert.Equal(["engine data", "engine speed", "VIN"], suite.Elements("testcase").Select(t => (string?)t.Attribute("name")));
        string html = File.ReadAllText(P("r.html"));
        Assert.Contains("PASSED", html);
        Assert.Contains("Virtual: demo traffic", html);
        Assert.NotEmpty(LogFormats.ReadFrames(P("bus.blf"))); // the traffic of the run was recorded
    }

    [Fact]
    public async Task TestSequenceReportsFailures()
    {
        string script = P("bad.csx");
        File.WriteAllText(script, """
            await Test("passes", () => Check(true, "fine"));
            await Test("out of range", () => CheckRange(12.5, 0, 10, "Voltage <&>"));
            await Test("no answer", async () => await WaitForFrame(0x555, 100));
            await Test("throws", () => { throw new InvalidOperationException("boom"); });
            Print("after the tests");
            """);
        (int code, string output, string error) = await Run("test", script, "--device", "virtual:demo", "--junit", P("bad.xml"), "--html", P("bad.html"));
        Assert.Equal(1, code);
        Assert.Contains("FAILED: 1 passed, 2 failed, 1 error", output);
        Assert.Contains("after the tests", output); // a failed test does not end the sequence
        Assert.Contains("FAIL  out of range: Voltage <&> = 12.5, expected 0 to 10", error);
        Assert.Contains("No frame 555 within 100 ms", error);

        XElement suite = XDocument.Load(P("bad.xml")).Root!.Element("testsuite")!;
        Assert.Equal("2", (string?)suite.Attribute("failures"));
        Assert.Equal("1", (string?)suite.Attribute("errors"));
        XElement[] cases = [.. suite.Elements("testcase")];
        Assert.Null(cases[0].Element("failure"));
        Assert.Equal("Voltage <&> = 12.5, expected 0 to 10", (string?)cases[1].Element("failure")!.Attribute("message"));
        Assert.NotNull(cases[3].Element("error"));
        Assert.Contains("Voltage &lt;&amp;&gt;", File.ReadAllText(P("bad.html"))); // escaped
    }

    [Fact]
    public async Task ScriptThatDoesNotCompileIsAnError()
    {
        string script = P("broken.csx");
        File.WriteAllText(script, "await Test(\"x\", () => Chek(true, \"y\"));");
        (int code, string output, _) = await Run("test", script, "--junit", P("broken.xml"));
        Assert.Equal(1, code);
        Assert.Contains("does not compile", output);
        Assert.Contains("CS0103", output);
        XElement suite = XDocument.Load(P("broken.xml")).Root!.Element("testsuite")!;
        Assert.Equal("1", (string?)suite.Attribute("errors"));
        Assert.Equal("(script)", (string?)suite.Element("testcase")!.Attribute("name"));
    }

    [Fact]
    public async Task TestTimesOut()
    {
        string script = P("slow.csx");
        File.WriteAllText(script, "await Test(\"forever\", async () => await Delay(60_000));");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (int code, string output, _) = await Run("test", script, "--timeout", "1s");
        Assert.Equal(1, code);
        Assert.Contains("time limit", output);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ScriptWithoutTestsIsNotAPass()
    {
        string script = P("none.csx");
        File.WriteAllText(script, "Print(1 + 1);");
        (int code, string output, _) = await Run("test", script);
        Assert.Equal(1, code);
        Assert.Contains("ran no Test", output);
    }

    [Fact]
    public async Task RunsAScript()
    {
        string script = P("send.csx");
        File.WriteAllText(script, """
            Print($"connected {IsConnected}");
            await SendAsync(CanFrame.Classic(0x321, new byte[] { 1, 2, 3 }));
            """);
        await using VirtualChannel listener = new(_network.GetOrCreate(VirtualAdapter.SharedBusName), new DeviceInfo("virtual", "2", "Virtual 2", new AdapterCapabilities()), new BusConfig { Channel = 2 });
        (int code, string output, string error) = await Run("run", script, "--device", "virtual:1");
        Assert.True(code == 0, output + error);
        Assert.Contains("connected True", output);
        Assert.True(listener.Received.TryRead(out CanFrame? got));
        Assert.Equal(0x321u, got!.Id);

        File.WriteAllText(script, "throw new InvalidOperationException(\"broken\");");
        (code, _, error) = await Run("run", script);
        Assert.Equal(1, code);
        Assert.Contains("broken", error);
    }

    [Fact]
    public async Task PlaysALogAsTheBus()
    {
        string log = WriteLog("bus.blf", 3000); // 30 s in real time: frames still come once the script has compiled, even on a slow runner
        string script = P("count.csx");
        File.WriteAllText(script, """
            await Test("frames from the log", async () => CheckEqual(0x200u, (await WaitForFrame(0x200, 2000)).Id, "id"));
            """);
        (int code, string output, string error) = await Run("test", script, "--device", log, "--playback-speed", "1");
        Assert.True(code == 0, output + error);
    }
}

/// <summary>The report writers on their own.</summary>
public class TestReportTests
{
    [Fact]
    public void JUnitCountsAndControlCharacters()
    {
        var report = new TestReport("suite.csx", [new("a", TestOutcome.Passed, TimeSpan.FromMilliseconds(12), null), new("b", TestOutcome.Failed, TimeSpan.FromSeconds(1.5), "bad\u0001byte")], DateTimeOffset.Now, TimeSpan.FromSeconds(2));
        var w = new StringWriter();
        report.WriteJUnit(w);
        XElement suite = XDocument.Parse(w.ToString()).Root!.Element("testsuite")!; // parses: the control character is gone
        Assert.Equal("2", (string?)suite.Attribute("tests"));
        Assert.Equal("1", (string?)suite.Attribute("failures"));
        Assert.Equal("1.5", (string?)suite.Elements("testcase").Last().Attribute("time"));
        Assert.Equal("badbyte", (string?)suite.Elements("testcase").Last().Element("failure")!.Attribute("message"));
        Assert.False(report.AllPassed);
        Assert.Equal("1 passed, 1 failed, 0 errors (2.0 s)", report.Summary());
    }

    [Fact]
    public void NoTestsIsNotAllPassed()
    {
        Assert.False(new TestReport("x", [], DateTimeOffset.Now, TimeSpan.Zero).AllPassed);
        Assert.True(new TestReport("x", [new("a", TestOutcome.Passed, TimeSpan.Zero, null)], DateTimeOffset.Now, TimeSpan.Zero).AllPassed);
    }
}
