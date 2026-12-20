using System.Text;
using CanToolBox.App.DbcEditor;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.Tests;

/// <summary>Writing DBC files: everything the parser reads comes back the same.</summary>
public class DbcWriterTests
{
    /// <summary>A file using most of what DBC offers.</summary>
    internal const string Rich = """
        VERSION "rich 1.0"

        NS_ :
        	CM_
        	BA_DEF_

        BS_:

        BU_: Engine Body Gateway
        VAL_TABLE_ OnOff 1 "On" 0 "Off" ;

        BO_ 256 Mixed: 8 Engine
         SG_ Mode M : 0|4@1+ (1,0) [0|15] "" Body
         SG_ Speed m0 : 8|16@1+ (0.01,0) [0|655.35] "km/h" Body,Gateway
         SG_ Temp m1 : 8|8@1- (0.5,-40) [-104|23.5] "°C" Body
         SG_ Sub m2M : 16|4@1+ (1,0) [0|15] "" Body
         SG_ Deep : 24|8@1+ (1,0) [0|255] "" Body
         SG_ Ratio : 32|32@1- (1,0) [-1E+30|1E+30] "" Body

        BO_ 2364540158 Pgn: 8 Gateway
         SG_ Moto : 7|12@0+ (0.1,0) [0|409.5] "V" Engine
         SG_ Precise : 0|64@1- (1E-06,0) [0|0] "" Engine

        BO_ 1536 Long: 64 Body
         SG_ Tail : 504|8@1+ (1,0) [0|255] "" Engine

        BO_TX_BU_ 256 : Engine,Gateway;
        CM_ "A test file with \"quotes\" and C:\\path";
        CM_ BU_ Engine "The engine controller";
        CM_ BO_ 256 "Multiplexed message";
        CM_ SG_ 256 Speed "Vehicle speed
        over two lines";
        BA_DEF_ BO_  "GenMsgCycleTime" INT 0 65535;
        BA_DEF_ BO_  "VFrameFormat" ENUM  "StandardCAN","ExtendedCAN","J1939PG","StandardCAN_FD","ExtendedCAN_FD";
        BA_DEF_ SG_  "GenSigStartValue" FLOAT 0 1000;
        BA_DEF_  "BusType" STRING ;
        BA_DEF_ BU_  "NodeLayer" HEX 0 255;
        BA_DEF_DEF_  "GenMsgCycleTime" 0;
        BA_DEF_DEF_  "VFrameFormat" "StandardCAN";
        BA_DEF_DEF_  "GenSigStartValue" 0;
        BA_DEF_DEF_  "BusType" "CAN";
        BA_DEF_DEF_  "NodeLayer" 0;
        BA_ "BusType" "CAN FD";
        BA_ "NodeLayer" BU_ Engine 3;
        BA_ "GenMsgCycleTime" BO_ 256 100;
        BA_ "VFrameFormat" BO_ 2364540158 2;
        BA_ "VFrameFormat" BO_ 1536 3;
        BA_ "GenSigStartValue" SG_ 256 Deep 7;
        VAL_ 256 Mode 0 "Speed" 1 "Temp" 2 "Sub" ;
        VAL_ 256 Deep 255 "Invalid" ;
        SIG_VALTYPE_ 256 Ratio : 1;
        SIG_VALTYPE_ 2364540158 Precise : 2;
        SG_MUL_VAL_ 256 Deep Sub 3-5, 9-9;
        SG_MUL_VAL_ 256 Sub Mode 2-2;
        """;

    [Fact]
    public void TheDemoFileReadsBackTheSame()
    {
        DbcDatabase original = DbcParser.Load(DbcParserTests.SamplePath());
        DbcDatabase again = DbcParser.Parse(DbcWriter.ToText(original));
        AssertSame(original, again);
    }

    [Fact]
    public void ARichFileReadsBackTheSame()
    {
        DbcDatabase original = DbcParser.Parse(Rich);
        Assert.Empty(original.Warnings);
        DbcDatabase again = DbcParser.Parse(DbcWriter.ToText(original));
        Assert.Empty(again.Warnings);
        AssertSame(original, again);

        // Spot checks on what the comparison relies on.
        DbcMessage mixed = again.FindByName("Mixed")!;
        Assert.Equal(["Engine", "Gateway"], mixed.Senders);
        Assert.Equal(100, mixed.CycleTimeMs);
        Assert.Equal("Vehicle speed\nover two lines", mixed.FindSignal("Speed")!.Comment);
        Assert.Equal("A test file with \"quotes\" and C:\\path", again.Comment);
        Assert.Equal(SignalValueType.Float32, mixed.FindSignal("Ratio")!.ValueType);
        Assert.Same(mixed.FindSignal("Sub"), mixed.FindSignal("Deep")!.MultiplexorSignal);
        Assert.Equal([(3L, 5L), (9L, 9L)], mixed.FindSignal("Deep")!.MultiplexRanges);
        Assert.Equal(7UL, mixed.FindSignal("Deep")!.InitialRaw);
        Assert.True(again.FindByName("Pgn")!.IsJ1939);
        Assert.True(again.FindByName("Long")!.IsFd);
        Assert.Equal(3.0, again.Nodes[0].NumberAttribute("NodeLayer"));
        Assert.Equal("CAN FD", again.TextAttribute("BusType"));
    }

    [Fact]
    public void WritingIsStable()
    {
        string once = DbcWriter.ToText(DbcParser.Parse(Rich));
        string twice = DbcWriter.ToText(DbcParser.Parse(once));
        Assert.Equal(once, twice);
    }

    [Fact]
    public void DecodesTheSameAfterWriting()
    {
        DbcDatabase original = DbcParser.Parse(Rich);
        DbcDatabase again = DbcParser.Parse(DbcWriter.ToText(original));
        var random = new Random(7);
        foreach (DbcMessage m in original.Messages)
        {
            for (int i = 0; i < 50; i++)
            {
                byte[] data = new byte[m.Size];
                random.NextBytes(data);
                var a = m.Decode(data).Select(d => (d.Signal.Name, d.Raw)).ToList();
                var b = again.FindByName(m.Name)!.Decode(data).Select(d => (d.Signal.Name, d.Raw)).ToList();
                Assert.Equal(a, b);
            }
        }
    }

    [Fact]
    public void WritesLatin1UnlessACharacterNeedsUtf8()
    {
        DbcDatabase latin = DbcParser.Parse(Rich); // "°C" fits Latin-1
        byte[] bytes = DbcWriter.ToBytes(latin);
        Assert.Contains((byte)0xB0, bytes);
        Assert.Equal("°C", DbcParser.Parse(DbcParser.ReadText(bytes)).FindByName("Mixed")!.FindSignal("Temp")!.Unit);

        DbcDatabase euro = DbcParser.Parse(Rich.Replace("\"km/h\"", "\"€/km\"", StringComparison.Ordinal));
        byte[] utf8 = DbcWriter.ToBytes(euro);
        Assert.Equal("€/km", DbcParser.Parse(DbcParser.ReadText(utf8)).FindByName("Mixed")!.FindSignal("Speed")!.Unit);
    }

    [Fact]
    public void AnLdfCannotBeWrittenAsADbc()
    {
        DbcDatabase ldf = LdfParser.Load(LdfTests.SamplePath());
        Assert.Throws<NotSupportedException>(() => DbcWriter.ToText(ldf));
    }

    internal static void AssertSame(DbcDatabase a, DbcDatabase b)
    {
        Assert.Equal(a.Version, b.Version);
        Assert.Equal(a.Comment, b.Comment);
        Assert.Equal(a.Nodes.Select(n => (n.Name, n.Comment)), b.Nodes.Select(n => (n.Name, n.Comment)));
        Assert.Equal(a.ValueTables.Keys.Order(), b.ValueTables.Keys.Order());
        Assert.Equal(Attributes(a), Attributes(b));
        Assert.Equal(a.AttributeDefinitions.Select(d => (d.Name, d.ObjectType, d.Type, d.Minimum, d.Maximum, string.Join(",", d.EnumValues), d.Default)),
            b.AttributeDefinitions.Select(d => (d.Name, d.ObjectType, d.Type, d.Minimum, d.Maximum, string.Join(",", d.EnumValues), d.Default)));
        Assert.Equal(a.Messages.Count, b.Messages.Count);
        for (int i = 0; i < a.Messages.Count; i++)
        {
            DbcMessage x = a.Messages[i];
            DbcMessage y = b.Messages[i];
            Assert.Equal((x.Id, x.IsExtended, x.Name, x.Size, x.Transmitter, x.Comment, x.IsFd, x.IsJ1939, x.BitRateSwitch, x.CycleTimeMs),
                (y.Id, y.IsExtended, y.Name, y.Size, y.Transmitter, y.Comment, y.IsFd, y.IsJ1939, y.BitRateSwitch, y.CycleTimeMs));
            Assert.Equal(x.Senders, y.Senders);
            Assert.Equal(Attributes(x), Attributes(y));
            Assert.Equal(x.Signals.Count, y.Signals.Count);
            for (int j = 0; j < x.Signals.Count; j++)
            {
                DbcSignal s = x.Signals[j];
                DbcSignal t = y.Signals[j];
                Assert.Equal(
                    (s.Name, s.StartBit, s.Length, s.ByteOrder, s.IsSigned, s.Factor, s.Offset, s.Minimum, s.Maximum, s.Unit, s.ValueType, s.Comment, s.InitialRaw),
                    (t.Name, t.StartBit, t.Length, t.ByteOrder, t.IsSigned, t.Factor, t.Offset, t.Minimum, t.Maximum, t.Unit, t.ValueType, t.Comment, t.InitialRaw));
                Assert.Equal((s.IsMultiplexor, s.MultiplexValue, s.MultiplexorSignal?.Name), (t.IsMultiplexor, t.MultiplexValue, t.MultiplexorSignal?.Name));
                Assert.Equal(s.MultiplexRanges, t.MultiplexRanges);
                Assert.Equal(s.Receivers, t.Receivers);
                Assert.Equal(s.ValueDescriptions.OrderBy(kv => kv.Key), t.ValueDescriptions.OrderBy(kv => kv.Key));
                Assert.Equal(Attributes(s), Attributes(t));
            }
        }
    }

    private static List<string> Attributes(DbcObject o) =>
        o.Attributes.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture)}").ToList();
}

/// <summary>Editing DBC databases: each edit gives a new database and leaves the old one alone.</summary>
public class DbcEditTests
{
    private static DbcDatabase Demo() => DbcParser.Load(DbcParserTests.SamplePath());

    [Fact]
    public void BuildsAFileFromNothing()
    {
        DbcDatabase db = DbcEdit.Empty("new.dbc");
        db = DbcEdit.PutMessage(db, null, new MessageSpec(0x123, false, "Doors", 4) { CycleTimeMs = 50, Transmitter = "Body" });
        DbcMessage doors = db.FindByName("Doors")!;
        db = DbcEdit.PutSignal(db, doors, null, new SignalSpec("Driver", 0, 1) { Maximum = 1, ValueDescriptions = new Dictionary<long, string> { [0] = "Closed", [1] = "Open" } });
        db = DbcEdit.PutSignal(db, db.FindByName("Doors")!, null, new SignalSpec("Speed", 15, 12) { ByteOrder = SignalByteOrder.BigEndian, Factor = 0.5, Maximum = 2047.5, Unit = "km/h" });

        DbcMessage m = db.FindByName("Doors")!;
        Assert.Equal("new.dbc", db.FileName);
        Assert.Equal(50, m.CycleTimeMs);
        Assert.Equal("Body", m.Transmitter);
        var decoded = m.Decode([0x01, 0x12, 0x30, 0x00]).ToDictionary(d => d.Signal.Name);
        Assert.Equal("Open", decoded["Driver"].Description);
        Assert.Equal(0x123 * 0.5, decoded["Speed"].Value);
        Assert.Same(m, db.Find(0x123, false));

        // And it survives a save.
        string path = Path.Combine(Path.GetTempPath(), $"ctb-edit-{Guid.NewGuid():N}.dbc");
        try
        {
            DbcWriter.Save(db, path);
            DbcWriterTests.AssertSame(db, DbcParser.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LeavesTheOriginalAlone()
    {
        DbcDatabase db = Demo();
        DbcMessage engine = db.FindByName("EngineData")!;
        DbcDatabase edited = DbcEdit.RemoveSignal(db, engine, engine.FindSignal("Checksum")!);
        Assert.NotNull(engine.FindSignal("Checksum"));
        Assert.Null(edited.FindByName("EngineData")!.FindSignal("Checksum"));
        Assert.Equal(db.Messages.Count, edited.Messages.Count);
    }

    [Fact]
    public void ReplacingASignalKeepsItsPlaceReceiversAndAttributes()
    {
        DbcDatabase db = DbcParser.Parse(DbcWriterTests.Rich);
        DbcMessage mixed = db.FindByName("Mixed")!;
        DbcSignal deep = mixed.FindSignal("Deep")!;
        SignalSpec spec = SignalSpec.From(deep) with { Name = "Deeper", Factor = 2 };
        DbcDatabase edited = DbcEdit.PutSignal(db, mixed, deep, spec);
        DbcMessage m = edited.FindByName("Mixed")!;
        Assert.Equal(["Mode", "Speed", "Temp", "Sub", "Deeper", "Ratio"], m.Signals.Select(s => s.Name));
        DbcSignal deeper = m.FindSignal("Deeper")!;
        Assert.Equal(2, deeper.Factor);
        Assert.Equal(["Body"], deeper.Receivers);
        Assert.Equal(7UL, deeper.InitialRaw);
        Assert.Equal("Sub", deeper.MultiplexorSignal!.Name); // extended multiplexing kept
        Assert.Equal([(3L, 5L), (9L, 9L)], deeper.MultiplexRanges);
    }

    [Fact]
    public void RenamingAMultiplexorTakesItsSignalsAlong()
    {
        DbcDatabase db = Demo();
        DbcMessage info = db.FindByName("MultiplexedInfo")!;
        DbcSignal page = info.FindSignal("Page")!;
        DbcDatabase edited = DbcEdit.PutSignal(db, info, page, SignalSpec.From(page) with { Name = "PageNo" });
        DbcMessage m = edited.FindByName("MultiplexedInfo")!;
        Assert.All(m.Signals.Where(s => s.MultiplexValue is not null), s => Assert.Equal("PageNo", s.MultiplexorSignal!.Name));
        Assert.Equal("Odometer", m.Decode([0x02, 0x10, 0x00, 0x00, 0, 0, 0, 0]).Single(d => d.Signal.Name != "PageNo").Signal.Name);
    }

    [Fact]
    public void ChangingAMessageKeepsItsSignals()
    {
        DbcDatabase db = Demo();
        DbcMessage status = db.FindByName("Status")!;
        DbcDatabase edited = DbcEdit.PutMessage(db, status, MessageSpec.From(status) with { Id = 0x3E9, Name = "State", Size = 8, CycleTimeMs = 1000 });
        Assert.Null(edited.FindByName("Status"));
        DbcMessage state = edited.FindByName("State")!;
        Assert.Equal(0x3E9u, state.Id);
        Assert.Equal(["State", "Counter", "Uptime"], state.Signals.Select(s => s.Name));
        Assert.Equal(1000, state.CycleTimeMs);
        Assert.Same(state, edited.Find(0x3E9, false));
        Assert.Null(edited.Find(0x3E8, false));
    }

    [Fact]
    public void RemovesAMessage()
    {
        DbcDatabase db = Demo();
        DbcDatabase edited = DbcEdit.RemoveMessage(db, db.FindByName("VehicleSpeed")!);
        Assert.Null(edited.FindByName("VehicleSpeed"));
        Assert.Null(edited.Find(0x1A0, false));
        Assert.Equal(db.Messages.Count - 1, edited.Messages.Count);
    }

    [Theory]
    [InlineData("1abc", 0, 8, "not a valid name")]
    [InlineData("Throttle", 0, 8, "already has a signal")]
    [InlineData("Wide", 60, 8, "do not fit")]
    [InlineData("Wide", 0, 65, "1 to 64")]
    public void RefusesBadSignals(string name, int start, int length, string reason)
    {
        DbcDatabase db = Demo();
        DbcMessage engine = db.FindByName("EngineData")!;
        var spec = new SignalSpec(name, start, length);
        Assert.Contains(reason, DbcEdit.Check(engine, null, spec), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => DbcEdit.PutSignal(db, engine, null, spec));
    }

    [Fact]
    public void RefusesBadMultiplexingAndFloats()
    {
        DbcDatabase db = Demo();
        DbcMessage engine = db.FindByName("EngineData")!;
        Assert.Contains("no multiplexor", DbcEdit.Check(engine, null, new SignalSpec("X", 32, 8) { Multiplexing = MultiplexRole.Multiplexed }), StringComparison.Ordinal);
        Assert.Contains("32 bits long", DbcEdit.Check(engine, null, new SignalSpec("X", 32, 16) { ValueType = SignalValueType.Float32 }), StringComparison.Ordinal);
        DbcMessage info = db.FindByName("MultiplexedInfo")!;
        Assert.Contains("already has a multiplexor", DbcEdit.Check(info, null, new SignalSpec("X", 56, 8) { Multiplexing = MultiplexRole.Multiplexor }), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => DbcEdit.RemoveSignal(db, info, info.FindSignal("Page")!));
        Assert.Contains("switched by Page", DbcEdit.Check(info, info.FindSignal("Page"), SignalSpec.From(info.FindSignal("Page")!) with { Multiplexing = MultiplexRole.None }), StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesBadMessages()
    {
        DbcDatabase db = Demo();
        Assert.Contains("already has ID", DbcEdit.Check(db, null, new MessageSpec(0xC0, false, "Other", 8)), StringComparison.Ordinal);
        Assert.Contains("already a message", DbcEdit.Check(db, null, new MessageSpec(0x7F0, false, "EngineData", 8)), StringComparison.Ordinal);
        Assert.Contains("at most 7FF", DbcEdit.Check(db, null, new MessageSpec(0x800, false, "Big", 8)), StringComparison.Ordinal);
        DbcMessage engine = db.FindByName("EngineData")!;
        Assert.Contains("does not fit", DbcEdit.Check(db, engine, MessageSpec.From(engine) with { Size = 4 }), StringComparison.Ordinal);
        Assert.Null(DbcEdit.Check(db, engine, MessageSpec.From(engine)));
    }

    [Fact]
    public void ANewSignalOverBitsCoversThemAll()
    {
        SignalSpec spec = SignalSpec.ForBits("Lamp", 12, 15);
        Assert.Equal((12, 4, 15.0), (spec.StartBit, spec.Length, spec.Maximum));
    }

    [Fact]
    public void BitPositionsFollowTheByteOrder()
    {
        var intel = new DbcSignal { Name = "a", StartBit = 6, Length = 4 };
        Assert.Equal([6, 7, 8, 9], intel.BitPositions());
        var motorola = new DbcSignal { Name = "b", StartBit = 7, Length = 12, ByteOrder = SignalByteOrder.BigEndian };
        Assert.Equal([12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7], motorola.BitPositions());

        // The positions agree with what TrySetRaw writes.
        byte[] data = new byte[2];
        motorola.TrySetRaw(data, 0xFFF);
        var set = Enumerable.Range(0, 16).Where(b => ((data[b / 8] >> (b % 8)) & 1) != 0).ToHashSet();
        Assert.True(set.SetEquals(motorola.BitPositions()));
    }

    [Fact]
    public void ReadsValueDescriptionsFromTheForm()
    {
        Assert.True(DbcEditorViewModel.TryValueDescriptions("0=Off; 1 = On ;-1=Error", out var values));
        Assert.Equal("On", values[1]);
        Assert.Equal("Error", values[-1]);
        Assert.False(DbcEditorViewModel.TryValueDescriptions("Off", out _));
        Assert.True(DbcEditorViewModel.TryValueDescriptions("  ", out var none));
        Assert.Empty(none);
    }
}

/// <summary>The Bits tab's bookkeeping: change counts, notching, recent changes.</summary>
public class BitActivityTests
{
    private static CanFrame Frame(uint id, long ns, params byte[] data) => CanFrame.Classic(id, data) with { TimestampNs = ns };

    [Fact]
    public void CountsEveryBitThatChanges()
    {
        var bits = new BitActivity();
        bits.OnFrame(Frame(0x100, 1, 0x00, 0xF0));
        bits.OnFrame(Frame(0x100, 2, 0x01, 0xF0));
        bits.OnFrame(Frame(0x100, 3, 0x00, 0xF1));
        BitSnapshot s = bits.Snapshot().Single();
        Assert.Equal(3, s.Frames);
        Assert.Equal([0x00, 0xF1], s.Data);
        Assert.Equal(2, s.Toggles[0]);
        Assert.Equal(1, s.Toggles[8]);
        Assert.Equal(0, s.Toggles[12]);
        Assert.Equal(3, s.LastChangeNs[0]);
        Assert.Equal(3, s.LastChangeNs[8]);
        Assert.True(s.ByteChangedSince(1, 3));
        Assert.False(s.ByteChangedSince(1, 4));
    }

    [Fact]
    public void NotchHidesWhatChangedSoFar()
    {
        var bits = new BitActivity();
        bits.OnFrame(Frame(0x100, 1, 0x00, 0x00));
        bits.OnFrame(Frame(0x100, 2, 0x0F, 0x00)); // a counter in byte 0
        bits.Notch();
        BitSnapshot before = bits.Snapshot().Single();
        Assert.Equal(0, before.LastUnnotchedChangeNs);
        Assert.False(before.ByteChangedSince(0, 0));

        bits.OnFrame(Frame(0x100, 3, 0x00, 0x00)); // the counter again: still notched
        bits.OnFrame(Frame(0x100, 4, 0x00, 0x20)); // the button
        BitSnapshot after = bits.Snapshot().Single();
        Assert.Equal(4, after.LastUnnotchedChangeNs);
        Assert.False(after.ByteChangedSince(0, 3));
        Assert.True(after.ByteChangedSince(1, 4));
        Assert.True(after.Notched[0]);
        Assert.False(after.Notched[13]);

        bits.ClearNotch();
        Assert.DoesNotContain(true, bits.Snapshot().Single().Notched);
    }

    [Fact]
    public void KeepsIdsAndChannelsApartAndSkipsErrors()
    {
        var bits = new BitActivity();
        bits.OnFrame(Frame(0x100, 1, 1));
        bits.OnFrame(Frame(0x100, 1, 1) with { Channel = 2 });
        bits.OnFrame(CanFrame.Classic(0x100, new byte[] { 1 }, extended: true));
        bits.OnFrame(CanFrame.Lin(0x10, new byte[] { 1 }));
        bits.OnFrame(CanFrame.ErrorFrame());
        Assert.Equal(4, bits.Snapshot().Count);
        Assert.NotNull(bits.Snapshot(new FrameIdKey(2, 0x100, false, false)));
        Assert.Equal("LIN 10", bits.Snapshot().Single(s => s.Key.Lin).Key.IdText);
    }

    [Fact]
    public void ALengthChangeComparesOnlyTheBytesBothHave()
    {
        var bits = new BitActivity();
        bits.OnFrame(Frame(0x100, 1, 0xFF));
        bits.OnFrame(Frame(0x100, 2, 0xFF, 0xFF));
        bits.OnFrame(Frame(0x100, 3, 0xFF, 0x00));
        BitSnapshot s = bits.Snapshot().Single();
        Assert.Equal(16, s.Toggles.Length);
        Assert.Equal(0, s.Toggles.Take(8).Sum());
        Assert.Equal(8, s.Toggles.Skip(8).Sum());
    }

    [Fact]
    public void ResetCountsKeepsTheNotch()
    {
        var bits = new BitActivity();
        bits.OnFrame(Frame(0x100, 1, 0));
        bits.OnFrame(Frame(0x100, 2, 1));
        bits.Notch();
        bits.ResetCounts();
        BitSnapshot s = bits.Snapshot().Single();
        Assert.Equal(0, s.Toggles.Sum());
        Assert.True(s.Notched[0]);
    }
}

/// <summary>Comparing two recordings.</summary>
public class LogComparisonTests
{
    private static IEnumerable<CanFrame> Periodic(uint id, int count, long periodMs, Func<int, byte[]> data, int channel = 1) =>
        Enumerable.Range(0, count).Select(i => CanFrame.Classic(id, data(i)) with { TimestampNs = i * periodMs * 1_000_000, Channel = channel });

    [Fact]
    public void FindsTheBitsAnActionChanges()
    {
        // Both: a counter in byte 0. B: the button bit 1.5 goes on and off, and byte 2 holds 0x10 instead of 0x00.
        var a = Periodic(0x200, 20, 10, i => [(byte)i, 0x00, 0x00]).ToList();
        var b = Periodic(0x200, 20, 10, i => [(byte)i, (byte)(i % 4 == 0 ? 0x20 : 0x00), 0x10]).ToList();
        IdDifference d = LogComparison.Compare(a, b).Single();
        Assert.Equal(IdComparison.BitsDiffer, d.Result);
        Assert.Equal(BitComparison.ChangesInBoth, d.Bits[0]);
        Assert.Equal(BitComparison.ChangesOnlyInB, d.Bits[13]);
        Assert.Equal(BitComparison.ConstantDifferent, d.Bits[20]);
        Assert.Equal(BitComparison.ConstantSame, d.Bits[21]);
        Assert.Equal(2, d.DifferingBits);
        Assert.Equal("changes only in B: 1.5 · differs: 2.4 (A 0, B 1)", d.Describe());
        Assert.Equal(10, d.CycleA!.Value, 3);
    }

    [Fact]
    public void ListsIdsInOneOnly()
    {
        var a = Periodic(0x100, 5, 10, _ => [1]).Concat(Periodic(0x101, 5, 10, _ => [1])).ToList();
        var b = Periodic(0x100, 5, 10, _ => [1]).Concat(Periodic(0x102, 5, 10, _ => [1])).ToList();
        var result = LogComparison.Compare(a, b).ToDictionary(d => d.Key.Id, d => d.Result);
        Assert.Equal(IdComparison.Same, result[0x100]);
        Assert.Equal(IdComparison.OnlyInA, result[0x101]);
        Assert.Equal(IdComparison.OnlyInB, result[0x102]);
    }

    [Fact]
    public void NoticesTimingAndLength()
    {
        var a = Periodic(0x100, 10, 10, _ => [1, 2]).ToList();
        var faster = Periodic(0x100, 10, 5, _ => [1, 2]).ToList();
        var longer = Periodic(0x100, 10, 10, _ => [1, 2, 3]).ToList();
        Assert.Equal(IdComparison.TimingOrLengthDiffers, LogComparison.Compare(a, faster).Single().Result);
        IdDifference d = LogComparison.Compare(a, longer).Single();
        Assert.Equal(IdComparison.TimingOrLengthDiffers, d.Result);
        Assert.Equal(BitComparison.Absent, d.Bits[16]);
        Assert.Contains("length 2 vs 3", d.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void CanIgnoreTheChannel()
    {
        var a = Periodic(0x100, 5, 10, _ => [1], channel: 1).ToList();
        var b = Periodic(0x100, 5, 10, _ => [1], channel: 2).ToList();
        Assert.Equal(2, LogComparison.Compare(a, b).Count);
        IdDifference d = LogComparison.Compare(a, b, ignoreChannel: true).Single();
        Assert.Equal(0, d.Key.Channel);
        Assert.Equal(IdComparison.Same, d.Result);
    }

    [Fact]
    public void ReadsLogFilesFromDisk()
    {
        string pathA = Path.Combine(Path.GetTempPath(), $"ctb-cmp-a-{Guid.NewGuid():N}.asc");
        string pathB = Path.ChangeExtension(pathA, ".b.asc");
        try
        {
            var options = new CanToolBox.Logging.LogWriterOptions(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero), 0);
            using (var w = CanToolBox.Logging.LogFormats.CreateWriter(pathA, options))
            {
                foreach (CanFrame f in Periodic(0x300, 10, 20, _ => [0, 0])) w.Write(f);
            }

            using (var w = CanToolBox.Logging.LogFormats.CreateWriter(pathB, options))
            {
                foreach (CanFrame f in Periodic(0x300, 10, 20, _ => [0, 4])) w.Write(f);
            }

            using var ra = CanToolBox.Logging.LogFormats.OpenReader(pathA);
            using var rb = CanToolBox.Logging.LogFormats.OpenReader(pathB);
            IdDifference d = LogComparison.Compare(ra.ReadFrames(), rb.ReadFrames()).Single();
            Assert.Equal("differs: 1.2 (A 0, B 1)", d.Describe());
        }
        finally
        {
            File.Delete(pathA);
            File.Delete(pathB);
        }
    }
}

/// <summary>The DBC tab picks the file a new signal goes into.</summary>
public class DbcEditorFileChoiceTests
{
    private const string WithMessage = """
        VERSION ""

        BU_:

        BO_ 291 Engine: 8 Vector__XXX
         SG_ Speed : 0|8@1+ (1,0) [0|255] "" Vector__XXX
        """;

    [Fact]
    public async Task DefineSignalUsesTheFileThatHasTheId()
    {
        var files = new List<KeyValuePair<string, DbcDatabase>>
        {
            new("a.dbc", DbcParser.Parse(WithMessage, "a.dbc")),
            new("b.dbc", DbcEdit.Empty("b.dbc")),
        };
        int replaced = 0;
        var vm = new DbcEditorViewModel(() => files, (_, _) => replaced++, _ => Task.CompletedTask, (_, _) => null, new NoDialogs(), _ => { });
        vm.OnDbcChanged();
        vm.SelectedFile = vm.Files.Single(f => f.Path == "b.dbc");

        Assert.True(await vm.DefineSignalAsync(new FrameIdKey(1, 0x123, false, false), 8, 15, 8));

        // a.dbc decodes 0x123, so the signal belongs there; a second Engine in b.dbc would never decode.
        Assert.Equal("a.dbc", vm.SelectedFile!.Path);
        Assert.Equal("Engine", vm.SelectedMessage!.Message.Name);
        Assert.Equal(0, replaced);
    }

    internal sealed class NoDialogs : CanToolBox.App.IFileDialogs
    {
        public string? PickLogToOpen(string title) => null;

        public string? PickLogToSave(string title, string suggestedName) => null;

        public string? PickDbcToOpen() => null;

        public string? PickEdsToOpen() => null;

    public string? PickA2lToOpen() => null;

        public string? PickDiagnosticsToOpen() => null;

        public string? PickFirmwareToOpen() => null;

        public string? PickBinaryToSave(string suggestedName) => null;

        public string? PickCsvToSave(string title, string suggestedName) => null;

        public CanToolBox.App.SignalExportTarget? PickSignalExport(string suggestedName) => null;

        public string? PickDbcToSave(string suggestedName) => null;

        public bool? AskToSaveDbcChanges(IReadOnlyList<string> files) => null;
    }
}
