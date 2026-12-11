using System.Collections.Concurrent;
using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;

namespace CanToolBox.Tests;

public class IsoTpAddressingTests
{
    private static (IsoTpChannel A, IsoTpChannel B, ConcurrentQueue<CanFrame> Frames) Pair(IsoTpOptions a, IsoTpOptions b)
    {
        var frames = new ConcurrentQueue<CanFrame>();
        IsoTpChannel? left = null, right = null;
        left = new IsoTpChannel(a, (f, _) => { frames.Enqueue(f); right!.OnFrame(f); return ValueTask.CompletedTask; });
        right = new IsoTpChannel(b, (f, _) => { frames.Enqueue(f); left.OnFrame(f); return ValueTask.CompletedTask; });
        return (left, right, frames);
    }

    private static readonly IsoTpOptions Tester = new()
    {
        TxId = 0x6F1, RxId = 0x640, Addressing = IsoTpAddressing.Extended, TargetAddress = 0x40, SourceAddress = 0xF1,
    };

    private static readonly IsoTpOptions Ecu = new()
    {
        TxId = 0x640, RxId = 0x6F1, Addressing = IsoTpAddressing.Extended, TargetAddress = 0xF1, SourceAddress = 0x40,
    };

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)(i * 3)).ToArray();

    [Fact]
    public async Task ExtendedAddressingPutsTheTargetFirstInEveryFrame()
    {
        (IsoTpChannel tester, IsoTpChannel ecu, ConcurrentQueue<CanFrame> frames) = Pair(Tester, Ecu);

        // Six bytes still fit a single frame; seven do not.
        await tester.SendAsync(Bytes(6));
        Assert.Equal(Bytes(6), await ecu.ReceiveAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal("6F1#4006000306090C0F", CandumpText.Format(Assert.Single(frames)));

        frames.Clear();
        await tester.SendAsync(Bytes(20));
        Assert.Equal(Bytes(20), await ecu.ReceiveAsync(TimeSpan.FromSeconds(1)));
        CanFrame[] all = [.. frames];
        Assert.Equal("6F1#401014000306090C", CandumpText.Format(all[0])); // FF: 5 data bytes after address and length
        Assert.Equal("640#F1300000CCCCCCCC", CandumpText.Format(all[1])); // FC to the tester, with its address
        Assert.All(all.Where(f => f.Id == 0x6F1), f => Assert.Equal(0x40, f.Data.Span[0]));
        Assert.Equal(1 + 3, all.Count(f => f.Id == 0x6F1)); // 20 = 5 + 6 + 6 + 3
    }

    [Fact]
    public async Task FramesForAnotherAddressAreIgnored()
    {
        (IsoTpChannel tester, IsoTpChannel ecu, _) = Pair(Tester, Ecu);
        ecu.OnFrame(CanFrame.Classic(0x6F1, new byte[] { 0x41, 0x02, 0x3E, 0x00, 0, 0, 0, 0 })); // for ECU 41
        ecu.OnFrame(CanFrame.Classic(0x6F1, new byte[] { 0x40, 0x02, 0x3E, 0x00, 0, 0, 0, 0 }));
        Assert.Equal(new byte[] { 0x3E, 0x00 }, await ecu.ReceiveAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<TimeoutException>(() => ecu.ReceiveAsync(TimeSpan.FromMilliseconds(50)));
        tester.Dispose();
    }

    [Fact]
    public async Task MixedAddressingUsesTheSameByteBothWays()
    {
        var a = new IsoTpOptions { TxId = 0x18CE10F1, RxId = 0x18CEF110, Extended = true, Addressing = IsoTpAddressing.Mixed, TargetAddress = 0x2A };
        var b = a with { TxId = 0x18CEF110, RxId = 0x18CE10F1 };
        (IsoTpChannel x, IsoTpChannel y, ConcurrentQueue<CanFrame> frames) = Pair(a, b);
        await x.SendAsync(Bytes(40));
        Assert.Equal(Bytes(40), await y.ReceiveAsync(TimeSpan.FromSeconds(1)));
        Assert.All(frames, f => Assert.Equal(0x2A, f.Data.Span[0]));
        Assert.Contains(frames, f => f.Id == 0x18CEF110 && f.Data.Span[1] == 0x30); // flow control, also with the AE
    }

    [Fact]
    public async Task FdWithAnAddressByteLosesOneByteEverywhere()
    {
        IsoTpOptions a = Tester with { Fd = true, FrameLength = 64, Padding = null };
        IsoTpOptions b = Ecu with { Fd = true, FrameLength = 64, Padding = null };
        (IsoTpChannel tester, IsoTpChannel ecu, ConcurrentQueue<CanFrame> frames) = Pair(a, b);

        // 61 bytes: an FD single frame with the escape (1 address + 2 PCI + 61 = 64).
        await tester.SendAsync(Bytes(61));
        Assert.Equal(Bytes(61), await ecu.ReceiveAsync(TimeSpan.FromSeconds(1)));
        CanFrame sf = Assert.Single(frames);
        Assert.Equal(64, sf.Length);
        Assert.Equal(new byte[] { 0x40, 0x00, 61 }, sf.Data.Span[..3].ToArray());

        frames.Clear();
        await tester.SendAsync(Bytes(62));
        Assert.Equal(Bytes(62), await ecu.ReceiveAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(0x10, frames.First().Data.Span[1]); // now a first frame
    }

    [Fact]
    public void SingleFrameBuildsTesterPresent()
    {
        using var channel = new IsoTpChannel(Tester, (_, _) => ValueTask.CompletedTask);
        Assert.Equal("6F1#40023E80CCCCCCCC", CandumpText.Format(channel.SingleFrame([0x3E, 0x80])));
        Assert.Throws<ArgumentException>(() => channel.SingleFrame(new byte[7]));
    }

    [Fact]
    public async Task TheDemoBodyControllerAnswersWithExtendedAddressing()
    {
        await using var bench = new DemoEcuBench();
        var uds = new UdsClient(bench.Add(new IsoTpChannel(Tester, bench.Send))) { ResponseTimeout = TimeSpan.FromSeconds(5) };
        Assert.Equal(DemoEcu.Vin, Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF190)));
        byte[] longRecord = await uds.ReadDataAsync(0x0301); // 120 bytes: FF and CFs with the address byte
        Assert.Equal(120, longRecord.Length);
        Assert.Equal(0xAF, longRecord[15]);
        await uds.StartSessionAsync(3);
        Assert.Equal(new byte[] { 3 }, await uds.ReadDataAsync(0xF186));
        Assert.Equal(0x11, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestAsync([0x27, 0x01]))).Code);

        // Normal addressing on the same IDs reaches nobody.
        var plain = new UdsClient(bench.Add(new IsoTpChannel(new IsoTpOptions { TxId = 0x6F1, RxId = 0x640 }, bench.Send))) { ResponseTimeout = TimeSpan.FromMilliseconds(200) };
        await Assert.ThrowsAsync<TimeoutException>(() => plain.ReadDataAsync(0xF190));
    }
}

public class LdfTests
{
    internal static string SamplePath()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string candidate = Path.Combine(d.FullName, "samples", "ctb-demo.ldf");
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("samples/ctb-demo.ldf not found");
    }

    private static readonly Lazy<DbcDatabase> Demo = new(() => LdfParser.Load(SamplePath()));

    [Fact]
    public void TheSampleLoadsWithoutWarnings()
    {
        DbcDatabase db = Demo.Value;
        Assert.Empty(db.Warnings);
        Assert.True(db.IsLin);
        Assert.Equal("2.1", db.Version);
        Assert.Equal(19_200.0, db.NumberAttribute("LIN_speed"));
        Assert.Equal(["BodyMaster", "RainLightSensor", "SwitchPanel"], db.Nodes.Select(n => n.Name));
        Assert.Equal(["LightCommand", "SensorData", "SwitchState", "MasterReq", "SlaveResp"], db.Messages.Select(m => m.Name));
        Assert.All(db.Messages, m => Assert.True(m.IsLin));
        Assert.Equal("LIN 20", db.FindByName("SensorData")!.IdText);
        Assert.Equal("RainLightSensor", db.FindByName("SensorData")!.Transmitter);
    }

    [Fact]
    public void ChecksumModelFollowsTheNodesProtocol()
    {
        DbcDatabase db = Demo.Value;
        Assert.False(db.FindByName("SensorData")!.LinClassicChecksum); // LIN 2.1 node
        Assert.True(db.FindByName("SwitchState")!.LinClassicChecksum); // LIN 1.3 node
        Assert.True(db.FindByName("MasterReq")!.LinClassicChecksum); // diagnostic frames always
    }

    [Fact]
    public void LinFramesDecodeWithTheirEncodings()
    {
        DbcDatabase db = Demo.Value;
        CanFrame sensor = CanFrame.Lin(0x20, new byte[] { 40, 100, 7, 0 });
        DbcMessage m = db.Find(sensor)!;
        Assert.Equal("SensorData", m.Name);
        var values = m.Decode(sensor.Data.Span).ToDictionary(d => d.Signal.Name);
        Assert.Equal(40, values["Rain"].Value);
        Assert.Equal(400, values["AmbientLight"].Value);
        Assert.Equal("lx", values["AmbientLight"].Signal.Unit);
        Assert.Equal("ok", values["SensorStatus"].Description);

        // 0xFF has a name of its own; the widest physical range sets the scale.
        DbcSignal brightness = db.FindByName("LightCommand")!.FindSignal("Brightness")!;
        Assert.Equal(0.5, brightness.Factor);
        Assert.Equal(100, brightness.Maximum);
        Assert.Equal("not available", brightness.Describe(0xFF));

        // A CAN frame with the same ID, a header and an error frame do not match.
        Assert.Null(db.Find(CanFrame.Classic(0x20, new byte[4])));
        Assert.Null(db.Find(CanFrame.LinHeader(0x20)));
        Assert.Null(db.Find(CanFrame.LinErrorFrame(0x20, LinError.Checksum)));
    }

    [Fact]
    public void EncodingBuildsLinFramesWithStartValues()
    {
        DbcMessage light = Demo.Value.FindByName("LightCommand")!;
        CanFrame frame = light.ToFrame(light.Encode(new Dictionary<string, double> { ["LightOn"] = 1 }));
        Assert.Equal("L10#0132", CandumpText.Format(frame)); // brightness starts at 50 (raw)
        DbcMessage sw = Demo.Value.FindByName("SwitchState")!;
        Assert.Equal("L21#0000_c", CandumpText.Format(sw.ToFrame(sw.Encode())));
    }

    [Fact]
    public void SchedulesBecomeFramesAndHeaders()
    {
        LinScheduleTable normal = Demo.Value.LinSchedules.Single(t => t.Name == "Normal");
        Assert.Equal(90, normal.CycleMs);
        Assert.Equal(["L10#0032", "L20#R", "L21#R"], normal.Entries.Select(e => CandumpText.Format(e.Frame!)));

        LinScheduleTable diag = Demo.Value.LinSchedules.Single(t => t.Name == "ReadSensorId");
        Assert.Equal(["L3C#0A06B200FF7FFFFF", "L3D#R"], diag.Entries.Select(e => CandumpText.Format(e.Frame!)));
    }

    [Fact]
    public void NodeConfigurationCommandsAreBuilt()
    {
        const string ldf = """
            LIN_description_file;
            LIN_protocol_version = "2.1";
            LIN_language_version = "2.1";
            LIN_speed = 10.417 kbps;
            Nodes { Master: M, 10 ms, 0 ms; Slaves: S; }
            Signals { A: 8, 0, S, M; B: 4, 0xF, S, M; }
            Frames { F1: 0x11, S, 1 { A, 0; } F2: 0x12, S { B, 0; } }
            Node_attributes {
              S { LIN_protocol = "2.1"; configured_NAD = 0x22; initial_NAD = 0x01; product_id = 0x1234, 0x5678, 0;
                  configurable_frames { F1; F2; } }
            }
            Schedule_tables {
              Config {
                AssignNAD { S } delay 10 ms;
                AssignFrameIdRange { S, 0 } delay 10 ms;
                SaveConfiguration { S } delay 10 ms;
                UnassignFrameId { S, F1 } delay 10 ms;
              }
            }
            """;
        DbcDatabase db = LdfParser.Parse(ldf);
        Assert.Equal(10_417, db.NumberAttribute("LIN_speed")!.Value, 3);
        Assert.Equal(1, db.FindByName("F2")!.Size); // no length given: from its signals
        Assert.Equal(0xFul, db.FindByName("F2")!.FindSignal("B")!.InitialRaw);
        LinScheduleEntry[] e = [.. db.LinSchedules.Single().Entries];
        Assert.Equal("L3C#0106B034127856 22".Replace(" ", string.Empty, StringComparison.Ordinal), CandumpText.Format(e[0].Frame!));
        Assert.Equal($"L3C#2206B700{LinBus.ProtectedId(0x11):X2}{LinBus.ProtectedId(0x12):X2}FFFF", CandumpText.Format(e[1].Frame!));
        Assert.Equal("L3C#2201B6FFFFFFFFFF", CandumpText.Format(e[2].Frame!));
        Assert.Null(e[3].Frame);
        Assert.Contains(db.Warnings, w => w.Contains("UnassignFrameId", StringComparison.Ordinal));
    }

    [Fact]
    public void ProblemsAreReportedAndTheRestIsRead()
    {
        const string ldf = """
            LIN_description_file;
            LIN_protocol_version = "1.3";
            /* a block comment
               over two lines */
            Signals { Good: 8, 0, M, S; Bad 8, 0; }
            Frames { F: 0x05, M, 2 { Good, 0; Missing, 8; } Big: 0x50, M, 1 { Good, 0; } }
            Node_composition { Whatever { x, y; } }
            """;
        DbcDatabase db = LdfParser.Parse(ldf);
        Assert.True(db.FindByName("F")!.LinClassicChecksum); // a LIN 1.3 cluster
        Assert.Contains(db.Warnings, w => w.StartsWith("Line 5", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("Missing", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("above 0x3F", StringComparison.Ordinal));
        Assert.Throws<FormatException>(() => LdfParser.Parse("VERSION \"\""));
    }

    [Fact]
    public async Task DecodesTheVirtualLinDemo()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo device = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.LinDemoDeviceId);
        await using IBusChannel channel = await adapter.OpenAsync(device, new BusConfig { NominalBitrate = 19_200 });
        var set = new DbcSet();
        set.Add(Demo.Value);
        var seen = new HashSet<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await foreach (CanFrame f in channel.Received.ReadAllAsync(cts.Token))
        {
            if (set.Find(f) is not { } m) continue;
            foreach (DecodedSignal d in m.Decode(f.Data.Span).Where(d => d.Description is null)) Assert.InRange(d.Value, d.Signal.Minimum, d.Signal.Maximum);
            seen.Add(m.Name);
            if (seen.Count == 3) break;
        }

        Assert.Equal(["LightCommand", "SensorData", "SwitchState"], seen.Order());
    }
}
