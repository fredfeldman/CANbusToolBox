using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using CanToolBox.App;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

/// <summary>Several channels open at once: the dispatcher's per-channel sinks and channel numbering.</summary>
public class MultiChannelTests
{
    /// <summary>A channel whose frames the test pushes in.</summary>
    private sealed class PushChannel(int number) : IBusChannel
    {
        private readonly Channel<CanFrame> _frames = System.Threading.Channels.Channel.CreateUnbounded<CanFrame>();

        public DeviceInfo Device { get; } = new("test", $"push{number}", $"Push {number}", new AdapterCapabilities());

        public BusConfig Config { get; } = new() { Channel = number, NominalBitrate = 500_000 };

        public ChannelReader<CanFrame> Received => _frames.Reader;

        public BusStatus Status => new(BusState.ErrorActive, null, null, 0, 0);

        public event EventHandler<BusStatus>? StatusChanged { add { } remove { } }

        public void Push(uint id) => _frames.Writer.TryWrite(CanFrame.Classic(id, new byte[] { 1 }) with { Channel = Config.Channel });

        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _frames.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Collect : IFrameSink
    {
        private readonly List<CanFrame> _frames = [];

        public void OnFrame(CanFrame frame)
        {
            lock (_frames) _frames.Add(frame);
        }

        public List<(int Channel, uint Id)> Seen()
        {
            lock (_frames) return _frames.Select(f => (f.Channel, f.Id)).ToList();
        }
    }

    [Fact]
    public async Task ASinkForOneChannelHearsOnlyThatChannel()
    {
        await using var dispatcher = new FrameDispatcher();
        await using var one = new PushChannel(1);
        await using var two = new PushChannel(2);
        var all = new Collect();
        var onlyTwo = new Collect();
        dispatcher.AddSink(all);
        dispatcher.AddSink(onlyTwo, 2);
        dispatcher.Attach(one);
        dispatcher.Attach(two);

        one.Push(0x100);
        two.Push(0x200);
        one.Push(0x101);
        two.Push(0x201);
        for (int i = 0; i < 200 && all.Seen().Count < 4; i++) await Task.Delay(5);

        Assert.Equal(4, all.Seen().Count);
        Assert.Equal([(2, 0x200u), (2, 0x201u)], onlyTwo.Seen());

        dispatcher.RemoveSink(onlyTwo);
        two.Push(0x202);
        for (int i = 0; i < 200 && all.Seen().Count < 5; i++) await Task.Delay(5);
        Assert.Equal(2, onlyTwo.Seen().Count);
    }

    [Fact]
    public void FrameChannelIsTheConfiguredNumber()
    {
        Assert.Equal(3, new PushChannel(3).FrameChannel());
    }

    [Fact]
    public void ChannelNumbersFillTheLowestGap()
    {
        OpenChannel Open(int n) => new(new PushChannel(n), new DeviceInfo("test", $"d{n}", $"Device {n}", new AdapterCapabilities()), new BusConfig { Channel = n, NominalBitrate = 500_000 });

        Assert.Equal(1, OpenChannel.FreeNumber([]));
        Assert.Equal(2, OpenChannel.FreeNumber([Open(1)]));
        Assert.Equal(2, OpenChannel.FreeNumber([Open(1), Open(3)])); // channel 2 was closed and cleared: its number is used again
        Assert.Equal(4, OpenChannel.FreeNumber([Open(1), Open(3)], [1, 2, 3])); // its frames are still shown: it keeps the number
        Assert.Equal("2: Device 2", Open(2).ToString());
        Assert.Equal("19,200 baud, listen-only", OpenChannel.Describe(new BusConfig { NominalBitrate = 19_200, ListenOnly = true }));
        Assert.Equal("500 kbit/s, FD data 2 Mbit/s", OpenChannel.Describe(new BusConfig { NominalBitrate = 500_000, FdEnabled = true, DataBitrate = 2_000_000 }));
    }

    [Fact]
    public void SignalHistoryKeepsTheSameMessageOnTwoChannelsApart()
    {
        var set = new DbcSet();
        set.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        DbcMessage engine = set.Databases[0].FindByName("EngineData")!;
        DbcSignal rpm = engine.FindSignal("EngineSpeed")!;
        var history = new SignalHistory(set);
        CanFrame Frame(int channel, double value, long t) =>
            engine.ToFrame(engine.Encode(new Dictionary<string, double> { ["EngineSpeed"] = value })) with { Channel = channel, TimestampNs = t };

        history.OnFrame(Frame(1, 1000, 1_000));
        history.OnFrame(Frame(2, 3000, 2_000));
        history.OnFrame(Frame(1, 1100, 3_000));

        Assert.Equal(1100, history.Get(rpm, 1)!.Last!.Value.Value);
        Assert.Equal(3000, history.Get(rpm, 2)!.Last!.Value.Value);
        Assert.Equal(2, history.Get(rpm, 1)!.Count);
        Assert.Same(history.Get(rpm, 1), history.Get(rpm)); // without a channel: the lowest one
        Assert.Equal(2, history.All().Count(s => s.Signal == rpm));
    }
}

/// <summary>Exporting decoded signals to CSV and MF4.</summary>
public class SignalExportTests
{
    private static readonly Lazy<DbcSet> Dbc = new(() =>
    {
        var set = new DbcSet();
        set.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        return set;
    });

    private static DbcMessage Msg(string name) => Dbc.Value.Databases[0].FindByName(name)!;

    private static CanFrame Frame(string message, Dictionary<string, double> values, long ms, int channel = 1) =>
        Msg(message).ToFrame(Msg(message).Encode(values)) with { TimestampNs = ms * 1_000_000, Channel = channel };

    private static List<CanFrame> Sample() =>
    [
        Frame("EngineData", new() { ["EngineSpeed"] = 800, ["CoolantTemp"] = 20, ["Throttle"] = 5 }, 1000),
        Frame("VehicleSpeed", new() { ["Speed"] = 12.5, ["Gear"] = 1 }, 1010),
        CanFrame.Classic(0x7FF, new byte[] { 1, 2, 3 }) with { TimestampNs = 1_015_000_000 }, // unknown: not exported
        Frame("EngineData", new() { ["EngineSpeed"] = 900.25, ["CoolantTemp"] = 21, ["Throttle"] = 6 }, 1020),
        Frame("MultiplexedInfo", new() { ["Page"] = 0, ["BatteryVoltage"] = 12.6 }, 1030),
    ];

    private static string[] ExportCsv(List<CanFrame> frames, SignalExportOptions options)
    {
        using var stream = new MemoryStream();
        SignalExporter.Export(() => frames, Dbc.Value, stream, options);
        return Encoding.UTF8.GetString(stream.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\n')).ToArray();
    }

    [Fact]
    public void WideCsvHasAColumnPerSignalAndARowPerFrame()
    {
        string[] lines = ExportCsv(Sample(), new SignalExportOptions { Format = SignalExportFormat.CsvWide });
        string[] header = lines[0].Split(',');

        Assert.Equal("Time [s]", header[0]);
        Assert.Contains("EngineData.EngineSpeed [rpm]", header);
        Assert.Contains("VehicleSpeed.Speed [km/h]", header);
        Assert.Contains("EngineData.Checksum", header); // no unit, no brackets
        Assert.Equal(5, lines.Length); // header + 4 decoded frames (the unknown one is skipped)

        int rpm = Array.IndexOf(header, "EngineData.EngineSpeed [rpm]");
        int speed = Array.IndexOf(header, "VehicleSpeed.Speed [km/h]");
        string[] first = lines[1].Split(',');
        string[] second = lines[2].Split(',');
        string[] third = lines[3].Split(',');
        Assert.Equal("0.000000", first[0]); // time from the first frame
        Assert.Equal("800", first[rpm]);
        Assert.Equal(string.Empty, first[speed]);
        Assert.Equal("0.010000", second[0]);
        Assert.Equal("12.5", second[speed]);
        Assert.Equal(string.Empty, second[rpm]); // no gap filling
        Assert.Equal("900.25", third[rpm]);
    }

    [Fact]
    public void FillGapsRepeatsTheLastValue()
    {
        string[] lines = ExportCsv(Sample(), new SignalExportOptions { Format = SignalExportFormat.CsvWide, FillGaps = true });
        string[] header = lines[0].Split(',');
        int rpm = Array.IndexOf(header, "EngineData.EngineSpeed [rpm]");
        int speed = Array.IndexOf(header, "VehicleSpeed.Speed [km/h]");

        Assert.Equal("800", lines[2].Split(',')[rpm]); // the VehicleSpeed row still shows the engine speed
        Assert.Equal("12.5", lines[3].Split(',')[speed]);
        Assert.Equal(string.Empty, lines[1].Split(',')[speed]); // nothing to repeat yet
    }

    [Fact]
    public void ExportsOnlyTheChosenSignalsAndNamesChannels()
    {
        List<CanFrame> frames = Sample();
        frames.Add(Frame("EngineData", new() { ["EngineSpeed"] = 3000 }, 1040, channel: 2));
        string[] lines = ExportCsv(frames, new SignalExportOptions
        {
            Format = SignalExportFormat.CsvWide,
            Include = (_, s) => s.Name == "EngineSpeed",
            TimeBaseNs = 0,
        });

        Assert.Equal("Time [s],1:EngineData.EngineSpeed [rpm],2:EngineData.EngineSpeed [rpm]", lines[0]);
        Assert.Equal(4, lines.Length); // three EngineData frames
        Assert.Equal("1.040000,,3000", lines[3]); // times from the given base
    }

    [Fact]
    public void LongCsvHasARowPerValueWithValueNames()
    {
        string[] lines = ExportCsv(Sample(), new SignalExportOptions { Format = SignalExportFormat.CsvLong });

        Assert.Equal("Time [s],Channel,Message,Signal,Value,Unit,Value name", lines[0]);
        Assert.Contains("0.000000,1,EngineData,EngineSpeed,800,rpm,", lines);
        Assert.Contains("0.010000,1,VehicleSpeed,Speed,12.5,km/h,", lines);
        // Only the multiplexed signal for the page that was sent.
        Assert.Contains(lines, l => l.StartsWith("0.030000,1,MultiplexedInfo,BatteryVoltage,12.6", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(",AmbientTemp,", StringComparison.Ordinal));
    }

    [Fact]
    public void QuotesFieldsWithTheSeparator()
    {
        using var stream = new MemoryStream();
        SignalExporter.Export(Sample, Dbc.Value, stream, new SignalExportOptions { Format = SignalExportFormat.CsvLong, Separator = ';' });
        string text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.StartsWith("Time [s];Channel;Message;Signal;Value;Unit;Value name", text, StringComparison.Ordinal);
        Assert.Contains("0.000000;1;EngineData;EngineSpeed;800;rpm;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Mf4HasAGroupPerMessageWithTimeAndSignals()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ctb-signals-{Guid.NewGuid():N}.mf4");
        try
        {
            var start = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.FromHours(1));
            SignalExportResult result = SignalExporter.Export(Sample, Dbc.Value, path, new SignalExportOptions { Format = SignalExportFormat.Mf4, StartTime = start });
            Assert.Equal(4, result.Rows);
            Assert.Equal(5, result.FramesRead);

            byte[] file = File.ReadAllBytes(path);
            Assert.Equal("MDF     4.10    ", Encoding.ASCII.GetString(file, 0, 16));
            using var reader = new Mf4LogReader(new MemoryStream(file));
            Mf4LogReader.Block hd = reader.ReadBlock(64);
            Assert.Equal("##HD", hd.Id);
            Assert.Equal((start.UtcTicks - DateTime.UnixEpoch.Ticks) * 100, BinaryPrimitives.ReadInt64LittleEndian(hd.Data));
            Mf4LogReader.Block dg = reader.ReadBlock(hd.Link(0));
            Assert.Equal(2, dg.Data[0]); // 2-byte record IDs

            // Every channel group: its name, channel names and record count.
            var groups = new Dictionary<ulong, (string Name, List<string> Channels, ulong Count, int Size)>();
            for (long cgAt = dg.Link(1); cgAt != 0;)
            {
                Mf4LogReader.Block cg = reader.ReadBlock(cgAt);
                var channels = new List<string>();
                for (long cnAt = cg.Link(1); cnAt != 0;)
                {
                    Mf4LogReader.Block cn = reader.ReadBlock(cnAt);
                    channels.Add(reader.ReadText(cn.Link(2)));
                    cnAt = cn.Link(0);
                }

                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(cg.Data);
                ulong count = BinaryPrimitives.ReadUInt64LittleEndian(cg.Data.AsSpan(8));
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(cg.Data.AsSpan(24));
                groups[id] = (reader.ReadText(cg.Link(2)), channels, count, size);
                cgAt = cg.Link(0);
            }

            Assert.Equal(["EngineData", "MultiplexedInfo", "VehicleSpeed"], groups.Values.Select(g => g.Name).OrderBy(n => n, StringComparer.Ordinal));
            var engine = groups.Values.Single(g => g.Name == "EngineData");
            Assert.Equal(["t", "EngineSpeed", "CoolantTemp", "Throttle", "AliveCounter", "Checksum"], engine.Channels);
            Assert.Equal(2UL, engine.Count);

            // The records: ID, time, then one double per signal.
            byte[] data = reader.ReadDataChain(dg.Link(2));
            var times = new List<double>();
            var engineSpeeds = new List<double>();
            var voltage = new List<double>();
            for (int at = 0; at < data.Length;)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
                var g = groups[id];
                times.Add(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(at + 2)));
                if (g.Name == "EngineData") engineSpeeds.Add(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(at + 10)));
                if (g.Name == "MultiplexedInfo")
                {
                    int battery = g.Channels.IndexOf("BatteryVoltage") - 1;
                    int ambient = g.Channels.IndexOf("AmbientTemp") - 1;
                    voltage.Add(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(at + 10 + 8 * battery)));
                    Assert.True(double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(at + 10 + 8 * ambient)))); // another page
                }

                at += 2 + g.Size;
            }

            Assert.Equal([0.0, 0.01, 0.02, 0.03], times.Select(t => Math.Round(t, 6)));
            Assert.Equal([800, 900.25], engineSpeeds);
            Assert.Equal(12.6, Assert.Single(voltage), 6);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExportsALogFileReadAgainForTheSecondPass()
    {
        string log = Path.Combine(Path.GetTempPath(), $"ctb-export-{Guid.NewGuid():N}.asc");
        string csv = Path.ChangeExtension(log, ".csv");
        try
        {
            using (ILogWriter writer = LogFormats.CreateWriter(log, new LogWriterOptions(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), 0)))
            {
                foreach (CanFrame f in Sample()) writer.Write(f);
            }

            int opened = 0;
            IEnumerable<CanFrame> Read()
            {
                opened++;
                return LogFormats.ReadFrames(log);
            }

            SignalExportResult result = SignalExporter.Export(Read, Dbc.Value, csv, new SignalExportOptions { Format = SignalExportFormat.CsvWide });
            Assert.Equal(2, opened);
            Assert.Equal(4, result.Rows);
            Assert.Equal(5, File.ReadAllLines(csv).Length);
            Assert.Contains("EngineData.EngineSpeed [rpm]", File.ReadAllLines(csv)[0], StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(log);
            File.Delete(csv);
        }
    }

    [Fact]
    public void NothingKnownGivesAHeaderOnly()
    {
        string[] lines = ExportCsv([CanFrame.Classic(0x7FF, new byte[] { 1 })], new SignalExportOptions());
        Assert.Equal(["Time [s]"], lines);
    }

    [Fact]
    public void ColumnNamesAreInvariant()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            string[] lines = ExportCsv(Sample(), new SignalExportOptions());
            Assert.Contains("900.25", lines[3], StringComparison.Ordinal);
            Assert.StartsWith("0.020000,", lines[3], StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
