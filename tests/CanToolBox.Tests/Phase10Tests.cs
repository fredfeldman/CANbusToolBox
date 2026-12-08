using CanToolBox.App;
using CanToolBox.App.Recording;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

/// <summary>Recording with triggers, a pre-trigger buffer, re-arming and file splitting.</summary>
public class TriggeredRecordingTests : IDisposable
{
    private const long Ms = 1_000_000;

    private const string Dbc = """
        VERSION ""

        BU_: Engine

        BO_ 256 Engine: 8 Engine
         SG_ Speed : 0|16@1+ (0.25,0) [0|16383.75] "rpm" Vector__XXX
         SG_ Gear : 16|4@1+ (1,0) [0|15] "" Vector__XXX

        BO_ 512 Body: 8 Engine
         SG_ Speed : 0|8@1+ (1,0) [0|255] "km/h" Vector__XXX

        VAL_ 256 Gear 0 "Park" 1 "Reverse" 2 "Neutral" 3 "Drive" ;
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("ctb-rec-").FullName;
    private readonly List<ListWriter> _opened = [];

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private string PathFor(string name) => Path.Combine(_dir, name);

    private LogRecorder Start(RecordingOptions options, string name = "trace.blf") =>
        LogRecorder.Start(PathFor(name), options, Open, () => 0, autoTick: false);

    private LogRecorder.Part Open(string path, LogWriterOptions options)
    {
        var writer = new ListWriter(path, options);
        _opened.Add(writer);
        return new LogRecorder.Part(writer, () => writer.Frames.Count * 100L);
    }

    private static CanFrame At(long ms, uint id = 0x100, byte value = 0) =>
        CanFrame.Classic(id, new byte[] { value }) with { TimestampNs = ms * Ms };

    /// <summary>Frames every 100 ms from 0 to <paramref name="untilMs"/>, with extra frames where given.</summary>
    private static void Feed(LogRecorder r, long untilMs, params (long Ms, uint Id)[] extra)
    {
        for (long t = 0; t <= untilMs; t += 100)
        {
            r.OnFrame(At(t));
            foreach ((long ms, uint id) in extra.Where(e => e.Ms == t)) r.OnFrame(At(ms, id));
        }
    }

    [Fact]
    public async Task StartTriggerKeepsThePreTriggerTraffic()
    {
        LogRecorder r = Start(new RecordingOptions { Start = FrameTrigger.Parse("7DF"), PreTrigger = TimeSpan.FromSeconds(1) });
        Assert.Equal(RecorderState.Waiting, r.State);
        Feed(r, 3000, (2000, 0x7DF));
        await r.DisposeAsync();

        ListWriter w = Assert.Single(_opened);
        Assert.Equal(PathFor("trace.blf"), w.Path); // one file: not numbered
        Assert.Equal(1000 * Ms, w.Frames[0].TimestampNs);
        Assert.Contains(w.Frames, f => f.Id == 0x7DF);
        Assert.Equal(3000 * Ms, w.Frames[^1].TimestampNs);
        Assert.Equal(1000 * Ms, w.Options.StartNs); // the file is timed from its first frame
        Assert.Equal(1, r.Triggers);
        Assert.True(w.Disposed);
        Assert.Equal(w.Frames.Count, r.Written);
    }

    [Fact]
    public async Task WithoutPreTriggerTheFileStartsAtTheTrigger()
    {
        LogRecorder r = Start(new RecordingOptions { Start = FrameTrigger.Parse("7DF") });
        Feed(r, 1000, (500, 0x7DF));
        await r.DisposeAsync();

        ListWriter w = Assert.Single(_opened);
        Assert.Equal(0x7DFu, w.Frames[0].Id);
        Assert.Equal(500 * Ms, w.Frames[0].TimestampNs);
    }

    [Fact]
    public async Task NoFileWhenTheTriggerNeverFires()
    {
        LogRecorder r = Start(new RecordingOptions { Start = FrameTrigger.Parse("7DF"), PreTrigger = TimeSpan.FromSeconds(5) });
        Feed(r, 1000);
        await r.DisposeAsync();

        Assert.Empty(_opened);
        Assert.Empty(r.Files);
        Assert.Equal(0, r.Written);
        Assert.Equal(RecorderState.Waiting, r.State);
    }

    [Fact]
    public async Task StopTriggerAndPostTriggerTime()
    {
        LogRecorder r = Start(new RecordingOptions { Stop = FrameTrigger.Parse("err"), PostTrigger = TimeSpan.FromMilliseconds(500) });
        Assert.Equal(RecorderState.Recording, r.State);
        Assert.Single(_opened); // no start trigger: the file is there at once
        Feed(r, 3000);
        r.OnFrame(CanFrame.ErrorFrame() with { TimestampNs = 4000 * Ms });
        for (long t = 4000; t <= 6000; t += 100) r.OnFrame(At(t));
        await r.DisposeAsync();

        ListWriter w = Assert.Single(_opened);
        Assert.Contains(w.Frames, f => f.IsError);
        Assert.Equal(4500 * Ms, w.Frames[^1].TimestampNs);
        Assert.Equal(RecorderState.Stopped, r.State);
    }

    [Fact]
    public async Task TickEndsThePostTriggerTimeWhenTheBusIsQuiet()
    {
        LogRecorder r = Start(new RecordingOptions { Stop = FrameTrigger.Parse("7DF"), PostTrigger = TimeSpan.FromSeconds(1) });
        r.OnFrame(At(0));
        r.OnFrame(At(100, 0x7DF));
        r.Tick(1200 * Ms);
        r.OnFrame(At(150)); // the bus woke up again later, with an older stamp: the run is already over
        await r.DisposeAsync();

        ListWriter w = Assert.Single(_opened);
        Assert.Equal(2, w.Frames.Count);
        Assert.Equal(RecorderState.Stopped, r.State);
    }

    [Fact]
    public async Task RearmRecordsEachEventToItsOwnFile()
    {
        LogRecorder r = Start(new RecordingOptions
        {
            Start = FrameTrigger.Parse("7DF"),
            Stop = FrameTrigger.Parse("7E8"),
            PreTrigger = TimeSpan.FromMilliseconds(200),
            Rearm = true,
        });
        Feed(r, 5000, (1000, 0x7DF), (1500, 0x7E8), (3000, 0x7DF), (3200, 0x7E8));
        await r.DisposeAsync();

        Assert.Equal(2, _opened.Count);
        Assert.Equal(PathFor("trace_001.blf"), _opened[0].Path);
        Assert.Equal(PathFor("trace_002.blf"), _opened[1].Path);
        Assert.Equal(800 * Ms, _opened[0].Frames[0].TimestampNs);
        Assert.Equal(0x7E8u, _opened[0].Frames[^1].Id);
        Assert.Equal(2800 * Ms, _opened[1].Frames[0].TimestampNs); // nothing of the first event leaks into the buffer
        Assert.Equal(0x7E8u, _opened[1].Frames[^1].Id);
        Assert.Equal(4, r.Triggers);
        Assert.Equal(RecorderState.Waiting, r.State);
        Assert.Equal(_opened.Sum(w => w.Frames.Count), r.Written);
    }

    [Fact]
    public async Task SplitsByTime()
    {
        LogRecorder r = Start(new RecordingOptions { SplitAfter = TimeSpan.FromSeconds(1) }, "long.mf4");
        Feed(r, 3950);
        await r.DisposeAsync();

        Assert.Equal(4, _opened.Count);
        Assert.Equal(["long_001.mf4", "long_002.mf4", "long_003.mf4", "long_004.mf4"], r.Files.Select(Path.GetFileName));
        Assert.All(_opened, w => Assert.Equal(10, w.Frames.Count));
        Assert.Equal(1000 * Ms, _opened[1].Options.StartNs);
        Assert.Equal(40, r.Written);
        Assert.All(_opened, w => Assert.True(w.Disposed));
    }

    [Fact]
    public async Task SplitByTimeOnATickLeavesNoEmptyFiles()
    {
        LogRecorder r = Start(new RecordingOptions { SplitAfter = TimeSpan.FromSeconds(1) });
        long origin = _opened[0].Options.StartNs; // the first file starts now, not at a frame
        r.OnFrame(At(0) with { TimestampNs = origin });
        r.Tick(origin + 5000 * Ms); // a quiet bus: the file is closed, and none opened
        r.OnFrame(At(0) with { TimestampNs = origin + 6000 * Ms });
        await r.DisposeAsync();

        Assert.Equal(2, _opened.Count);
        Assert.All(_opened, w => Assert.Single(w.Frames));
    }

    [Fact]
    public async Task SplitsBySize()
    {
        LogRecorder r = Start(new RecordingOptions { SplitBytes = 1000 }); // the test writer counts 100 bytes a frame
        Feed(r, 2900); // 30 frames
        await r.DisposeAsync();

        Assert.Equal(3, _opened.Count);
        Assert.All(_opened, w => Assert.Equal(10, w.Frames.Count));
    }

    [Fact]
    public void ZeroSplitIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Start(new RecordingOptions { SplitBytes = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Start(new RecordingOptions { SplitAfter = TimeSpan.Zero }));
        Assert.Empty(_opened);
    }

    [Fact]
    public async Task NumberedFilesSkipNamesAlreadyTaken()
    {
        File.WriteAllText(PathFor("trace_001.blf"), "older run");
        LogRecorder r = Start(new RecordingOptions { SplitBytes = 1000 });
        Feed(r, 900);
        await r.DisposeAsync();

        Assert.Equal(PathFor("trace_002.blf"), Assert.Single(_opened).Path);
        Assert.Equal("older run", File.ReadAllText(PathFor("trace_001.blf")));
    }

    [Fact]
    public async Task FilterLimitsTheFileButNotTheTriggers()
    {
        LogRecorder r = Start(new RecordingOptions { Filter = FrameFilter.Parse("100"), Start = FrameTrigger.Parse("7DF"), Stop = FrameTrigger.Parse("err") });
        Feed(r, 1000, (300, 0x7DF), (300, 0x200));
        r.OnFrame(CanFrame.ErrorFrame() with { TimestampNs = 1100 * Ms });
        r.OnFrame(At(1200));
        await r.DisposeAsync();

        ListWriter w = Assert.Single(_opened);
        Assert.All(w.Frames, f => Assert.Equal(0x100u, f.Id));
        Assert.Equal(7, w.Frames.Count); // 400 … 1000 ms; the trigger frames are not 100
        Assert.Equal(RecorderState.Stopped, r.State);
    }

    [Fact]
    public async Task RealFilesSplitBySizeHoldEveryFrame()
    {
        string path = PathFor("real.csv");
        await using (LogRecorder r = LogRecorder.Start(path, new RecordingOptions { SplitBytes = 200_000 }))
        {
            for (int i = 0; i < 40_000; i++) r.OnFrame(At(i, 0x123, (byte)i));
        }

        string[] files = Directory.GetFiles(_dir, "real_*.csv").Order().ToArray();
        Assert.True(files.Length > 3, $"{files.Length} files"); // the writers buffer up to 64 KB, so a file can be that much over
        Assert.All(files, f => Assert.InRange(new FileInfo(f).Length, 1, 200_000 + (1 << 17)));
        Assert.Equal(40_000, files.Sum(f => LogFormats.ReadFrames(f).Count()));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void StartChecksThePath()
    {
        Assert.Throws<NotSupportedException>(() => LogRecorder.Start(PathFor("x.txt"), new RecordingOptions { Start = FrameTrigger.Parse("1") }));
        Assert.Throws<DirectoryNotFoundException>(() => LogRecorder.Start(Path.Combine(_dir, "missing", "x.blf"), new RecordingOptions { Start = FrameTrigger.Parse("1") }));
    }

    [Fact]
    public void NumberedPathKeepsTheFolderAndExtension()
    {
        Assert.Equal(Path.Combine("C:\\logs", "run_007.blf"), LogRecorder.NumberedPath(Path.Combine("C:\\logs", "run.blf"), 7));
        Assert.Equal("run_1234.asc", LogRecorder.NumberedPath("run.asc", 1234));
    }

    [Fact]
    public void FrameFilterTriggers()
    {
        Assert.True(FrameTrigger.Parse("7DF").Matches(At(0, 0x7DF)));
        Assert.False(FrameTrigger.Parse("7DF").Matches(At(0, 0x7E0)));
        Assert.True(FrameTrigger.Parse("err").Matches(CanFrame.ErrorFrame()));
        Assert.True(FrameTrigger.Parse("100 data=05").Matches(At(0, 0x100, 5)));
        Assert.False(FrameTrigger.Parse("100 data=05").Matches(At(0, 0x100, 6)));
        Assert.False(FrameTrigger.TryParse("  ", null, out _, out string? error));
        Assert.NotNull(error);
        Assert.False(FrameTrigger.TryParse("xyz-", null, out _, out _));
    }

    [Fact]
    public void SignalTriggers()
    {
        var dbc = new DbcSet();
        dbc.Add(DbcParser.Parse(Dbc));
        CanFrame Engine(double rpm, int gear) => CanFrame.Classic(0x100, new byte[] { (byte)((int)(rpm * 4) & 0xFF), (byte)((int)(rpm * 4) >> 8), (byte)gear, 0, 0, 0, 0, 0 });

        FrameTrigger fast = FrameTrigger.Parse("Engine.Speed > 3000", dbc);
        Assert.True(fast.Matches(Engine(3000.25, 0)));
        Assert.False(fast.Matches(Engine(3000, 0)));
        Assert.False(fast.Matches(At(0, 0x7DF)));

        // Without the message name the signal is looked for in every message: Body.Speed is km/h on 200.
        FrameTrigger any = FrameTrigger.Parse("Speed >= 100", dbc);
        Assert.True(any.Matches(CanFrame.Classic(0x200, new byte[] { 120, 0, 0, 0, 0, 0, 0, 0 })));
        Assert.True(any.Matches(Engine(100, 0)));
        Assert.False(any.Matches(Engine(99.75, 0)));

        Assert.True(FrameTrigger.Parse("Gear = Drive", dbc).Matches(Engine(0, 3)));
        Assert.True(FrameTrigger.Parse("Gear == \"drive\"", dbc).Matches(Engine(0, 3)));
        Assert.False(FrameTrigger.Parse("Gear = Drive", dbc).Matches(Engine(0, 2)));
        Assert.True(FrameTrigger.Parse("Gear != Park", dbc).Matches(Engine(0, 9))); // no name for 9
        Assert.True(FrameTrigger.Parse("Gear == 0x2", dbc).Matches(Engine(0, 2)));
        Assert.True(FrameTrigger.Parse("Speed=1000.5", dbc).Matches(Engine(1000.5, 0)));

        Assert.False(FrameTrigger.TryParse("Gear < Drive", dbc, out _, out string? error));
        Assert.Contains("=", error);
        Assert.False(FrameTrigger.TryParse("Gear = Sport", dbc, out _, out error));
        Assert.Contains("Sport", error);
        Assert.False(FrameTrigger.TryParse("Rpm > 3", dbc, out _, out error));
        Assert.Contains("Rpm", error);
        Assert.False(FrameTrigger.TryParse("Body.Gear > 3", dbc, out _, out error));
        Assert.Contains("Body.Gear", error);
        Assert.False(FrameTrigger.TryParse("Speed > 3", new DbcSet(), out _, out error));
        Assert.Contains("no DBC", error);
    }

    [Fact]
    public void SignalTriggerKeepsTheDbcItWasMadeWith()
    {
        var dbc = new DbcSet();
        dbc.Add(DbcParser.Parse(Dbc));
        FrameTrigger t = FrameTrigger.Parse("Gear = 3", dbc);
        dbc.Clear(); // unloading the DBC during a recording changes nothing
        Assert.True(t.Matches(CanFrame.Classic(0x100, new byte[] { 0, 0, 3, 0, 0, 0, 0, 0 })));
    }

    [Fact]
    public void DescribeSaysWhatWillHappen()
    {
        Assert.Equal(string.Empty, RecordingOptions.Plain.Describe());
        Assert.False(RecordingOptions.Plain.MakesSeveralFiles);
        var options = new RecordingOptions
        {
            Start = FrameTrigger.Parse("7DF"),
            Stop = FrameTrigger.Parse("err"),
            PreTrigger = TimeSpan.FromSeconds(2),
            PostTrigger = TimeSpan.FromSeconds(0.5),
            Rearm = true,
            SplitAfter = TimeSpan.FromMinutes(10),
        };
        Assert.Equal("start on 7DF (keep 2 s before), stop on err (+0.5 s), re-arm, new file every 10 min", options.Describe());
        Assert.True(options.MakesSeveralFiles);
        Assert.False((options with { Start = null, SplitAfter = null }).MakesSeveralFiles); // re-arm needs a start
    }

    [Fact]
    public void RecordingTabChecksWhatIsTyped()
    {
        var dbc = new DbcSet();
        var vm = new RecordingViewModel(new RecordingSettings(), dbc) { StartTrigger = "7DF", PreTriggerSeconds = "2" };
        Assert.True(vm.TryBuild(out RecordingOptions options, out _));
        Assert.Same(RecordingOptions.Plain, options); // off: a plain recording, whatever is typed
        Assert.Equal("● Record… records every frame to one file.", vm.SummaryText);

        vm.UseOptions = true;
        Assert.True(vm.TryBuild(out options, out _));
        Assert.Equal(TimeSpan.FromSeconds(2), options.PreTrigger);
        Assert.Equal("7DF", options.Start!.Text);
        Assert.Contains("start on 7DF", vm.SummaryText);

        vm.PreTriggerSeconds = "-1";
        Assert.Contains("Keep before", vm.ErrorText);
        vm.PreTriggerSeconds = "1,5";
        Assert.False(vm.TryBuild(out _, out _));
        vm.PreTriggerSeconds = "1.5";
        Assert.Equal(string.Empty, vm.ErrorText);

        // A split that small would make a file every few frames (0.0000001 MB rounds to 0 bytes).
        vm.SplitMegabytes = "0.0000001";
        Assert.Contains("at least 0.1 MB", vm.ErrorText);
        vm.SplitMegabytes = "0.1";
        Assert.Equal(string.Empty, vm.ErrorText);
        vm.SplitMinutes = "0.001";
        Assert.Contains("at least 1 s", vm.ErrorText);
        vm.SplitMinutes = "0.05";
        Assert.Equal(string.Empty, vm.ErrorText);
        vm.SplitMegabytes = vm.SplitMinutes = string.Empty;

        vm.Rearm = true;
        Assert.Contains("Re-arm", vm.ErrorText);
        vm.StopTrigger = "Speed > 10";
        Assert.Contains("no DBC", vm.ErrorText);
        dbc.Add(DbcParser.Parse(Dbc));
        vm.Check();
        Assert.Equal(string.Empty, vm.ErrorText);

        vm.PostTriggerSeconds = "1";
        vm.StopTrigger = string.Empty;
        Assert.Contains("Go on after", vm.ErrorText);
        vm.StopTrigger = "err";
        vm.SplitMegabytes = "0.5";
        vm.SplitMinutes = "";
        Assert.True(vm.TryBuild(out options, out _));
        Assert.Equal(524_288, options.SplitBytes);
        Assert.Null(options.SplitAfter);

        vm.Filter = "100-";
        Assert.StartsWith("Filter:", vm.ErrorText);
    }

    [Fact]
    public void RecordingSettingsAreKept()
    {
        string path = PathFor("settings.json");
        File.WriteAllText(path, """{ "DbcFiles": [], "Recording": null }""");
        AppSettings settings = AppSettings.Load(path);
        Assert.NotNull(settings.Recording);

        var vm = new RecordingViewModel(settings.Recording, new DbcSet()) { UseOptions = true, StartTrigger = "err", SplitMinutes = "30" };
        vm.Remember();
        settings.Save();

        AppSettings again = AppSettings.Load(path);
        Assert.True(again.Recording.UseOptions);
        Assert.Equal("err", again.Recording.StartTrigger);
        Assert.Equal("30", again.Recording.SplitMinutes);
        var restored = new RecordingViewModel(again.Recording, new DbcSet());
        Assert.Equal("err", restored.StartTrigger);
        Assert.True(restored.UseOptions);
    }

    private sealed class ListWriter(string path, LogWriterOptions options) : ILogWriter
    {
        public string Path { get; } = path;

        public LogWriterOptions Options { get; } = options;

        public List<CanFrame> Frames { get; } = [];

        public bool Disposed { get; private set; }

        public long Written => Frames.Count;

        public long Skipped => 0;

        public void Write(CanFrame frame) => Frames.Add(frame);

        public void Dispose() => Disposed = true;
    }
}
