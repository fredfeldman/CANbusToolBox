using System.Text;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.Tests;

public class DbcParserTests
{
    internal static string SamplePath()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string candidate = Path.Combine(d.FullName, "samples", "demo.dbc");
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("samples/demo.dbc not found above the test folder");
    }

    private static readonly Lazy<DbcDatabase> Demo = new(() => DbcParser.Load(SamplePath()));

    [Fact]
    public void ReadsTheSampleWithoutWarnings()
    {
        DbcDatabase db = Demo.Value;
        Assert.Empty(db.Warnings);
        Assert.Equal("CANbus Tool Box demo 1.0", db.Version);
        Assert.Equal(["DemoEcu", "Dashboard"], db.Nodes.Select(n => n.Name));
        Assert.Equal(6, db.Messages.Count);
        Assert.Equal("The pretend ECU of the demo device.", db.Nodes[0].Comment);

        DbcMessage engine = db.FindByName("EngineData")!;
        Assert.Equal(0xC0u, engine.Id);
        Assert.False(engine.IsExtended);
        Assert.Equal(8, engine.Size);
        Assert.Equal("DemoEcu", engine.Transmitter);
        Assert.Equal(10, engine.CycleTimeMs);
        Assert.Equal("Engine values, every 10 ms.", engine.Comment);

        DbcSignal coolant = engine.FindSignal("CoolantTemp")!;
        Assert.Equal(16, coolant.StartBit);
        Assert.Equal(8, coolant.Length);
        Assert.Equal(-40, coolant.Offset);
        Assert.Equal(215, coolant.Maximum);
        Assert.Equal("degC", coolant.Unit);
        Assert.Equal(["Dashboard"], coolant.Receivers);
        Assert.Equal(130ul, coolant.InitialRaw);
        Assert.Equal("Sum of bytes 0-6, inverted.", engine.FindSignal("Checksum")!.Comment);
    }

    [Fact]
    public void AttributesResolveEnumsAndDefaults()
    {
        DbcDatabase db = Demo.Value;
        Assert.Equal("CAN FD", db.TextAttribute("BusType"));
        DbcMessage fd = db.FindByName("FdSensors")!;
        Assert.Equal("StandardCAN_FD", fd.TextAttribute("VFrameFormat"));
        Assert.True(fd.IsFd);
        Assert.True(fd.BitRateSwitch);
        Assert.Equal("StandardCAN", db.FindByName("Status")!.TextAttribute("VFrameFormat"));
        Assert.Equal(DbcAttributeType.Enum, db.AttributeDefinitions.Single(d => d.Name == "VFrameFormat").Type);
    }

    [Fact]
    public void FindsJ1939MessagesByPgnWhateverTheSourceAndPriority()
    {
        DbcDatabase db = Demo.Value;
        DbcMessage ccvs = db.FindByName("CCVS")!;
        Assert.True(ccvs.IsJ1939);
        Assert.Equal(65265u, ccvs.Pgn);
        Assert.Same(ccvs, db.Find(0x18FEF1FE, extended: true));
        Assert.Same(ccvs, db.Find(0x18FEF100, extended: true));
        Assert.Same(ccvs, db.Find(0x0CFEF117, extended: true));
        Assert.Null(db.Find(0x18FEF200, extended: true));
        Assert.Null(db.Find(0x0C0, extended: true));
        Assert.Null(db.Find(CanFrame.ErrorFrame()));
    }

    [Fact]
    public void OddFilesGiveWarningsNotExceptions()
    {
        const string text = """
            VERSION ""
            BU_: A B
            BO_ 100 Good: 8 A
             SG_ One : 0|8@1+ (1,0) [0|255] "" B
             SG_ Broken : 8|x@1+ (1,0) [0|255] "" B
             SG_ Two : 16|8@1+ (1,0) [0|255] "" B
            SOMETHING_NEW_ 1 2 3 ;
            BO_ 3221225472 VECTOR__INDEPENDENT_SIG_MSG: 0 Vector__XXX
             SG_ Loose : 0|8@1+ (1,0) [0|0] "" Vector__XXX
            BO_ 100 Again: 8 A
            CM_ SG_ 999 Nobody "comment for a message that is not there";
            VAL_ 100 One 1 "one" 2 "two" ;
            """;
        DbcDatabase db = DbcParser.Parse(text);
        DbcMessage good = Assert.Single(db.Messages);
        Assert.Equal(["One", "Two"], good.Signals.Select(s => s.Name));
        Assert.Equal("two", good.FindSignal("One")!.Describe(2));
        Assert.Equal(2, db.Warnings.Count); // the broken signal and the repeated ID
    }

    [Fact]
    public void ReadsWindows1252Files()
    {
        byte[] bytes = Encoding.Latin1.GetBytes("BO_ 1 M: 1 X\n SG_ T : 0|8@1+ (1,0) [0|255] \"°C\" X\n");
        string text = DbcParser.ReadText(bytes);
        Assert.Equal("°C", DbcParser.Parse(text).Messages[0].Signals[0].Unit);
    }

    [Fact]
    public void ReadsFloatSignals()
    {
        const string text = """
            BO_ 1 F: 8 X
             SG_ Single : 0|32@1- (1,0) [0|0] "" X
             SG_ Scaled : 32|32@1- (2,1) [0|0] "" X
            SIG_VALTYPE_ 1 Single : 1;
            SIG_VALTYPE_ 1 Scaled : 1;
            """;
        DbcMessage m = DbcParser.Parse(text).Messages[0];
        byte[] data = new byte[8];
        BitConverter.TryWriteBytes(data.AsSpan(0, 4), 3.5f);
        BitConverter.TryWriteBytes(data.AsSpan(4, 4), 0.25f);
        List<DecodedSignal> d = m.Decode(data);
        Assert.Equal(SignalValueType.Float32, d[0].Signal.ValueType);
        Assert.Equal(3.5, d[0].Value);
        Assert.Equal(1.5, d[1].Value);
        Assert.Equal(data, m.Encode(new Dictionary<string, double> { ["Single"] = 3.5, ["Scaled"] = 1.5 }));
    }
}

public class SignalCodingTests
{
    private static DbcSignal Signal(int start, int length, SignalByteOrder order, bool signed = false) =>
        new() { Name = "S", StartBit = start, Length = length, ByteOrder = order, IsSigned = signed };

    [Fact]
    public void IntelSignalsCrossBytesLowFirst()
    {
        Assert.True(Signal(4, 12, SignalByteOrder.LittleEndian).TryGetRaw([0x30, 0x12], out ulong raw));
        Assert.Equal(0x123ul, raw);
    }

    [Fact]
    public void MotorolaSignalsCountFromTheHighBit()
    {
        // 7|12@0: all of byte 0, then the high nibble of byte 1.
        Assert.True(Signal(7, 12, SignalByteOrder.BigEndian).TryGetRaw([0x12, 0x34], out ulong raw));
        Assert.Equal(0x123ul, raw);

        // 23|16@0: a big-endian word in bytes 2–3.
        Assert.True(Signal(23, 16, SignalByteOrder.BigEndian).TryGetRaw([0, 0, 0xAB, 0xCD], out raw));
        Assert.Equal(0xABCDul, raw);

        // 3|4@0 stays inside byte 0.
        Assert.True(Signal(3, 4, SignalByteOrder.BigEndian).TryGetRaw([0x0A], out raw));
        Assert.Equal(0xAul, raw);
    }

    [Fact]
    public void SignalsThatDoNotFitAreRefused()
    {
        Assert.False(Signal(0, 16, SignalByteOrder.LittleEndian).TryGetRaw([1], out _));
        Assert.False(Signal(7, 16, SignalByteOrder.BigEndian).TryGetRaw([1], out _));
        Assert.False(Signal(7, 16, SignalByteOrder.BigEndian).TrySetRaw(new byte[1], 5));
    }

    [Fact]
    public void SignedValuesAreSignExtended()
    {
        DbcSignal s = Signal(0, 12, SignalByteOrder.LittleEndian, signed: true);
        Assert.True(s.TryGetRaw([0xFF, 0x0F], out ulong raw));
        Assert.Equal(-1, s.RawAsInteger(raw));
        Assert.Equal(-1, s.ToPhysical(raw));
        Assert.Equal(0xFFFul, s.ToRaw(-1));
        Assert.Equal(0x800ul, s.ToRaw(-99999)); // clamped to the most negative value
        Assert.Equal(0x7FFul, s.ToRaw(99999));
    }

    [Fact]
    public void EncodingRoundTripsAndLeavesOtherBitsAlone()
    {
        var rng = new Random(7);
        foreach (SignalByteOrder order in new[] { SignalByteOrder.LittleEndian, SignalByteOrder.BigEndian })
        {
            for (int n = 0; n < 500; n++)
            {
                int length = rng.Next(1, 65);
                int start = rng.Next(0, 64);
                DbcSignal s = Signal(start, length, order);
                if (!s.Fits(8)) continue;
                byte[] data = new byte[8];
                rng.NextBytes(data);
                byte[] before = (byte[])data.Clone();
                ulong value = (ulong)rng.NextInt64() & (length == 64 ? ulong.MaxValue : (1UL << length) - 1);

                Assert.True(s.TrySetRaw(data, value));
                Assert.True(s.TryGetRaw(data, out ulong back));
                Assert.Equal(value, back);

                // Put the old bits back through the signal: the payload must be exactly what it was.
                Assert.True(s.TryGetRaw(before, out ulong old));
                s.TrySetRaw(data, old);
                Assert.Equal(before, data);
            }
        }
    }

    [Fact]
    public void PhysicalValuesRoundToTheFactor()
    {
        var s = new DbcSignal { Name = "Speed", StartBit = 0, Length = 16, Factor = 0.01, Unit = "km/h" };
        Assert.Equal(6150ul, s.ToRaw(61.5));
        Assert.Equal("61.5", s.FormatValue(s.ToPhysical(6150)));
        Assert.Equal(0ul, s.ToRaw(-5)); // unsigned: clamped at zero
        Assert.Equal(2, s.Decimals);
        Assert.Equal(0, new DbcSignal { Name = "X", Length = 8, Factor = 1 }.Decimals);
        Assert.Equal(8, new DbcSignal { Name = "X", Length = 8, Factor = 0.00390625 }.Decimals);
    }
}

public class MultiplexingTests
{
    [Fact]
    public void SimpleMultiplexingShowsOnlyTheSelectedPage()
    {
        DbcMessage m = DbcParser.Load(DbcParserTests.SamplePath()).FindByName("MultiplexedInfo")!;
        byte[] page1 = [1, 61, 0, 0, 0, 0, 0, 0];
        List<DecodedSignal> d = m.Decode(page1);
        Assert.Equal(["Page", "AmbientTemp"], d.Select(x => x.Signal.Name));
        Assert.Equal("1 (Ambient)", d[0].Text);
        Assert.Equal("21 degC", d[1].Text);

        byte[] page2 = m.Encode(new Dictionary<string, double> { ["Page"] = 2, ["Odometer"] = 123_456, ["AmbientTemp"] = 99 });
        Assert.Equal([2, 0x40, 0xE2, 0x01, 0, 0, 0, 0], page2); // AmbientTemp is not on page 2, so it is not written
    }

    [Fact]
    public void ExtendedMultiplexingFollowsNestedSwitchesAndRanges()
    {
        const string text = """
            BO_ 100 Ext: 8 X
             SG_ Mode M : 0|4@1+ (1,0) [0|15] "" X
             SG_ Sub m1M : 4|4@1+ (1,0) [0|15] "" X
             SG_ InSub m2 : 8|8@1+ (1,0) [0|255] "" X
             SG_ Ranged m0 : 16|8@1+ (1,0) [0|255] "" X
            SG_MUL_VAL_ 100 Sub Mode 1-1;
            SG_MUL_VAL_ 100 InSub Sub 2-3, 7-7;
            SG_MUL_VAL_ 100 Ranged Mode 4-6;
            """;
        DbcDatabase db = DbcParser.Parse(text);
        Assert.Empty(db.Warnings);
        DbcMessage m = db.Messages[0];
        Assert.Equal([(2L, 3L), (7L, 7L)], m.FindSignal("InSub")!.MultiplexRanges);

        string Names(params byte[] data) => string.Join(",", m.Decode(data).Select(x => x.Signal.Name));
        Assert.Equal("Mode,Sub,InSub", Names(0x31, 0xAA, 0, 0, 0, 0, 0, 0));   // Mode 1, Sub 3
        Assert.Equal("Mode,Sub,InSub", Names(0x71, 0xAA, 0, 0, 0, 0, 0, 0));   // Sub 7
        Assert.Equal("Mode,Sub", Names(0x41, 0xAA, 0, 0, 0, 0, 0, 0));         // Sub 4: not selected
        Assert.Equal("Mode", Names(0x32, 0xAA, 0, 0, 0, 0, 0, 0));             // Mode 2: no Sub, so no InSub either
        Assert.Equal("Mode,Ranged", Names(0x05, 0, 0x10, 0, 0, 0, 0, 0));      // Mode 5 is in 4–6

        byte[] built = m.Encode(new Dictionary<string, double> { ["Mode"] = 1, ["Sub"] = 2, ["InSub"] = 0x55 });
        Assert.Equal(0x21, built[0]);
        Assert.Equal(0x55, built[1]);
    }
}

public class DbcFrameTests
{
    [Fact]
    public void EncodeStartsFromTheStartValuesAndBuildsTheRightKindOfFrame()
    {
        DbcDatabase db = DbcParser.Load(DbcParserTests.SamplePath());
        DbcMessage engine = db.FindByName("EngineData")!;
        byte[] data = engine.Encode(new Dictionary<string, double> { ["EngineSpeed"] = 1500 });
        Assert.Equal(1500 * 4, data[0] | (data[1] << 8));
        Assert.Equal(130, data[2]); // CoolantTemp start value: raw 130 = 90 °C
        CanFrame frame = engine.ToFrame(data);
        Assert.Equal(FrameFormat.Classic, frame.Format);
        Assert.Equal(0xC0u, frame.Id);

        DbcMessage fd = db.FindByName("FdSensors")!;
        CanFrame fdFrame = fd.ToFrame(fd.Encode(new Dictionary<string, double> { ["Sensor3"] = -0.5 }));
        Assert.Equal(FrameFormat.Fd, fdFrame.Format);
        Assert.Equal(64, fdFrame.Length);
        Assert.True(fdFrame.BitRateSwitch);
        Assert.Equal(-0.5, fd.Decode(fdFrame.Data.Span).Single(s => s.Signal.Name == "Sensor3").Value);

        DbcMessage ccvs = db.FindByName("CCVS")!;
        CanFrame j1939 = ccvs.ToFrame(ccvs.Encode());
        Assert.True(j1939.IsExtended);
        Assert.Equal(0x18FEF1FEu, j1939.Id);
    }

    [Fact]
    public void J1939IdParts()
    {
        Assert.Equal(65265u, J1939Id.Pgn(0x18FEF100));
        Assert.Equal(0xEA00u, J1939Id.Pgn(0x18EA00F9)); // PDU1: the destination is not part of the PGN
        Assert.Equal((byte)0x00, J1939Id.DestinationAddress(0x18EA00F9));
        Assert.Null(J1939Id.DestinationAddress(0x18FEF100));
        Assert.Equal(6, J1939Id.Priority(0x18FEF100));
        Assert.Equal((byte)0xF9, J1939Id.SourceAddress(0x18EA00F9));
        Assert.Equal(0x18FEF100u, J1939Id.Build(65265, 0x00));
        Assert.Equal(0x18EA00F9u, J1939Id.Build(0xEA00, 0xF9, destination: 0x00));
    }
}

public class SignalHistoryTests
{
    private static (SignalHistory History, DbcSet Set, DbcMessage Engine) Make(int capacity = 50_000)
    {
        var set = new DbcSet();
        set.Add(DbcParser.Load(DbcParserTests.SamplePath()));
        return (new SignalHistory(set, capacity), set, set.Databases[0].FindByName("EngineData")!);
    }

    private static CanFrame Engine(DbcMessage m, double rpm, long timeNs) =>
        m.ToFrame(m.Encode(new Dictionary<string, double> { ["EngineSpeed"] = rpm })) with { TimestampNs = timeNs };

    [Fact]
    public void KeepsEverySignalOfKnownFramesInTimeOrder()
    {
        (SignalHistory history, _, DbcMessage engine) = Make();
        for (int i = 0; i < 10; i++) history.OnFrame(Engine(engine, 1000 + i, i * 10_000_000L));
        history.OnFrame(CanFrame.Classic(0x7FF, new byte[] { 1 })); // unknown: ignored
        history.OnFrame(Engine(engine, 9999, 5)); // older than the last sample: dropped

        SignalSeries rpm = history.Get(engine.FindSignal("EngineSpeed")!)!;
        Assert.Equal(10, rpm.Count);
        Assert.Equal((90_000_000L, 1009.0), rpm.Last);
        Assert.Equal(5, history.All().Count); // every signal of EngineData

        var points = new List<(long, double)>();
        rpm.CopyRange(25_000_000, 50_000_000, points);
        Assert.Equal([(20_000_000L, 1002.0), (30_000_000L, 1003.0), (40_000_000L, 1004.0), (50_000_000L, 1005.0)], points); // with the sample before the range
    }

    [Fact]
    public void DropsTheOldestOnceFullAndClearKeepsTheSeries()
    {
        (SignalHistory history, _, DbcMessage engine) = Make(capacity: 100);
        for (int i = 0; i < 250; i++) history.OnFrame(Engine(engine, i, i));
        SignalSeries rpm = history.Get(engine.FindSignal("EngineSpeed")!)!;
        Assert.Equal(100, rpm.Count);
        Assert.Equal(150L, rpm.First!.Value.TimeNs);

        history.Clear();
        Assert.Same(rpm, history.Get(engine.FindSignal("EngineSpeed")!));
        Assert.Equal(0, rpm.Count);
        history.Forget();
        Assert.Empty(history.All());
    }

    [Fact]
    public void DbcSetLooksInEachFileInOrder()
    {
        var set = new DbcSet();
        DbcDatabase first = DbcParser.Parse("BO_ 100 A: 1 X\n SG_ S : 0|8@1+ (1,0) [0|0] \"\" X\n", "a.dbc");
        DbcDatabase second = DbcParser.Parse("BO_ 100 B: 1 X\n SG_ S : 0|8@1+ (1,0) [0|0] \"\" X\nBO_ 200 C: 1 X\n", "b.dbc");
        int changes = 0;
        set.Changed += (_, _) => changes++;
        set.Add(first);
        set.Add(second);
        Assert.Equal("A", set.Find(100, false)!.Name);
        Assert.Equal("C", set.Find(200, false)!.Name);
        DbcDatabase edited = DbcParser.Parse("BO_ 100 A2: 1 X\n", "a.dbc");
        set.Replace(first, edited);
        Assert.Equal("A2", set.Find(100, false)!.Name);
        set.Clear();
        Assert.Null(set.Find(100, false));
        Assert.Equal(4, changes);
    }
}
