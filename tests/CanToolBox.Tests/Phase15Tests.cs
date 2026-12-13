using System.Windows;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;

namespace CanToolBox.Tests;

/// <summary>F10: J1939 PGN/SPN names, FMI texts and the built-in J1939 database.</summary>
public class J1939CatalogTests
{
    [Fact]
    public void NamesGroupsParametersAndFailureModes()
    {
        Assert.Equal("EEC1 (Electronic Engine Controller 1)", J1939Catalog.PgnText(61444));
        Assert.Equal("DM1 (Active Diagnostic Trouble Codes)", J1939Catalog.PgnText(J1939Dm.Dm1));
        Assert.Equal("PropB (Proprietary B)", J1939Catalog.PgnText(0xFF12));
        Assert.Equal("PGN 12345", J1939Catalog.PgnText(12345));
        Assert.Equal("SPN 110 Engine Coolant Temperature", J1939Catalog.SpnText(110));
        Assert.Equal("SPN 3719 Aftertreatment 1 Diesel Particulate Filter Soot Load Percent", J1939Catalog.SpnText(3719));
        Assert.Equal("SPN 999999", J1939Catalog.SpnText(999999));
        Assert.Equal("condition exists", J1939Catalog.FmiName(31));
        Assert.Equal(J1939Catalog.FmiName(2), J1939Dm.FmiName(2));
    }

    [Fact]
    public void TroubleCodesReadAsNames()
    {
        var dtc = new J1939Dtc(110, 0, 3, false);
        Assert.Equal("Engine Coolant Temperature", dtc.SpnName);
        Assert.Equal("SPN 110 Engine Coolant Temperature, FMI 0 (above normal, most severe), 3×", dtc.ToString());
        Assert.Equal("SPN 524000, FMI 31 (condition exists), 1×", new J1939Dtc(524000, 31, 1, false).ToString());

        J1939DiagnosticMessage dm1 = J1939Dm.Parse(J1939Dm.Build(0x04, [dtc, new J1939Dtc(100, 1, 1, false)]));
        Assert.Equal(["Engine Coolant Temperature", "Engine Oil Pressure"], dm1.Dtcs.Select(d => d.SpnName));
    }

    [Fact]
    public void EveryParameterFitsItsGroupWithoutOverlapping()
    {
        foreach (J1939Pgn pgn in J1939Catalog.Pgns)
        {
            var used = new HashSet<int>();
            foreach (J1939Spn spn in pgn.Spns)
            {
                Assert.True(spn.StartBit + spn.Length <= pgn.Length * 8, $"{pgn.Acronym} SPN {spn.Spn} runs past {pgn.Length} bytes");
                for (int bit = spn.StartBit; bit < spn.StartBit + spn.Length; bit++)
                {
                    Assert.True(used.Add(bit), $"{pgn.Acronym} SPN {spn.Spn} overlaps bit {bit}");
                }
            }

            Assert.Equal(pgn.Spns.Count, pgn.Spns.Select(s => s.Spn).Distinct().Count());
        }

        // An SPN has one name wherever it appears.
        foreach (IGrouping<uint, J1939Spn> g in J1939Catalog.Pgns.SelectMany(p => p.Spns).GroupBy(s => s.Spn))
        {
            Assert.Single(g.Select(s => s.Name).Distinct());
        }
    }

    [Fact]
    public void BuiltInDatabaseDecodesByPgnWhateverTheAddresses()
    {
        DbcDatabase db = DatabaseFile.Load("j1939");
        Assert.Equal(DatabaseFormat.BuiltInJ1939, db.Format);
        Assert.Equal(J1939Database.Name, db.FileName);
        Assert.True(db.IsJ1939);
        Assert.Empty(db.Warnings);
        Assert.False(DatabaseFile.IsSavedAsIs(db));
        Assert.Equal(DatabaseFormat.BuiltInJ1939, DatabaseFile.Load("J1939 (built-in)").Format);

        // EEC1 from the engine (0x00) at priority 3: 1000 rpm, 80 % torque, starter mode "not available".
        byte[] data = [0xF0, 0xCD, 0xCD, 0x40, 0x1F, 0x00, 0xFF, 0xFF];
        DbcMessage eec1 = db.Find(CanFrame.Classic(J1939Id.Build(61444, 0x00, priority: 3), data, extended: true))!;
        Assert.Equal("EEC1", eec1.Name);
        Assert.Contains("PGN 61444", eec1.Comment, StringComparison.Ordinal);
        var values = eec1.Decode(data).ToDictionary(d => d.Signal.Name);
        Assert.Equal(1000, values["Engine_Speed_190"].Value);
        Assert.Equal("rpm", values["Engine_Speed_190"].Signal.Unit);
        Assert.Equal(80, values["Actual_Engine___Percent_Torque_513"].Value);
        Assert.Equal("SPN 190 Engine Speed", values["Engine_Speed_190"].Signal.Comment);
        Assert.Equal(190.0, values["Engine_Speed_190"].Signal.NumberAttribute("SPN"));

        // A PDU1 group (TSC1) to any destination; "not available" and state texts.
        DbcMessage tsc1 = db.Find(J1939Id.Build(0, 0x03, destination: 0x00), extended: true)!;
        Assert.Equal("TSC1", tsc1.Name);
        byte[] ff = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        DecodedSignal speed = db.FindByName("CCVS")!.Decode(ff).Single(d => d.Signal.Name.EndsWith("_84", StringComparison.Ordinal));
        Assert.Equal("Not available", speed.Description);
        DecodedSignal brake = db.FindByName("CCVS")!.Decode([0, 0, 0, 0x10, 0, 0, 0, 0]).Single(d => d.Signal.Name.EndsWith("_597", StringComparison.Ordinal));
        Assert.Equal("On", brake.Description);
        Assert.Equal("Error", db.FindByName("ET1")!.FindSignal("Engine_Coolant_Temperature_110")!.Describe(0xFE));

        // An 11-bit frame never matches.
        Assert.Null(db.Find(CanFrame.Classic(0x0C0, data)));
    }

    [Fact]
    public void ALoadedDbcWinsOverTheBuiltInList()
    {
        var set = new DbcSet();
        set.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        set.Add(J1939Database.Create());
        uint ccvs = J1939Id.Build(65265, 0x17);
        Assert.Equal("demo.dbc", set.Databases.First(d => d.Messages.Contains(set.Find(ccvs, true)!)).FileName);
        Assert.Equal("EEC1", set.Find(J1939Id.Build(61444, 0x00), true)!.Name);
    }

    [Fact]
    public void BuiltInListConvertsToAJ1939Dbc()
    {
        DbcDatabase builtIn = J1939Database.Create();
        DbcDatabase dbc = DbcParser.Parse(DbcWriter.ToText(builtIn), "j1939.dbc");
        Assert.Empty(dbc.Warnings);
        Assert.True(dbc.IsJ1939);
        Assert.Equal(builtIn.Messages.Count, dbc.Messages.Count);
        Assert.All(dbc.Messages, m => Assert.True(m.IsJ1939));
        byte[] data = [0x7D, 0x50, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60];
        foreach (DbcMessage m in builtIn.Messages)
        {
            Assert.Equal(m.Decode(data).Select(d => (d.Signal.Name, d.Value)), dbc.FindByName(m.Name)!.Decode(data).Select(d => (d.Signal.Name, d.Value)));
        }
    }
}

/// <summary>F11: the Panels tab's view model and drawing helpers.</summary>
public sealed class PanelsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ctb-panels-" + Guid.NewGuid().ToString("N"));

    private string Store => Path.Combine(_folder, "panels.json");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static (DbcSet Dbc, SignalHistory History) Demo()
    {
        var dbc = new DbcSet();
        dbc.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        return (dbc, new SignalHistory(dbc));
    }

    [Fact]
    public void GaugesFollowTheNewestValueAndKeepTheLayout()
    {
        (DbcSet dbc, SignalHistory history) = Demo();
        string? status = null;
        var vm = new CanToolBox.App.Panels.PanelsViewModel(history, dbc, s => status = s, Store);
        Assert.True(vm.IsEmpty);
        Assert.Contains("EngineData.CoolantTemp", vm.SignalChoices);

        vm.NewKind = CanToolBox.App.Panels.PanelKind.Gauge;
        vm.NewSignal = "EngineData.CoolantTemp";
        vm.AddCommand.Execute(null);
        CanToolBox.App.Panels.PanelItem gauge = Assert.Single(vm.Items);
        Assert.Equal((-40.0, 215.0), (gauge.Minimum, gauge.Maximum));
        Assert.Equal("CoolantTemp", gauge.Title);

        vm.Refresh();
        Assert.False(gauge.HasValue);
        Assert.Equal("—", gauge.ValueText);

        // 87.5 °C … raw 127.5 is not possible: 88 °C is raw 128.
        history.OnFrame(CanFrame.Classic(0xC0, new byte[] { 0, 0, 128, 0, 0, 0, 0, 0 }) with { TimestampNs = 1_000 });
        vm.Refresh();
        Assert.True(gauge.HasValue);
        Assert.Equal("88", gauge.ValueText);
        Assert.Equal("degC", gauge.Unit);
        Assert.Equal(128.0 / 255, gauge.Fraction, 6);

        gauge.MaxText = "88";
        vm.Refresh();
        Assert.Equal(1.0, gauge.Fraction);
        gauge.MaxText = "not a number";
        Assert.Equal(88, gauge.Maximum);

        vm.NewKind = CanToolBox.App.Panels.PanelKind.XyPlot;
        vm.NewSignal = "EngineData.EngineSpeed";
        vm.NewYSignal = "Nope.Nothing";
        vm.AddCommand.Execute(null);
        Assert.Single(vm.Items);
        Assert.Contains("Y signal", status, StringComparison.Ordinal);
        vm.NewYSignal = "EngineData.Throttle";
        vm.AddCommand.Execute(null);
        Assert.Equal(2, vm.Items.Count);
        vm.Items[1].Title = "Throttle map";

        // Everything comes back from panels.json.
        var again = new CanToolBox.App.Panels.PanelsViewModel(history, dbc, _ => { }, Store);
        Assert.Equal(2, again.Items.Count);
        Assert.Equal((-40.0, 88.0), (again.Items[0].Minimum, again.Items[0].Maximum));
        Assert.Equal(CanToolBox.App.Panels.PanelKind.XyPlot, again.Items[1].Kind);
        Assert.Equal("EngineData.Throttle", again.Items[1].YSignal);
        Assert.Equal("Throttle map", again.Items[1].Title);

        again.MoveLeftCommand.Execute(again.Items[1]);
        again.RemoveCommand.Execute(again.Items[1]);
        Assert.Equal("Throttle map", Assert.Single(new CanToolBox.App.Panels.PanelsViewModel(history, dbc, _ => { }, Store).Items).Title);
    }

    [Fact]
    public void XyPlotsPairTheTwoSignals()
    {
        (DbcSet dbc, SignalHistory history) = Demo();
        var vm = new CanToolBox.App.Panels.PanelsViewModel(history, dbc, _ => { }, Store)
        {
            NewKind = CanToolBox.App.Panels.PanelKind.XyPlot,
            NewSignal = "EngineData.EngineSpeed",
            NewYSignal = "EngineData.Throttle",
        };
        vm.AddCommand.Execute(null);
        for (int i = 0; i < 5; i++)
        {
            ushort raw = (ushort)(4000 * i); // 1000 rpm a step
            history.OnFrame(CanFrame.Classic(0xC0, new byte[] { (byte)raw, (byte)(raw >> 8), 0, (byte)(10 * i), 0, 0, 0, 0 }) with { TimestampNs = i * 100_000_000L });
        }

        vm.Refresh();
        CanToolBox.App.Panels.PanelItem xy = vm.Items[0];
        Assert.Equal([new Point(0, 0), new Point(1000, 10), new Point(2000, 20), new Point(3000, 30), new Point(4000, 40)], xy.Points);
        Assert.Equal("EngineSpeed [rpm]", xy.XLabel);
        Assert.Equal("Throttle [%]", xy.YLabel);
        Assert.Equal("4000, 40", xy.ValueText);

        xy.WindowSeconds = 0.25;
        vm.Refresh();
        Assert.Equal(3, xy.Points.Count); // 0.2 s, 0.3 s, 0.4 s
    }

    [Fact]
    public void PairingHoldsEachSignalUntilItsNextSample()
    {
        List<(long, double)> xs = [(0, 1), (10, 2), (30, 3)];
        List<(long, double)> ys = [(5, 100), (10, 200), (40, 300)];
        Assert.Equal(
            [new Point(1, 100), new Point(2, 200), new Point(3, 200), new Point(3, 300)],
            CanToolBox.App.Panels.PanelsViewModel.Pair(xs, ys, 0));
        Assert.Equal([new Point(3, 200), new Point(3, 300)], CanToolBox.App.Panels.PanelsViewModel.Pair(xs, ys, 20));
    }

    [Fact]
    public void RangesAndScalesAreNeverEmpty()
    {
        var noRange = new DbcSignal { Name = "S", StartBit = 0, Length = 8, IsSigned = true, Factor = 0.5, Offset = 10 };
        Assert.Equal((-54.0, 73.5), CanToolBox.App.Panels.PanelsViewModel.DefaultRange(noRange));
        Assert.Equal((0.0, 1.0), CanToolBox.App.Panels.XyPlotView.Scale([]));
        Assert.Equal((4.5, 5.5), CanToolBox.App.Panels.XyPlotView.Scale([5, 5]));
        (double lo, double hi) = CanToolBox.App.Panels.XyPlotView.Scale([0, 100, double.NaN]);
        Assert.Equal((-5.0, 105.0), (lo, hi));
    }

    [Fact]
    public void ABrokenLayoutFileIsKeptAside()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Store, "{ not json");
        string? status = null;
        (DbcSet dbc, SignalHistory history) = Demo();
        var vm = new CanToolBox.App.Panels.PanelsViewModel(history, dbc, s => status = s, Store);
        Assert.Empty(vm.Items);
        Assert.Contains("panels.json.bad", status, StringComparison.Ordinal);
        Assert.True(File.Exists(Store + ".bad"));
    }
}

/// <summary>A tester and the demo XCP/CCP ECU on a private virtual bus.</summary>
internal sealed class XcpBench : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private readonly List<IFrameSink> _sinks = [];

    public XcpBench()
    {
        var bus = new CanToolBox.Adapters.Virtual.VirtualBus("xcp-" + Guid.NewGuid().ToString("N"));
        Tester = new CanToolBox.Adapters.Virtual.VirtualChannel(bus, new DeviceInfo("virtual", "tester", "Tester", new AdapterCapabilities()), new BusConfig());
        Ecu = new DemoXcpEcu(new CanToolBox.Adapters.Virtual.VirtualChannel(bus, new DeviceInfo("virtual", "xcp", "ECU", new AdapterCapabilities()), new BusConfig { ReceiveOwnMessages = false }));
        _pump = Task.Run(async () =>
        {
            await foreach (CanFrame f in Tester.Received.ReadAllAsync(_cts.Token))
            {
                lock (_sinks)
                {
                    foreach (IFrameSink s in _sinks) s.OnFrame(f);
                }
            }
        });
    }

    public CanToolBox.Adapters.Virtual.VirtualChannel Tester { get; }

    public DemoXcpEcu Ecu { get; }

    public FrameSender Send => (f, ct) => Tester.SendAsync(f, ct);

    public static A2lFile A2l() => CanToolBox.Diagnostics.A2l.Load(DatabaseImportTests.Sample("demo-xcp.a2l"));

    public CalibrationSession Session(bool ccp)
    {
        A2lFile a2l = A2l();
        ICalibrationClient client = CalibrationSession.CreateClient(a2l, Send, ccp);
        lock (_sinks) _sinks.Add(client);
        return new CalibrationSession(a2l, client);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
        }

        await Tester.DisposeAsync();
        await Ecu.DisposeAsync();
        _cts.Dispose();
    }
}

/// <summary>F13: A2L files, XCP and CCP.</summary>
[Collection(BusyTests.Name)]
public class CalibrationTests
{
    [Fact]
    public void ReadsTheDemoA2l()
    {
        A2lFile a2l = XcpBench.A2l();
        Assert.Equal("DemoProject", a2l.ProjectName);
        Assert.Equal("DemoEcu", a2l.ModuleName);
        Assert.Empty(a2l.Warnings);
        Assert.Equal(new A2lXcpOnCan(0x7F0, 0x7F1, 500000, false, false), a2l.Xcp);
        Assert.Equal(new A2lCcp(0x6E0, 0x6E1, 0x39, false, false), a2l.Ccp);
        Assert.Equal([(0, "10ms", 10.0), (1, "100ms", 100.0)], a2l.Events.Select(e => (e.Number, e.Name, e.PeriodMs)));
        Assert.Equal(["EngineSpeed", "CoolantTemp", "Gear", "Counter", "Throttle"], a2l.Measurements.Select(m => m.Name));

        A2lMeasurement temp = a2l.Measurements[1];
        Assert.Equal((0x20000004u, A2lDataType.UByte, "degC"), (temp.Address, temp.DataType, temp.Unit));
        Assert.Equal(50.0, temp.Decode([90])[0]);
        Assert.True(a2l.Measurements[4].Writable);
        Assert.Equal("D", a2l.Measurements[2].Conversion.FormatValue(3));
        Assert.Equal("12.34 %", a2l.Measurements[4].FormatValue([0xD2, 0x04]));

        A2lCharacteristic gain = (A2lCharacteristic)a2l.Find("TempGain")!;
        Assert.Equal((A2lDataType.UWord, 1.5), (gain.DataType, gain.Decode([150, 0])[0]));
        Assert.Equal([150, 0], gain.Encode([1.5]));
        Assert.Throws<ArgumentOutOfRangeException>(() => gain.Encode([6]));
        var curve = (A2lCharacteristic)a2l.Find("fancurve")!;
        Assert.Equal(("CURVE", 8, null), (curve.Kind, curve.Count, curve.Unsupported));
        var map = (A2lCharacteristic)a2l.Find("SpeedMap")!;
        Assert.Equal([4, 4], map.Dimensions);
        Assert.Equal(16, map.Size);
        Assert.Equal(4, ((A2lCharacteristic)a2l.Find("RevLimits")!).Count);
        Assert.True(((A2lCharacteristic)a2l.Find("EcuName")!).IsText);
    }

    [Fact]
    public void ToleratesCommentsQuotesAndBigEndian()
    {
        const string text = """
            /begin PROJECT P ""
              /begin MODULE M "with \"quotes\" // not a comment"
                // a line comment
                /begin MOD_COMMON "" BYTE_ORDER MSB_FIRST /end MOD_COMMON
                /begin COMPU_METHOD CM "" LINEAR "%5.1" "V" COEFFS_LINEAR 0.1 0 /end COMPU_METHOD
                /begin MEASUREMENT Volts /* inline */ "Supply" UWORD CM 0 0 0 100 ECU_ADDRESS 0x1000 /end MEASUREMENT
                /begin MEASUREMENT NoAddress "" UWORD CM 0 0 0 100 /end MEASUREMENT
                /begin CHARACTERISTIC Inline "" CURVE 0x2000 RL 0 CM 0 10
                  /begin AXIS_DESCR STD_AXIS NO_INPUT_QUANTITY CM 4 0 10 /end AXIS_DESCR
                /end CHARACTERISTIC
                /begin RECORD_LAYOUT RL NO_AXIS_PTS_X 1 UBYTE AXIS_PTS_X 2 UBYTE INDEX_INCR DIRECT FNC_VALUES 3 UBYTE COLUMN_DIR DIRECT /end RECORD_LAYOUT
              /end MODULE
            /end PROJECT
            """;
        A2lFile a2l = A2l.Parse(text);
        A2lMeasurement volts = Assert.Single(a2l.Measurements);
        Assert.Equal("M", a2l.ModuleName);
        Assert.True(volts.BigEndian);
        Assert.Equal("1234.5 V", volts.FormatValue([0x30, 0x39]));
        Assert.Contains(a2l.Warnings, w => w.Contains("NoAddress", StringComparison.Ordinal));
        Assert.NotNull(((A2lCharacteristic)a2l.Find("Inline")!).Unsupported);
        Assert.Throws<FormatException>(() => A2l.Parse("/begin PROJECT P \"\" /end PROJECT"));
    }

    [Fact]
    public void PacksDaqEntriesIntoOdts()
    {
        var odts = CalibrationClientBase.Pack([new DaqEntry(0x100, 0, 4), new DaqEntry(0x200, 0, 4), new DaqEntry(0x300, 0, 1), new DaqEntry(0x400, 0, 16)], 7, [4, 2, 1]);
        Assert.All(odts, o => Assert.True(o.Sum(e => e.Size) <= 7));
        Assert.Equal(25, odts.Sum(o => o.Sum(e => e.Size)));
        Assert.Equal(new DaqElement(1, 0, 2, 0x200, 0), odts[0][1]); // the second float is split over two ODTs
        Assert.Equal(new DaqElement(1, 2, 1, 0x202, 0), odts[0][2]);
        Assert.Equal(new DaqElement(1, 3, 1, 0x203, 0), odts[1][0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsAndCalibratesTheDemoEcu(bool ccp)
    {
        await using var bench = new XcpBench();
        await using CalibrationSession session = bench.Session(ccp);
        await session.Client.ConnectAsync();
        Assert.Contains(ccp ? "CCP 2.1, station 0x0039" : "XCP 1.1", session.Client.Description, StringComparison.Ordinal);

        Assert.Equal(800, (await session.ReadAsync("IdleSpeedTarget")).Value);
        Assert.Equal("DEMO-ECU 1.0", (await session.ReadAsync("EcuName")).Text);
        Assert.Equal(new[] { 6500.0, 6000, 5500, 5000 }, (await session.ReadAsync("RevLimits")).Values);
        Assert.Equal(16, (await session.ReadAsync("SpeedMap")).Values.Length);

        A2lValue written = await session.WriteAsync("IdleSpeedTarget", [950]);
        Assert.Equal(950, written.Value);
        Assert.Equal(950, BitConverter.ToUInt16(bench.Ecu.Memory, 0x10));
        Assert.Equal(1.25, (await session.WriteAsync("TempGain", [1.25])).Value);
        Assert.Equal(new[] { 0.0, 5, 10, 25, 40, 60, 80, 100 }, (await session.WriteAsync("FanCurve", [0, 5, 10, 25, 40, 60, 80, 100])).Values);
        Assert.Equal("TUNED", (await session.WriteTextAsync("EcuName", "TUNED")).Text);

        CalibrationException limits = await Assert.ThrowsAsync<CalibrationException>(() => session.WriteAsync("IdleSpeedTarget", [2000]));
        Assert.Contains("limits", limits.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<CalibrationException>(() => session.WriteAsync("EngineSpeed", [1]));
        await Assert.ThrowsAsync<CalibrationException>(() => session.ReadAsync("Nope"));

        double speed = (await session.ReadAsync("EngineSpeed")).Value;
        Assert.InRange(speed, 900, 3400);
        await session.Client.DisconnectAsync();
        Assert.False(session.Client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeasuresByDaq(bool ccp)
    {
        await using var bench = new XcpBench();
        await using CalibrationSession session = bench.Session(ccp);
        await session.Client.ConnectAsync();
        var samples = new System.Collections.Concurrent.ConcurrentQueue<MeasurementSample>();
        session.Sample += (_, s) => samples.Enqueue(s);
        string how = await session.StartAsync(["EngineSpeed", "CoolantTemp", "Counter", "Gear", "Throttle", "RevLimits"], eventChannel: 0);
        Assert.StartsWith(ccp ? "CCP DAQ on event 0 (10ms, 10 ms)" : "XCP DAQ on event 0 (10ms, 10 ms)", how, StringComparison.Ordinal);
        Assert.False(session.IsPolling);

        await WaitForAsync(() => samples.Count >= 10);
        await session.StopAsync();
        MeasurementSample[] got = [.. samples];
        Assert.All(got, s => Assert.Equal(6, s.Values.Count));
        Assert.All(got, s => Assert.InRange(s.Values[0].Value, 800, 3300));
        Assert.All(got, s => Assert.Equal([6500.0, 6000, 5500, 5000], s.Values[5].Values));

        // The counter goes up by one each 10 ms cycle (a missed cycle on a slow runner skips one).
        double[] counters = [.. got.Select(s => s.Values[2].Value)];
        Assert.True(counters.Zip(counters.Skip(1)).All(p => p.Second > p.First || p.Second < 100), string.Join(",", counters));

        // Stopped: nothing more comes.
        int count = samples.Count;
        await Task.Delay(100);
        Assert.InRange(samples.Count, count, count + 1);
    }

    [Fact]
    public async Task PollsWhenAsked()
    {
        await using var bench = new XcpBench();
        await using CalibrationSession session = bench.Session(ccp: false);
        await session.Client.ConnectAsync();
        var samples = new System.Collections.Concurrent.ConcurrentQueue<MeasurementSample>();
        session.Sample += (_, s) => samples.Enqueue(s);
        string how = await session.StartAsync(["Gear", "CoolantTemp"], pollPeriod: TimeSpan.FromMilliseconds(20));
        Assert.StartsWith("Polling every 20 ms", how, StringComparison.Ordinal);
        await WaitForAsync(() => samples.Count >= 3);
        await session.StopAsync();
        Assert.All(samples, s => Assert.Contains(s.Values[0].Text, new[] { "P", "R", "N", "D" }));
    }

    [Fact]
    public async Task ANoAnswerIsATimeout()
    {
        await using var bench = new XcpBench();
        using var client = new XcpClient(new CalibrationOptions { CommandId = 0x123, ResponseId = 0x124, Timeout = TimeSpan.FromMilliseconds(50) }, bench.Send);
        CalibrationException ex = await Assert.ThrowsAsync<CalibrationException>(() => client.ConnectAsync());
        Assert.Null(ex.ErrorCode);
        Assert.Contains("no answer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusalsCarryTheErrorCode()
    {
        await using var bench = new XcpBench();
        await using CalibrationSession session = bench.Session(ccp: false);
        await session.Client.ConnectAsync();
        CalibrationException ex = await Assert.ThrowsAsync<CalibrationException>(() => session.Client.ReadAsync(0x1000, 0, 4));
        Assert.Equal((byte)0x22, ex.ErrorCode);
        Assert.Contains("ERR_OUT_OF_RANGE", ex.Message, StringComparison.Ordinal);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not come true in 10 s.");
            await Task.Delay(10);
        }
    }
}

/// <summary>F13: cantoolbox xcp against the demo ECU.</summary>
[Collection(BusyTests.Name)]
public class XcpCliTests
{
    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, new CanToolBox.Adapters.Virtual.VirtualBusNetwork());
        return (code, output.ToString(), error.ToString());
    }

    private static string A2lPath => DatabaseImportTests.Sample("demo-xcp.a2l");

    [Fact]
    public async Task ListsReadsWritesAndMeasures()
    {
        (int code, string output, _) = await Run("xcp", "--a2l", A2lPath, "--list");
        Assert.Equal(0, code);
        Assert.Contains("XCP on CAN: master 0x7F0, slave 0x7F1, 500 kbit/s", output, StringComparison.Ordinal);
        Assert.Contains("SpeedMap", output, StringComparison.Ordinal);

        string csv = Path.Combine(Path.GetTempPath(), $"ctb-xcp-{Guid.NewGuid():N}.csv");
        (code, output, string error) = await Run("xcp", "--device", "virtual:demo", "--a2l", A2lPath, "--read", "Gear", "--write", "IdleSpeedTarget=900", "--write", "RevLimits=7000,6500,6000,5500",
            "--measure", "EngineSpeed,Counter", "--duration", "500ms", "--csv", csv);
        Assert.True(code == 0, error);
        string[] rows = File.ReadAllLines(csv);
        File.Delete(csv);
        Assert.Equal("time_s,EngineSpeed,Counter", rows[0]);
        Assert.True(rows.Length > 10, $"{rows.Length} rows");
        Assert.Matches("Gear = [PRND]", output);
        Assert.Contains("IdleSpeedTarget := 900 rpm", output, StringComparison.Ordinal);
        Assert.Contains("RevLimits := 7000 6500 6000 5500 rpm", output, StringComparison.Ordinal);
        Assert.Contains("time_s,EngineSpeed,Counter", output, StringComparison.Ordinal);
        Assert.Contains("XCP DAQ on event 0", error, StringComparison.Ordinal);

        (code, output, error) = await Run("xcp", "--device", "virtual:demo", "--a2l", A2lPath, "--ccp", "--measure", "Counter", "--poll", "50ms", "--duration", "300ms");
        Assert.True(code == 0, error);
        Assert.Contains("CCP 2.1", output, StringComparison.Ordinal);
        Assert.Contains("Polling every 50 ms", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptsCalibrate()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ctb-xcp-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string script = Path.Combine(folder, "tune.csx");
            File.WriteAllText(script, $$"""
                var ecu = await OpenXcpAsync(@"{{A2lPath}}");
                Print(ecu.Client.Description);
                Print((await ecu.WriteAsync("TempGain", [2.5])).Text);
                int n = 0;
                ecu.Sample += (_, s) => n++;
                Print(await ecu.StartAsync(["EngineSpeed", "Gear"]));
                await Task.Delay(300);
                await ecu.StopAsync();
                Print(n > 5 ? "DAQ ok" : $"only {n} cycles");
                var ccp = await OpenXcpAsync(@"{{A2lPath}}", ccp: true);
                Print((await ccp.ReadAsync("TempGain")).Text);
                """);
            (int code, string output, string error) = await Run("run", script, "--device", "virtual:demo");
            Assert.True(code == 0, error + output);
            Assert.Contains("XCP 1.1", output, StringComparison.Ordinal);
            Assert.Contains("DAQ ok", output, StringComparison.Ordinal);
            Assert.Equal(2, output.Split('\n').Count(l => l.TrimEnd().EndsWith("2.50", StringComparison.Ordinal)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ReportsMistakes()
    {
        Assert.Equal(2, (await Run("xcp", "--a2l", A2lPath)).Code);
        Assert.Equal(2, (await Run("xcp", "--a2l", A2lPath, "--device", "virtual:demo", "--read", "Nope")).Code);
        (int code, _, string error) = await Run("xcp", "--device", "virtual:demo", "--a2l", A2lPath, "--write", "IdleSpeedTarget=5000");
        Assert.Equal(1, code);
        Assert.Contains("outside IdleSpeedTarget's limits 600 … 1200.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Parameter", error, StringComparison.Ordinal);

        // Nobody answers on these IDs.
        (code, _, error) = await Run("xcp", "--device", "virtual:demo", "--a2l", A2lPath, "--cro", "123", "--dto", "124", "--timeout", "50ms", "--read", "Gear");
        Assert.Equal(3, code);
        Assert.Contains("no answer", error, StringComparison.Ordinal);
    }
}

/// <summary>F13: the XCP/CCP tab against the demo ECU on virtual:demo.</summary>
[Collection(BusyTests.Name)]
public class CalibrationViewModelTests
{
    [Theory]
    [InlineData("XCP")]
    [InlineData("CCP")]
    public async Task ConnectsCalibratesAndMeasures(string protocol)
    {
        await using var dispatcher = new FrameDispatcher();
        var adapter = new CanToolBox.Adapters.Virtual.VirtualAdapter(new CanToolBox.Adapters.Virtual.VirtualBusNetwork());
        DeviceInfo demo = (await adapter.EnumerateAsync()).First(d => d.DeviceId == "demo");
        IBusChannel channel = await adapter.OpenAsync(demo, new BusConfig { Channel = 1 });
        dispatcher.Attach(channel);
        var vm = new CanToolBox.App.Calibration.CalibrationViewModel(() => channel, dispatcher, _ => { }, new DbcEditorFileChoiceTests.NoDialogs());
        try
        {
            Assert.False(vm.StartCommand.CanExecute(null));
            vm.Load(DatabaseImportTests.Sample("demo-xcp.a2l"));
            Assert.Equal(11, vm.Rows.Count);
            Assert.Equal(["Event 0: 10ms (10 ms)", "Event 1: 100ms (100 ms)", CanToolBox.App.Calibration.CalibrationViewModel.PollingChoice], vm.EventChoices);
            vm.Protocol = protocol;
            Assert.Equal(protocol == "CCP" ? ("6E0", "6E1") : ("7F0", "7F1"), (vm.CommandIdText, vm.ResponseIdText));

            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.True(vm.IsConnected, vm.StatusText);
            CanToolBox.App.Calibration.CalibrationRow idle = vm.Rows.Single(r => r.Name == "IdleSpeedTarget");
            Assert.Equal("800 rpm", idle.Value);
            Assert.Equal("6500 6000 5500 5000 rpm", vm.Rows.Single(r => r.Name == "RevLimits").Value);

            idle.NewValue = "1000";
            await vm.WriteCommand.ExecuteAsync(idle);
            Assert.Equal("1000 rpm", idle.Value);
            Assert.Equal(string.Empty, idle.NewValue);
            idle.NewValue = "lots";
            await vm.WriteCommand.ExecuteAsync(idle);
            Assert.Contains("is not a number", vm.StatusText, StringComparison.Ordinal);
            CanToolBox.App.Calibration.CalibrationRow gear = vm.Rows.Single(r => r.Name == "Gear");
            Assert.False(gear.CanWrite);

            vm.Rows.Single(r => r.Name == "EngineSpeed").Measure = true;
            gear.Measure = true;
            await vm.StartCommand.ExecuteAsync(null);
            Assert.True(vm.IsMeasuring, vm.StatusText);
            Assert.StartsWith($"{protocol} DAQ on event 0", vm.StatusText, StringComparison.Ordinal);
            gear.Value = string.Empty;
            for (int i = 0; i < 200 && gear.Value.Length == 0; i++)
            {
                await Task.Delay(20);
                vm.Refresh();
            }

            Assert.Contains(gear.Value, new[] { "P", "R", "N", "D" });
            await vm.StopCommand.ExecuteAsync(null);
            Assert.StartsWith("Stopped after", vm.StatusText, StringComparison.Ordinal);

            vm.Filter = "speed";
            Assert.Equal(["EngineSpeed", "IdleSpeedTarget", "SpeedMap"], vm.VisibleRows.Select(r => r.Name));
            await vm.DisconnectCommand.ExecuteAsync(null);
            Assert.False(vm.IsConnected);
        }
        finally
        {
            await dispatcher.DetachAsync(channel);
            await channel.DisposeAsync();
        }
    }

    [Fact]
    public void ParsesValuesToWrite()
    {
        A2lFile a2l = XcpBench.A2l();
        Assert.Equal([3.0], CanToolBox.App.Calibration.CalibrationViewModel.ParseValues(a2l.Find("Gear")!, "d"));
        Assert.Equal([1.0, 2, 3, 4], CanToolBox.App.Calibration.CalibrationViewModel.ParseValues(a2l.Find("RevLimits")!, "1, 2;3 4"));
        Assert.Null(CanToolBox.App.Calibration.CalibrationViewModel.ParseValues(a2l.Find("RevLimits")!, "1 2 3"));
    }
}

/// <summary>
/// Tests that keep buses busy for a while (DAQ every 10 ms, demo traffic). They run on their own, not beside the
/// other classes, so a small CI runner does not starve the tests that check timing.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyTests
{
    public const string Name = "Busy buses";
}
