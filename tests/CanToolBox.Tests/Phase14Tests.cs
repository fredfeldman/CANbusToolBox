using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Dbc;

namespace CanToolBox.Tests;

/// <summary>ARXML, KCD and SYM import: the samples describe demo.dbc's messages, so they must decode the same.</summary>
public class DatabaseImportTests
{
    internal static string Sample(string name)
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string candidate = Path.Combine(d.FullName, "samples", name);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException($"samples/{name} not found above the test folder");
    }

    private static readonly Lazy<DbcDatabase> Dbc = new(() => DbcParser.Load(DbcParserTests.SamplePath()));

    /// <summary>The DBC signal an imported one stands for: ARXML names are unique per file, and its selector has no name.</summary>
    private static string DbcName(DbcMessage m, DbcSignal s) =>
        s.IsMultiplexor && s.MultiplexValue is null ? "Page"
        : s.Name.StartsWith("Counter_", StringComparison.Ordinal) ? "Counter"
        : s.Name;

    [Theory]
    [InlineData("demo.arxml", DatabaseFormat.Arxml)]
    [InlineData("demo.kcd", DatabaseFormat.Kcd)]
    [InlineData("demo.sym", DatabaseFormat.Sym)]
    public void SamplesDecodeLikeTheDbc(string file, DatabaseFormat format)
    {
        DbcDatabase db = DatabaseFile.Load(Sample(file));
        Assert.Empty(db.Warnings);
        Assert.Equal(format, db.Format);
        Assert.False(DatabaseFile.IsSavedAsIs(db));
        Assert.Equal(6, db.Messages.Count);
        AssertDecodesLikeDbc(db);

        DbcMessage engine = db.FindByName("EngineData")!;
        Assert.Equal("Engine values, every 10 ms.", engine.Comment);
        Assert.Equal("Sum of bytes 0-6, inverted.", engine.FindSignal("Checksum")!.Comment);
        if (format != DatabaseFormat.Kcd) Assert.Equal(130UL, engine.FindSignal("CoolantTemp")!.InitialRaw);
        if (format != DatabaseFormat.Sym) Assert.Equal("DemoEcu", engine.Transmitter);
        if (format == DatabaseFormat.Arxml) Assert.Equal(["Dashboard"], engine.FindSignal("Throttle")!.Receivers);
        Assert.Equal("Drive", db.FindByName("VehicleSpeed")!.FindSignal("Gear")!.Describe(3));
        Assert.True(db.FindByName("FdSensors")!.IsFd);
        Assert.True(db.FindByName("CCVS")!.IsExtended);
    }

    [Theory]
    [InlineData("demo.arxml")]
    [InlineData("demo.kcd")]
    [InlineData("demo.sym")]
    public void ConvertsToADbcThatDecodesTheSame(string file)
    {
        DbcDatabase imported = DatabaseFile.Load(Sample(file));
        DbcDatabase converted = DbcParser.Parse(DbcWriter.ToText(imported), "converted.dbc");
        Assert.Empty(converted.Warnings);
        Assert.Equal(DatabaseFormat.Dbc, converted.Format);
        AssertDecodesLikeDbc(converted);
        foreach (DbcMessage m in imported.Messages)
        {
            DbcMessage c = converted.Find(m.Id, m.IsExtended)!;
            Assert.Equal(m.Name, c.Name);
            Assert.Equal(m.IsFd, c.IsFd);
            Assert.Equal(m.CycleTimeMs, c.CycleTimeMs);
            Assert.Equal(m.Comment, c.Comment);
            Assert.Equal(m.Signals.Select(s => (s.Name, s.InitialRaw, s.Comment)), c.Signals.Select(s => (s.Name, s.InitialRaw, s.Comment)));
        }
    }

    private static void AssertDecodesLikeDbc(DbcDatabase db)
    {
        var random = new Random(14);
        foreach (DbcMessage m in db.Messages)
        {
            DbcMessage reference = Dbc.Value.Find(m.Id, m.IsExtended) ?? throw new Xunit.Sdk.XunitException($"{m.Name} is not in demo.dbc");
            Assert.Equal(reference.Name, m.Name);
            Assert.Equal(reference.Size, m.Size);
            Assert.Equal(reference.IsFd, m.IsFd);
            Assert.Equal(reference.CycleTimeMs, m.CycleTimeMs);
            foreach (DbcSignal s in m.Signals)
            {
                DbcSignal r = reference.FindSignal(DbcName(m, s)) ?? throw new Xunit.Sdk.XunitException($"{m.Name}.{s.Name} is not in demo.dbc");
                Assert.Equal((r.StartBit, r.Length, r.ByteOrder, r.IsSigned, r.Factor, r.Offset, r.Unit), (s.StartBit, s.Length, s.ByteOrder, s.IsSigned, s.Factor, s.Offset, s.Unit));
                Assert.Equal(r.IsMultiplexor, s.IsMultiplexor);
                if (s.ValueDescriptions.Count > 0) Assert.Equal(r.ValueDescriptions.OrderBy(v => v.Key), s.ValueDescriptions.OrderBy(v => v.Key));
            }

            byte[] data = new byte[m.Size];
            for (int i = 0; i < 100; i++)
            {
                random.NextBytes(data);
                if (m.Name == "MultiplexedInfo") data[0] = (byte)(i % 4);
                var expected = reference.Decode(data).ToDictionary(d => d.Signal.Name, d => d.Raw);
                foreach (DecodedSignal d in m.Decode(data))
                {
                    Assert.True(expected.TryGetValue(DbcName(m, d.Signal), out ulong raw), $"{m.Name}.{d.Signal.Name} decoded where the DBC has nothing (page {data[0]})");
                    Assert.Equal(raw, d.Raw);
                }

                Assert.Equal(expected.Keys.Count(k => m.Signals.Any(s => DbcName(m, s) == k)), m.Decode(data).Count);
            }
        }
    }

    [Fact]
    public void TellsFormatsByExtensionOrContent()
    {
        Assert.Equal(DatabaseFormat.Arxml, DatabaseFile.FormatOf("a.ARXML"));
        Assert.Equal(DatabaseFormat.Kcd, DatabaseFile.FormatOf("a.kcd"));
        Assert.Equal(DatabaseFormat.Sym, DatabaseFile.FormatOf("a.sym"));
        Assert.Equal(DatabaseFormat.Ldf, DatabaseFile.FormatOf("a.ldf"));
        Assert.Equal(DatabaseFormat.Dbc, DatabaseFile.FormatOf("a.dbc"));
        Assert.Equal(DatabaseFormat.Arxml, DatabaseFile.FormatOf("system.xml", File.ReadAllBytes(Sample("demo.arxml"))));
        Assert.Equal(DatabaseFormat.Kcd, DatabaseFile.FormatOf("bus.xml", File.ReadAllBytes(Sample("demo.kcd"))));
        Assert.Equal(DatabaseFormat.Sym, DatabaseFile.FormatOf("symbols.txt", File.ReadAllBytes(Sample("demo.sym"))));
        Assert.Equal(DatabaseFormat.Dbc, DatabaseFile.FormatOf("unknown", "VERSION \"\""u8));
        Assert.True(DatabaseFile.IsSavedAsIs(Dbc.Value));
    }

    [Fact]
    public void LoadsAnXmlFileByItsContent()
    {
        string dir = Directory.CreateTempSubdirectory("ctb-import-").FullName;
        try
        {
            string path = Path.Combine(dir, "network.xml");
            File.Copy(Sample("demo.kcd"), path);
            DbcDatabase db = DatabaseFile.Load(path);
            Assert.Equal(DatabaseFormat.Kcd, db.Format);
            Assert.Equal("network.xml", db.FileName);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BrokenFilesSayWhy()
    {
        Assert.Contains("not a KCD file", Assert.Throws<FormatException>(() => KcdParser.Parse("<Other/>")).Message);
        Assert.Contains("XML is broken", Assert.Throws<FormatException>(() => KcdParser.Parse("<NetworkDefinition")).Message);
        Assert.Contains("not an ARXML file", Assert.Throws<FormatException>(() => ArxmlParser.Parse("<NetworkDefinition/>")).Message);
        Assert.Contains("AUTOSAR 3", Assert.Throws<FormatException>(() => ArxmlParser.Parse("<AUTOSAR xmlns=\"http://autosar.org/3.2.3\"/>")).Message);
        Assert.Contains("FormatVersion", Assert.Throws<FormatException>(() => SymParser.Parse("{SEND}\n[A]\nID=100h\n")).Message);

        // A DTD is refused rather than expanded.
        const string dtd = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaa\">]><NetworkDefinition xmlns=\"http://kayak.2codeornot2code.org/1.0\">&a;</NetworkDefinition>";
        Assert.Throws<FormatException>(() => KcdParser.Parse(dtd));
    }

    [Fact]
    public void KcdSkipsWhatItCannotReadAndWarns()
    {
        const string kcd = """
            <NetworkDefinition xmlns="http://kayak.2codeornot2code.org/1.0">
              <Bus name="A">
                <Message id="0x100" name="Good">
                  <Signal name="A" offset="0" length="8"/>
                  <Signal name="NoOffset" length="8"/>
                  <Signal name="F" offset="8" length="16"><Value type="single"/></Signal>
                  <Signal name="Range" offset="40" length="8"><LabelSet><LabelGroup name="Low" from="0" to="3"/></LabelSet></Signal>
                </Message>
                <Message id="0x100" name="SameId"><Signal name="B" offset="0" length="8"/></Message>
                <Message name="NoId"/>
              </Bus>
              <Bus name="B">
                <Message id="0x101" name="Good"><Signal name="C" offset="0" length="4"/></Message>
              </Bus>
            </NetworkDefinition>
            """;
        DbcDatabase db = KcdParser.Parse(kcd, "x.kcd");
        DbcMessage good = db.FindByName("Good")!;
        Assert.Equal(["A", "Range"], good.Signals.Select(s => s.Name));
        Assert.Equal(6, good.Size); // length "auto": up to the last signal's byte
        Assert.Equal("Low", good.FindSignal("Range")!.Describe(2));
        Assert.Equal("Good_101", db.Find(0x101, false)!.Name);
        Assert.Contains(db.Warnings, w => w.Contains("NoOffset", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("needs 32 bits", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("already used by Good", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("no id", StringComparison.Ordinal));
        Assert.Equal("A, B", db.TextAttribute("BusNames"));
    }

    [Fact]
    public void SymReadsRangesFdTypesAndRepeatedMuxSignals()
    {
        const string sym = """
            FormatVersion=6.0 // Do not edit this line!
            Title="t"
            BRS=0

            {SIGNALS}
            Sig=Shared signed 12 -m /f:0.5 // A shared signal.
            Sig=Flag bit

            {SENDRECEIVE}

            [Ranged]
            ID=100h-102h
            Var=A unsigned 0,8

            [Fd]
            ID=12345678h
            Type=FDExtended
            Len=12
            Var=Temp float 0,32 /u:"deg C"
            Sig=Shared 32
            Sig=Flag 50

            [Muxed]
            ID=200h
            Mux=Sel 0,4 1
            Var=Always unsigned 8,8
            Var=One unsigned 16,8

            [Muxed]
            Mux=Sel 0,4 2
            Var=Always unsigned 8,8
            Var=Two unsigned 16,16

            [Orphan]
            Var=X unsigned 0,8

            [Bad]
            ID=300h
            Sig=Missing 0
            Var=Long unsigned 0,99
            """;
        DbcDatabase db = SymParser.Parse(sym);
        Assert.Equal(["Ranged", "Ranged_101", "Ranged_102"], db.Messages.Where(m => m.Name.StartsWith("Ranged", StringComparison.Ordinal)).Select(m => m.Name));

        DbcMessage fd = db.FindByName("Fd")!;
        Assert.True(fd.IsExtended);
        Assert.True(fd.IsFd);
        Assert.False(fd.BitRateSwitch);
        Assert.Equal(12, fd.Size);
        Assert.Equal(SignalValueType.Float32, fd.FindSignal("Temp")!.ValueType);
        Assert.Equal("deg C", fd.FindSignal("Temp")!.Unit);
        DbcSignal shared = fd.FindSignal("Shared")!;
        Assert.Equal((SignalByteOrder.BigEndian, 39, 12, true, 0.5, "A shared signal."), (shared.ByteOrder, shared.StartBit, shared.Length, shared.IsSigned, shared.Factor, shared.Comment));
        Assert.Equal((50, 1, 1.0), (fd.FindSignal("Flag")!.StartBit, fd.FindSignal("Flag")!.Length, fd.FindSignal("Flag")!.Maximum));
        Assert.Equal("ExtendedCAN_FD", fd.TextAttribute("VFrameFormat"));

        DbcMessage muxed = db.FindByName("Muxed")!;
        Assert.Equal(["Sel", "Always", "One", "Two"], muxed.Signals.Select(s => s.Name));
        DbcSignal always = muxed.FindSignal("Always")!;
        Assert.True(always.IsSelectedBy(1));
        Assert.True(always.IsSelectedBy(2));
        Assert.False(always.IsSelectedBy(3));
        Assert.Equal(["Sel", "Always", "Two"], muxed.Decode([0x02, 1, 2, 3]).Select(d => d.Signal.Name));

        Assert.Contains(db.Warnings, w => w.Contains("Orphan has no ID", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("Missing is not in {SIGNALS}", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("99 bits", StringComparison.Ordinal));
    }

    private const string Head = """
        <?xml version="1.0" encoding="UTF-8"?>
        <AUTOSAR xmlns="http://autosar.org/schema/r4.0">
        <AR-PACKAGES><AR-PACKAGE><SHORT-NAME>P</SHORT-NAME><ELEMENTS>
        """;

    private const string Tail = "</ELEMENTS></AR-PACKAGE></AR-PACKAGES></AUTOSAR>";

    [Fact]
    public void ArxmlReadsSecuredPdusFloatsAndMixedCompuMethods()
    {
        const string body = """
            <CAN-CLUSTER><SHORT-NAME>Bus</SHORT-NAME><CAN-CLUSTER-VARIANTS><CAN-CLUSTER-CONDITIONAL><PHYSICAL-CHANNELS><CAN-PHYSICAL-CHANNEL><SHORT-NAME>Ch</SHORT-NAME>
              <FRAME-TRIGGERINGS>
                <CAN-FRAME-TRIGGERING><SHORT-NAME>T1</SHORT-NAME><FRAME-REF DEST="CAN-FRAME">/P/Secure</FRAME-REF>
                  <CAN-ADDRESSING-MODE>EXTENDED</CAN-ADDRESSING-MODE><CAN-FRAME-TX-BEHAVIOR>CAN-FD</CAN-FRAME-TX-BEHAVIOR><IDENTIFIER>0x1ABCDE</IDENTIFIER></CAN-FRAME-TRIGGERING>
                <CAN-FRAME-TRIGGERING><SHORT-NAME>T2</SHORT-NAME><FRAME-REF DEST="CAN-FRAME">/P/Missing</FRAME-REF><IDENTIFIER>5</IDENTIFIER></CAN-FRAME-TRIGGERING>
              </FRAME-TRIGGERINGS>
              <PDU-TRIGGERINGS><PDU-TRIGGERING><SHORT-NAME>PayloadT</SHORT-NAME><I-PDU-REF DEST="I-SIGNAL-I-PDU">/P/Payload</I-PDU-REF></PDU-TRIGGERING></PDU-TRIGGERINGS>
            </CAN-PHYSICAL-CHANNEL></PHYSICAL-CHANNELS></CAN-CLUSTER-CONDITIONAL></CAN-CLUSTER-VARIANTS></CAN-CLUSTER>
            <CAN-FRAME><SHORT-NAME>Secure</SHORT-NAME><FRAME-LENGTH>16</FRAME-LENGTH><PDU-TO-FRAME-MAPPINGS><PDU-TO-FRAME-MAPPING>
              <PDU-REF DEST="SECURED-I-PDU">/P/SecuredPdu</PDU-REF><START-POSITION>0</START-POSITION></PDU-TO-FRAME-MAPPING></PDU-TO-FRAME-MAPPINGS></CAN-FRAME>
            <SECURED-I-PDU><SHORT-NAME>SecuredPdu</SHORT-NAME><LENGTH>16</LENGTH><PAYLOAD-REF DEST="PDU-TRIGGERING">/P/Bus/Ch/PayloadT</PAYLOAD-REF></SECURED-I-PDU>
            <I-SIGNAL-I-PDU><SHORT-NAME>Payload</SHORT-NAME><LENGTH>12</LENGTH><I-SIGNAL-TO-PDU-MAPPINGS>
              <I-SIGNAL-TO-I-PDU-MAPPING><SHORT-NAME>m1</SHORT-NAME><I-SIGNAL-REF DEST="I-SIGNAL">/P/Value</I-SIGNAL-REF><PACKING-BYTE-ORDER>MOST-SIGNIFICANT-BYTE-LAST</PACKING-BYTE-ORDER><START-POSITION>0</START-POSITION></I-SIGNAL-TO-I-PDU-MAPPING>
              <I-SIGNAL-TO-I-PDU-MAPPING><SHORT-NAME>m2</SHORT-NAME><I-SIGNAL-REF DEST="I-SIGNAL">/P/Mode</I-SIGNAL-REF><PACKING-BYTE-ORDER>MOST-SIGNIFICANT-BYTE-FIRST</PACKING-BYTE-ORDER><START-POSITION>48</START-POSITION></I-SIGNAL-TO-I-PDU-MAPPING>
              <I-SIGNAL-TO-I-PDU-MAPPING><SHORT-NAME>m3</SHORT-NAME><I-SIGNAL-REF DEST="I-SIGNAL">/P/Gone</I-SIGNAL-REF><START-POSITION>64</START-POSITION></I-SIGNAL-TO-I-PDU-MAPPING>
            </I-SIGNAL-TO-PDU-MAPPINGS></I-SIGNAL-I-PDU>
            <I-SIGNAL><SHORT-NAME>Value</SHORT-NAME><LENGTH>32</LENGTH><NETWORK-REPRESENTATION-PROPS><SW-DATA-DEF-PROPS-VARIANTS><SW-DATA-DEF-PROPS-CONDITIONAL>
              <BASE-TYPE-REF DEST="SW-BASE-TYPE">/P/float32</BASE-TYPE-REF></SW-DATA-DEF-PROPS-CONDITIONAL></SW-DATA-DEF-PROPS-VARIANTS></NETWORK-REPRESENTATION-PROPS></I-SIGNAL>
            <I-SIGNAL><SHORT-NAME>Mode</SHORT-NAME><LENGTH>12</LENGTH><INIT-VALUE><NUMERICAL-VALUE-SPECIFICATION><VALUE>-1</VALUE></NUMERICAL-VALUE-SPECIFICATION></INIT-VALUE>
              <NETWORK-REPRESENTATION-PROPS><SW-DATA-DEF-PROPS-VARIANTS><SW-DATA-DEF-PROPS-CONDITIONAL>
              <BASE-TYPE-REF DEST="SW-BASE-TYPE">/P/sint16</BASE-TYPE-REF><COMPU-METHOD-REF DEST="COMPU-METHOD">/P/ModeCompu</COMPU-METHOD-REF>
              </SW-DATA-DEF-PROPS-CONDITIONAL></SW-DATA-DEF-PROPS-VARIANTS></NETWORK-REPRESENTATION-PROPS>
              <SYSTEM-SIGNAL-REF DEST="SYSTEM-SIGNAL">/P/ModeSys</SYSTEM-SIGNAL-REF></I-SIGNAL>
            <SYSTEM-SIGNAL><SHORT-NAME>ModeSys</SHORT-NAME><DESC><L-2 L="EN">Torque request.</L-2><L-2 L="DE">Momentanforderung.</L-2></DESC></SYSTEM-SIGNAL>
            <COMPU-METHOD><SHORT-NAME>ModeCompu</SHORT-NAME><CATEGORY>SCALE_LINEAR_AND_TEXTTABLE</CATEGORY><UNIT-REF DEST="UNIT">/P/Nm</UNIT-REF>
              <COMPU-INTERNAL-TO-PHYS><COMPU-SCALES>
                <COMPU-SCALE><LOWER-LIMIT>-2000</LOWER-LIMIT><UPPER-LIMIT>2000</UPPER-LIMIT>
                  <COMPU-RATIONAL-COEFFS><COMPU-NUMERATOR><V>10</V><V>1</V></COMPU-NUMERATOR><COMPU-DENOMINATOR><V>2</V></COMPU-DENOMINATOR></COMPU-RATIONAL-COEFFS></COMPU-SCALE>
                <COMPU-SCALE><LOWER-LIMIT>2046</LOWER-LIMIT><UPPER-LIMIT>2047</UPPER-LIMIT><COMPU-CONST><VT>Invalid</VT></COMPU-CONST></COMPU-SCALE>
              </COMPU-SCALES></COMPU-INTERNAL-TO-PHYS></COMPU-METHOD>
            <UNIT><SHORT-NAME>Nm</SHORT-NAME><DISPLAY-NAME>N·m</DISPLAY-NAME></UNIT>
            <SW-BASE-TYPE><SHORT-NAME>float32</SHORT-NAME><BASE-TYPE-SIZE>32</BASE-TYPE-SIZE><BASE-TYPE-ENCODING>IEEE754</BASE-TYPE-ENCODING></SW-BASE-TYPE>
            <SW-BASE-TYPE><SHORT-NAME>sint16</SHORT-NAME><BASE-TYPE-SIZE>16</BASE-TYPE-SIZE><BASE-TYPE-ENCODING>2C</BASE-TYPE-ENCODING></SW-BASE-TYPE>
            """;
        DbcDatabase db = ArxmlParser.Parse(Head + body + Tail, "t.arxml");
        DbcMessage m = Assert.Single(db.Messages);
        Assert.Equal(("Secure", 0x1ABCDEu, true, true, 16), (m.Name, m.Id, m.IsExtended, m.IsFd, m.Size));

        DbcSignal value = m.FindSignal("Value")!;
        Assert.Equal(SignalValueType.Float32, value.ValueType);

        DbcSignal mode = m.FindSignal("Mode")!;
        // LSB at bit 48 (byte 6, bit 0), 12 bits, big endian: the MSB is byte 5, bit 3.
        Assert.Equal((SignalByteOrder.BigEndian, 43, true, 0.5, 5.0, "N·m"), (mode.ByteOrder, mode.StartBit, mode.IsSigned, mode.Factor, mode.Offset, mode.Unit));
        Assert.Equal((-995.0, 1005.0), (mode.Minimum, mode.Maximum));
        Assert.Equal("Invalid", mode.Describe(2047));
        Assert.Equal("Torque request.", mode.Comment);
        Assert.Equal(0xFFFUL, mode.InitialRaw);
        Assert.Equal(-1, mode.RawAsInteger(mode.InitialRaw));

        byte[] data = new byte[16];
        BitConverter.GetBytes(12.5f).CopyTo(data, 0);
        data[5] = 0xF1; // the high nibble is not Mode's
        data[6] = 0x2C; // raw 0x12C = 300 → (10 + 300) / 2 = 155
        var decoded = m.Decode(data).ToDictionary(d => d.Signal.Name, d => d.Value);
        Assert.Equal(12.5, decoded["Value"]);
        Assert.Equal(155, decoded["Mode"]);

        Assert.Contains(db.Warnings, w => w.Contains("/P/Missing", StringComparison.Ordinal));
        Assert.Contains(db.Warnings, w => w.Contains("/P/Gone", StringComparison.Ordinal));
    }

    [Fact]
    public void ArxmlWithoutCanClustersSaysSo()
    {
        DbcDatabase db = ArxmlParser.Parse(Head + "<LIN-CLUSTER><SHORT-NAME>Lin</SHORT-NAME></LIN-CLUSTER>" + Tail);
        Assert.Empty(db.Messages);
        Assert.Contains("no CAN cluster", Assert.Single(db.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandLineConvertsDatabasesToDbc()
    {
        string dir = Directory.CreateTempSubdirectory("ctb-import-").FullName;
        try
        {
            string output = Path.Combine(dir, "demo.dbc");
            (int code, string text, string error) = await Run("convert", Sample("demo.arxml"), output);
            Assert.True(code == 0, error);
            Assert.Contains("Wrote 6 messages", text, StringComparison.Ordinal);
            DbcDatabase db = DbcParser.Load(output);
            Assert.Empty(db.Warnings);
            Assert.Equal(6, db.Messages.Count);

            (code, _, error) = await Run("convert", Sample("demo.kcd"), Path.Combine(dir, "demo.blf"));
            Assert.Equal(2, code);
            Assert.Contains("converts to .dbc", error, StringComparison.Ordinal);

            string ldf = Path.Combine(Path.GetDirectoryName(Sample("demo.dbc"))!, "ctb-demo.ldf");
            (code, _, error) = await Run("convert", ldf, Path.Combine(dir, "lin.dbc"));
            Assert.Equal(3, code);
            Assert.Contains("LIN", error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, new VirtualBusNetwork());
        return (code, output.ToString(), error.ToString());
    }
}
