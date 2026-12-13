using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Integration;

namespace CanToolBox.Tests;

/// <summary>Phase 16 step 1: the integration service layer and its headless host, against the virtual demo bus.</summary>
[Collection(BusyTests.Name)]
public sealed class HeadlessHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static HeadlessHost Host(ToolBoxPermission permission = ToolBoxPermission.Control, IReadOnlyList<string>? allowed = null, int framesPerSecond = 1000) =>
        new(
            new HeadlessHostOptions
            {
                Permission = permission,
                AllowedDevices = allowed ?? ["virtual:*"],
                MaxFramesPerSecond = framesPerSecond,
                TraceCapacity = 100_000,
            },
            DeviceCatalog.CreateAll(new VirtualBusNetwork()));

    private static async Task<T> WaitFor<T>(Func<Task<T>> get, Func<T, bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            T value = await get();
            if (done(value) || clock.Elapsed > Patience) return value;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ObserveCanReadButNotAct()
    {
        await using HeadlessHost host = Host(ToolBoxPermission.Observe);
        ToolBoxStatusDto status = await host.GetStatusAsync();
        Assert.Equal("Observe", status.Permission);
        Assert.Empty(status.Channels);

        DeviceListDto devices = await host.ListDevicesAsync();
        DeviceDto demo = Assert.Single(devices.Devices, d => d.Spec == "virtual:demo");
        Assert.True(demo.Allowed);
        Assert.True(demo.Fd);

        var ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.OpenChannelAsync(new OpenChannelRequest("virtual:demo")));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);
        Assert.Contains("Control", ex.Message, StringComparison.Ordinal);
        ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.SendFramesAsync(1, ["123#11"]));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);
        ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.LoadDatabaseAsync(DatabaseImportTests.Sample("demo.dbc")));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);
    }

    [Fact]
    public async Task OpensOnlyAllowedDevices()
    {
        await using HeadlessHost host = Host(allowed: ["pcan:*"]);
        DeviceListDto devices = await host.ListDevicesAsync();
        Assert.False(devices.Devices.Single(d => d.Spec == "virtual:demo").Allowed);
        var ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.OpenChannelAsync(new OpenChannelRequest("virtual:demo")));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);

        // Found by part of its name, then checked by its adapter:id.
        ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.OpenChannelAsync(new OpenChannelRequest("demo traffic")));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);
        ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.OpenChannelAsync(new OpenChannelRequest("virtual:nope")));
        Assert.Equal(ToolBoxErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public async Task FindsDevicesAsTheCommandLineDoes()
    {
        IReadOnlyList<IBusAdapter> adapters = DeviceCatalog.CreateAll(new VirtualBusNetwork());
        try
        {
            FoundDevice demo = await DeviceCatalog.FindAsync("VIRTUAL:DEMO", adapters);
            Assert.Equal("virtual:demo", DeviceCatalog.Spec(demo.Device));
            Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => DeviceCatalog.FindAsync("socketcand://", adapters))).Kind);
            Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => DeviceCatalog.FindAsync("no-such-file.blf", adapters))).Kind);
            Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => DeviceCatalog.FindAsync("Virtual", adapters))).Kind);

            BusConfig config = DeviceCatalog.Config(demo.Device, 3, null, fd: true, null, listenOnly: false);
            Assert.Equal(3, config.Channel);
            Assert.Equal(500_000, config.NominalBitrate);
            Assert.Equal(2_000_000, config.DataBitrate);
        }
        finally
        {
            await DeviceCatalog.DisposeAllAsync(adapters);
        }
    }

    [Fact]
    public async Task TracesPagesAndStreamsFrames()
    {
        await using HeadlessHost host = Host();
        var activity = new List<ActivityDto>();
        host.Activity += (_, a) =>
        {
            lock (activity) activity.Add(a);
        };
        ChannelDto ch = await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        Assert.Equal(1, ch.Channel);
        Assert.Equal("virtual:demo", ch.Device);
        await using IToolBoxSubscription<FrameDto> live = await host.SubscribeFramesAsync("0C0");

        TracePageDto page = await WaitFor(() => host.GetFramesAsync(0, "0C0", 5), p => p.Frames.Count == 5);
        Assert.Equal(5, page.Frames.Count);
        Assert.All(page.Frames, f => Assert.Equal("0C0", f.Id));
        Assert.True(page.Frames.Select(f => f.Seq).SequenceEqual(page.Frames.Select(f => f.Seq).Order()));
        Assert.Equal(page.Frames[^1].Seq + 1, page.Next);

        TracePageDto more = await WaitFor(() => host.GetFramesAsync(page.Next, "0C0", 5), p => p.Frames.Count > 0);
        Assert.True(more.Frames[0].Seq > page.Frames[^1].Seq);

        using var cts = new CancellationTokenSource(Patience);
        FrameDto streamed = await live.Reader.ReadAsync(cts.Token);
        Assert.Equal("0C0", streamed.Id);
        Assert.Equal("rx", streamed.Dir);
        Assert.StartsWith("0C0#", streamed.Text, StringComparison.Ordinal);

        IReadOnlyList<MessageStatsDto> stats = await WaitFor(() => host.GetMessageStatsAsync(1), s => s.Any(m => m.Id == "0C0" && m.CycleMs is not null));
        MessageStatsDto engine = stats.Single(m => m.Id == "0C0" && m.Last.Dir == "rx");
        Assert.InRange(engine.CycleMs!.Value, 5, 30);

        var bad = await Assert.ThrowsAsync<ToolBoxException>(() => host.GetFramesAsync(0, "zz#", 5));
        Assert.Equal(ToolBoxErrorKind.BadRequest, bad.Kind);

        await host.CloseChannelAsync(1);
        Assert.Empty(await host.ListChannelsAsync());
        lock (activity)
        {
            Assert.Equal(["open channel", "close channel"], activity.Select(a => a.Operation));
            Assert.All(activity, a => Assert.True(a.Ok));
        }
    }

    [Fact]
    public async Task SendsFramesAndMessagesAndDecodesSignals()
    {
        await using HeadlessHost host = Host();
        await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        DatabaseDto db = await host.LoadDatabaseAsync(DatabaseImportTests.Sample("demo.dbc"));
        Assert.Equal("demo.dbc", db.File);
        Assert.True(db.Messages >= 5);

        Assert.Equal(2, await host.SendFramesAsync(1, ["123#1122", "1ABCDE00#33"]));
        TracePageDto sent = await WaitFor(() => host.GetFramesAsync(0, "123", 10), p => p.Frames.Count > 0);
        FrameDto echo = sent.Frames[0];
        Assert.NotEqual("rx", echo.Dir);
        Assert.Equal("1122", echo.Data);

        var bad = await Assert.ThrowsAsync<ToolBoxException>(() => host.SendFramesAsync(1, ["123#11", "not a frame"]));
        Assert.Equal(ToolBoxErrorKind.BadRequest, bad.Kind);
        Assert.Contains("Frame 2", bad.Message, StringComparison.Ordinal);
        Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.SendFramesAsync(2, ["123#11"]))).Kind);

        FrameDto status = await host.SendMessageAsync(1, "status", new Dictionary<string, string> { ["State"] = "Fault" });
        Assert.Equal("Status", status.Name);
        DecodedFrameDto decoded = await host.DecodeAsync(status.Text);
        Assert.Equal("Status", decoded.Message);
        SignalValueDto state = decoded.Signals.Single(s => s.Signal == "State");
        Assert.Equal(2, state.Value);
        Assert.Contains("Fault", state.Text, StringComparison.Ordinal);
        Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => host.SendMessageAsync(1, "Status", new Dictionary<string, string> { ["State"] = "Sideways" }))).Kind);
        Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.SendMessageAsync(1, "Status", new Dictionary<string, string> { ["Nope"] = "1" }))).Kind);

        IReadOnlyList<SignalValueDto> speed = await WaitFor(() => host.GetSignalsAsync(["EngineData.EngineSpeed"]), v => v.Count > 0);
        SignalValueDto rpm = Assert.Single(speed);
        Assert.Equal("rpm", rpm.Unit);
        Assert.Equal("EngineData", rpm.Message);

        await using IToolBoxSubscription<SignalValueDto> live = await host.SubscribeSignalsAsync(["CoolantTemp"]);
        using var cts = new CancellationTokenSource(Patience);
        SignalValueDto coolant = await live.Reader.ReadAsync(cts.Token);
        Assert.Equal("CoolantTemp", coolant.Signal);

        IReadOnlyList<MessageInfoDto> messages = await host.ListMessagesAsync("engine");
        MessageInfoDto engine = Assert.Single(messages, m => m.Name == "EngineData");
        Assert.Equal("0C0", engine.Id);
        Assert.Contains(engine.Signals, s => s.Name == "EngineSpeed" && s.Factor == 0.25);

        await host.UnloadDatabasesAsync();
        Assert.Empty(await host.ListDatabasesAsync());
        Assert.Equal(ToolBoxErrorKind.Conflict, (await Assert.ThrowsAsync<ToolBoxException>(() => host.SendMessageAsync(1, "Status", new Dictionary<string, string>()))).Kind);
    }

    [Fact]
    public async Task LimitsHowFastClientsSend()
    {
        await using HeadlessHost host = Host(framesPerSecond: 5);
        await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        Assert.Equal(5, await host.SendFramesAsync(1, ["100#01", "100#02", "100#03", "100#04", "100#05"]));
        var ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.SendFramesAsync(1, ["100#06"]));
        Assert.Equal(ToolBoxErrorKind.TooManyRequests, ex.Kind);
        Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => host.SendFramesAsync(1, Enumerable.Repeat("100#07", 6).ToList()))).Kind);
    }

    [Fact]
    public async Task DiagnosticsNeedAnOpenChannel()
    {
        await using HeadlessHost host = Host(ToolBoxPermission.Transmit);
        var ex = await Assert.ThrowsAsync<ToolBoxException>(() => host.UdsRequestAsync(new UdsRequest(1, "22 F1 90")));
        Assert.Equal(ToolBoxErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public async Task UdsReadsButNeverFlashesOrResets()
    {
        await using HeadlessHost control = Host();
        await control.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        UdsResultDto vin = await control.UdsRequestAsync(new UdsRequest(1, "22 F1 90"));
        Assert.True(vin.Positive);
        Assert.Contains(Convert.ToHexString("CTBDEMO0123456789"u8), vin.Response!.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        UdsResultDto refused = await control.UdsRequestAsync(new UdsRequest(1, "22 12 34"));
        Assert.False(refused.Positive);
        Assert.NotNull(refused.NegativeCode);

        Assert.Equal(ToolBoxErrorKind.Forbidden, (await Assert.ThrowsAsync<ToolBoxException>(() => control.UdsRequestAsync(new UdsRequest(1, "11 01")))).Kind);
        Assert.Equal(ToolBoxErrorKind.Forbidden, (await Assert.ThrowsAsync<ToolBoxException>(() => control.UdsRequestAsync(new UdsRequest(1, "14 FF FF FF")))).Kind);
        Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => control.UdsRequestAsync(new UdsRequest(1, "xyz")))).Kind);
        Assert.Equal(ToolBoxErrorKind.Timeout, (await Assert.ThrowsAsync<ToolBoxException>(() => control.UdsRequestAsync(new UdsRequest(1, "22 F1 90", 0x700, 0x708, TimeoutMs: 200)))).Kind);

        IReadOnlyList<ObdValueDto> rpm = await control.ReadObdAsync(1, 0x0C);
        Assert.NotEmpty(rpm);
        Assert.All(rpm, v => Assert.Equal("0C", v.Pid));
        Assert.Contains(rpm, v => v.Value > 0);
    }

    [Fact]
    public async Task TransmitMayReadButNotChangeAnEcu()
    {
        await using HeadlessHost control = Host();
        await control.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));

        // The permission is checked before anything is sent.
        await using HeadlessHost transmit = Host(ToolBoxPermission.Transmit);
        var ex = await Assert.ThrowsAsync<ToolBoxException>(() => transmit.UdsRequestAsync(new UdsRequest(1, "10 03")));
        Assert.Equal(ToolBoxErrorKind.Forbidden, ex.Kind);
        Assert.Contains("Control", ex.Message, StringComparison.Ordinal);

        UdsResultDto session = await control.UdsRequestAsync(new UdsRequest(1, "10 03"));
        Assert.True(session.Positive);
    }

    [Fact]
    public async Task MeasuresAndCalibratesByXcp()
    {
        await using HeadlessHost host = Host();
        await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        XcpSessionDto session = await host.OpenXcpAsync(new XcpOpenRequest(1, DatabaseImportTests.Sample("demo-xcp.a2l")));
        Assert.Equal("XCP", session.Protocol);
        Assert.Contains("EngineSpeed", session.Measurements);
        Assert.Contains("IdleSpeedTarget", session.Characteristics);

        XcpValueDto speed = await host.ReadXcpAsync(session.Id, "EngineSpeed");
        Assert.True(speed.Values[0] > 0);

        XcpValueDto idle = await host.WriteXcpAsync(session.Id, "IdleSpeedTarget", ["900"]);
        Assert.Equal(900, idle.Values[0]);
        Assert.Equal(900, (await host.ReadXcpAsync(session.Id, "IdleSpeedTarget")).Values[0]);
        Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => host.WriteXcpAsync(session.Id, "IdleSpeedTarget", ["5000"]))).Kind);
        Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.ReadXcpAsync(session.Id, "Nope"))).Kind);
        Assert.Single(await host.ListXcpAsync());

        await host.CloseXcpAsync(session.Id);
        Assert.Empty(await host.ListXcpAsync());
        Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.ReadXcpAsync(session.Id, "EngineSpeed"))).Kind);
    }

    [Fact]
    public async Task RecordsOneFileAtATime()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await using HeadlessHost host = Host();
            await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
            string path = Path.Combine(dir, "run.asc");
            RecordingDto started = await host.StartRecordingAsync(new RecordingRequest(path, Filter: "0C0"));
            Assert.True(started.Running);
            Assert.Equal(ToolBoxErrorKind.Conflict, (await Assert.ThrowsAsync<ToolBoxException>(() => host.StartRecordingAsync(new RecordingRequest(Path.Combine(dir, "b.asc"))))).Kind);
            await Task.Delay(500);
            RecordingDto? stopped = await host.StopRecordingAsync();
            Assert.NotNull(stopped);
            Assert.False(stopped.Running);
            Assert.True(stopped.Written > 0);
            Assert.Null(stopped.Error);
            string text = await File.ReadAllTextAsync(path);
            Assert.Contains("C0", text, StringComparison.Ordinal);
            Assert.DoesNotContain(" 3E8 ", text, StringComparison.Ordinal);

            Assert.Equal(ToolBoxErrorKind.BadRequest, (await Assert.ThrowsAsync<ToolBoxException>(() => host.StartRecordingAsync(new RecordingRequest(Path.Combine(dir, "c.asc"), PreSeconds: 2)))).Kind);
            Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.StartRecordingAsync(new RecordingRequest(Path.Combine(dir, "no", "d.asc"))))).Kind);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RunsScriptsAndReportsHealth()
    {
        await using HeadlessHost host = Host();
        await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
        ScriptDto started = await host.RunScriptAsync(new ScriptRequest(Code: "Print(\"hello \" + (6 * 7));", Channel: 1, Name: "hello"));
        Assert.Equal("hello", started.Name);
        ScriptDto done = await WaitFor(() => host.GetScriptAsync(started.Id), s => s.State is "finished" or "failed" or "stopped");
        Assert.Equal("finished", done.State);
        Assert.Contains("hello 42", done.Output);

        ScriptDto broken = await host.RunScriptAsync(new ScriptRequest(Code: "this is not C#"));
        broken = await WaitFor(() => host.GetScriptAsync(broken.Id), s => s.State is "finished" or "failed" or "stopped");
        Assert.Equal("failed", broken.State);
        Assert.Contains(broken.Output, l => l.StartsWith("! ", StringComparison.Ordinal));

        ScriptDto looping = await host.RunScriptAsync(new ScriptRequest(Code: "while (true) await Delay(50);", Channel: 1));
        await WaitFor(() => host.GetScriptAsync(looping.Id), s => s.State == "running");
        ScriptDto stopped = await host.StopScriptAsync(looping.Id);
        Assert.Equal("stopped", stopped.State);
        Assert.Equal(3, (await host.ListScriptsAsync()).Count);

        HealthDto health = await WaitFor(() => host.GetHealthAsync(1), h => h.Frames > 0);
        Assert.True(health.Frames > 0);
        Assert.False(string.IsNullOrWhiteSpace(health.Summary));
        Assert.Equal(ToolBoxErrorKind.NotFound, (await Assert.ThrowsAsync<ToolBoxException>(() => host.GetHealthAsync(9))).Kind);
    }

    [Fact]
    public void FrameDtoShowsTheSendBoxText()
    {
        var frame = CanFrame.Fd(0x18FEF100, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, extended: true) with { Channel = 2, Direction = FrameDirection.TxEcho, TimestampNs = 1_500_000_000 };
        FrameDto dto = FrameDto.From(frame, 7, "CCVS");
        Assert.Equal(7, dto.Seq);
        Assert.Equal(1.5, dto.T);
        Assert.Equal(2, dto.Ch);
        Assert.Equal("echo", dto.Dir);
        Assert.Equal("18FEF100", dto.Id);
        Assert.True(dto.Ext);
        Assert.Equal("fd", dto.Fmt);
        Assert.True(dto.Brs);
        Assert.Equal("0102030405060708090A0B0C", dto.Data);
        Assert.True(CandumpText.TryParse(dto.Text, out CanFrame? back, out _));
        Assert.True(frame.ContentEquals(back));
    }
}
