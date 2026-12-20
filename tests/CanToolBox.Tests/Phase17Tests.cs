using System.Globalization;
using CanToolBox.Adapters.Virtual;
using CanToolBox.App;
using CanToolBox.App.Diagnostics;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using CanToolBox.Integration;

namespace CanToolBox.Tests;

/// <summary>F15: the .diag file format, decoding and encoding.</summary>
public class DiagnosticDatabaseTests
{
    internal static string SamplePath => DatabaseImportTests.Sample("demo-ecu.diag");

    private static string[] Texts(DiagnosticDatabase db, ushort did, string hex) => [.. db.Decode(did, UdsClient.ParseHex(hex)).Select(v => v.Name.Length > 0 ? $"{v.Name}={v.Text}" : v.Text)];

    private static DiagnosticDatabase One(string definition) => DiagnosticDatabase.Parse($"did 1000 \"X\" {definition}");

    [Fact]
    public void ReadsTheSample()
    {
        DiagnosticDatabase db = DiagnosticDatabase.Load(SamplePath);
        Assert.Equal("Demo engine ECU", db.EcuName);
        Assert.Equal(9, db.Dids.Count);
        Assert.Equal(["812.5 rpm"], Texts(db, 0x0100, "0CB2"));
        Assert.Equal(812.5, db.Decode(0x0100, [0x0C, 0xB2])[0].Value);
        Assert.Equal(["Cruise control=on  (1)", "Language=English  (0)", "Coding version=42"], Texts(db, 0x0300, "01 00 2A 00"));
        Assert.Equal(["Extended  (3)"], Texts(db, 0xF186, "03"));
        Assert.Equal(["\"CTBDEMO0123456789\""], Texts(db, 0xF190, Convert.ToHexString("CTBDEMO0123456789"u8)));
        Assert.Equal("Cylinder 1 misfire detected", db.DtcText(0x030100));
        Assert.Null(db.DtcText(0x030111)); // only -00 is described
        Assert.Equal("Cylinder 1 misfire detected", db.DtcText("P0301")); // OBD-II has no failure type
        Assert.Equal("Lost communication with the engine controller", db.DtcText(0xC10087)); // U0100 stands for every type
        Assert.Equal("Self test", db.RoutineName(0x0202));
    }

    [Fact]
    public void FindsIdentifiersByNameOrHex()
    {
        DiagnosticDatabase db = DiagnosticDatabase.Load(SamplePath);
        Assert.True(db.TryFindDid("engine speed", out ushort id));
        Assert.Equal(0x0100, id);
        Assert.True(db.TryFindDid("0xF18C", out id));
        Assert.Equal(0xF18C, id);
        Assert.Equal("F18C ECU serial number", db.DidTitle(id)); // a standard name the file does not give
        Assert.False(db.TryFindDid("Oil", out _));
        Assert.False(db.TryFindDid("12345", out _));
        Assert.Equal("F190 VIN", DiagnosticDatabase.Empty.DidTitle(0xF190));
        Assert.Equal("1234", DiagnosticDatabase.Empty.DidTitle(0x1234));
    }

    [Theory]
    [InlineData("s8 offset -40 unit \"C\"", "FF", "-41 C")]
    [InlineData("s12", "FFE0", "-2")] // the top 12 bits
    [InlineData("u16 le", "3412", "4660")]
    [InlineData("u3 at 1.2", "001C", "7")]
    [InlineData("u3 at 1.2", "00E3", "0")]
    [InlineData("u64", "FFFFFFFFFFFFFFFF", "18446744073709551615")]
    [InlineData("s64", "8000000000000000", "-9223372036854775808")]
    [InlineData("f32 unit \"V\"", "41480000", "12.5 V")]
    [InlineData("f64 le", "0000000000002940", "12.5")]
    [InlineData("bcd 3", "201226", "201226")]
    [InlineData("hex 2", "00FF", "00 FF")]
    [InlineData("ascii 3", "414200", "\"AB\"")]
    [InlineData("ascii 2", "41FF", "41 FF  (not text)")]
    [InlineData("u8 factor 0.1", "1E", "3")]
    [InlineData("u8 values 0x10=\"ready\"", "10", "ready  (16)")]
    [InlineData("u32", "0102", "(not in the answer)")]
    public void DecodesEachType(string definition, string data, string expected) => Assert.Equal([expected], Texts(One(definition), 0x1000, data));

    [Fact]
    public void ShowsBytesItDoesNotDescribe()
    {
        Assert.Equal(["1", "More bytes=02 03"], Texts(One("u8"), 0x1000, "010203"));
        Assert.Equal(["01 02  (2 bytes)"], Texts(One(string.Empty), 0x1000, "0102"));
        Assert.Equal(["\"AB\"  (41 42)"], Texts(DiagnosticDatabase.Empty, 0x1000, "4142"));
    }

    [Fact]
    public void DescribesAnswers()
    {
        DiagnosticDatabase db = DiagnosticDatabase.Load(SamplePath);
        Assert.Equal([new DiagnosticValue("0100 Engine speed", "812.5 rpm", 812.5, "rpm")], db.DescribeAnswer([0x22, 0x01, 0x00], [0x62, 0x01, 0x00, 0x0C, 0xB2]));
        Assert.Equal("0300 Variant coding · Language", db.DescribeAnswer([0x22, 0x03, 0x00], [0x62, 0x03, 0x00, 1, 1, 0, 0])[1].Name);
        DiagnosticValue dtc = Assert.Single(db.DescribeAnswer([0x19, 0x02, 0xFF], [0x59, 0x02, 0xAF, 0x03, 0x01, 0x00, 0x08]));
        Assert.Equal(("P0301-00", "Cylinder 1 misfire detected  (status 0x08: confirmed)"), (dtc.Name, dtc.Text));
        Assert.Equal("Routine 0202 Self test", Assert.Single(db.DescribeAnswer([0x31, 1, 2, 2], [0x71, 1, 2, 2, 0])).Name);

        Assert.Empty(db.DescribeAnswer([0x22, 0x01, 0x00], [0x62, 0x01, 0x01, 0x10]));             // another DID's answer
        Assert.Empty(db.DescribeAnswer([0x22, 0x01, 0x00, 0x01, 0x01], [0x62, 0x01, 0x00, 0x0C, 0xB2, 0x01, 0x01, 0x10])); // two DIDs: no telling where one ends
        Assert.Empty(db.DescribeAnswer([0x22, 0x12, 0x34], [0x62, 0x12, 0x34, 0xFF]));             // nothing known about it
        Assert.Empty(db.DescribeAnswer([0x3E, 0x00], [0x7E, 0x00]));
        Assert.Empty(db.DescribeAnswer([], []));
    }

    [Theory]
    [InlineData("u16 factor 0.25", "812.5", "0CB2")]
    [InlineData("s8 offset -40", "-41", "FF")]
    [InlineData("s16 le", "-2", "FEFF")]
    [InlineData("u64", "18446744073709551615", "FFFFFFFFFFFFFFFF")]
    [InlineData("u8 values 1=\"on\"", "ON", "01")]
    [InlineData("u8 values 1=\"on\"", "7", "07")]
    [InlineData("f32", "12.5", "41480000")]
    [InlineData("ascii 2", "\"AB\"", "4142")]
    [InlineData("bcd 2", "2026", "2026")]
    [InlineData("hex", "00 FF", "00FF")]
    public void EncodesValues(string definition, string value, string expected) =>
        Assert.Equal(expected, Convert.ToHexString(One(definition).Encode(0x1000, value)));

    [Theory]
    [InlineData("u8", "256", "0 to 255")]
    [InlineData("u8", "-1", "0 to 255")]
    [InlineData("s8", "128", "-128 to 127")]
    [InlineData("u8 factor -1 unit \"C\"", "1", "-255 to 0 C")]
    [InlineData("u8", "1.5", "whole number")]
    [InlineData("u8 values 1=\"on\"", "off", "one of: on")]
    [InlineData("u16 factor 0.25", "NaN", "not a number")]
    [InlineData("f32", "1e300", "does not fit")]
    [InlineData("ascii 10", "SHORT", "takes 10 characters, not 5")]
    [InlineData("bcd 1", "1A", "decimal digits")]
    [InlineData("u4", "1", "whole bytes")]
    [InlineData("", "1", "write its bytes")]
    public void RefusesValuesThatDoNotFit(string definition, string value, string message) =>
        Assert.Contains(message, Assert.Throws<FormatException>(() => One(definition).Encode(0x1000, value)).Message, StringComparison.Ordinal);

    [Fact]
    public void RecordsWithSeveralValuesAreWrittenAsBytes() =>
        Assert.Contains("3 values", Assert.Throws<FormatException>(() => DiagnosticDatabase.Load(SamplePath).Encode(0x0300, "1")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("did F19 0 \"VIN\"", "name")]
    [InlineData("did XYZ \"VIN\"", "four hex digits")]
    [InlineData("did 1000 \"A", "not closed")]
    [InlineData("did 1000 \"A\" u65", "not a type")]
    [InlineData("did 1000 \"A\" u8 factor 0", "cannot be 0")]
    [InlineData("did 1000 \"A\" u8 colour 1", "'colour'")]
    [InlineData("did 1000 \"A\" u8 le le", "given twice")]
    [InlineData("did 1000 \"A\" u12 le", "whole bytes")]
    [InlineData("did 1000 \"A\" u4 at 0.6", "fit in that byte")]
    [InlineData("did 1000 \"A\" ascii factor 2", "for numbers")]
    [InlineData("did 1000 \"A\" u8 values", "pairs")]
    [InlineData("did 1000 \"A\"\ndid 1000 \"B\"", "Line 2: DID 1000 is given twice")]
    [InlineData("did 1000 \"A\"\ndid 1001 \"a\"", "already called")]
    [InlineData("field \"A\" u8", "under a did line")]
    [InlineData("did 1000 \"A\" u8\nfield \"B\" u8", "already says")]
    [InlineData("did 1000 \"A\"\nfield \"B\" ascii\nfield \"C\" u8", "with 'at'")]
    [InlineData("dtc P4000 \"A\"", "not a trouble code")]
    [InlineData("dtc P0301 \"A\" 5", "Unexpected '5'")]
    [InlineData("dtc P0301-00 \"A\"\ndtc 030100 \"B\"", "given twice")]
    [InlineData("message 1", "'message' is not")]
    public void SaysWhatIsWrongAndWhere(string text, string message)
    {
        string error = Assert.Throws<FormatException>(() => DiagnosticDatabase.Parse(text)).Message;
        Assert.StartsWith("Line ", error, StringComparison.Ordinal);
        Assert.Contains(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotesCommentsAndCulturesDoNotMatter()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            DiagnosticDatabase db = DiagnosticDatabase.Parse("\uFEFF# only a comment\r\n\r\ndid 1000 \"5\"\" pipe # 2\" u8 factor 0.5 # why\r\n");
            Assert.Equal("5\" pipe # 2", db.FindDid(0x1000)!.Name);
            Assert.Equal(["1.5"], Texts(db, 0x1000, "03"));
            Assert.Equal([3], db.Encode(0x1000, "1.5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}

/// <summary>F15 in the Diagnostics tab, the command line, scripts and the integration API, against the demo ECU.</summary>
[Collection(BusyTests.Name)]
public class DiagnosticNamesInUseTests
{
    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, new VirtualBusNetwork());
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task TheCommandLineReadsByName()
    {
        string names = DiagnosticDatabaseTests.SamplePath;
        (int code, string output, string error) = await Run("uds", "--device", "virtual:demo", "--names", names, "--timeout", "10s", "--read", "Engine speed", "--read", "0300", "--dtcs", "22 F1 90");
        Assert.True(code == 0, output + error);
        Assert.Matches(@"0100 Engine speed = [\d.]+ rpm", output);
        Assert.Contains("0300 Variant coding · Cruise control = on  (1)", output, StringComparison.Ordinal);
        Assert.Contains("P0301-00 = Cylinder 1 misfire detected  (status 0xAF", output, StringComparison.Ordinal);
        Assert.Contains("U0100-00 = Lost communication", output, StringComparison.Ordinal);
        Assert.Contains("F190 VIN = \"CTBDEMO0123456789\"", output, StringComparison.Ordinal);

        (code, output, _) = await Run("uds", "--device", "virtual:demo", "--timeout", "10s", "--read", "1234");
        Assert.Equal(1, code);
        Assert.Contains("requestOutOfRange", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCommandLineSaysWhatIsMissing()
    {
        (int code, _, string error) = await Run("uds", "--device", "virtual:demo");
        Assert.Equal(2, code);
        Assert.Contains("Say what to ask", error, StringComparison.Ordinal);
        (code, _, error) = await Run("uds", "--device", "virtual:demo", "--read", "Engine speed");
        Assert.Equal(2, code);
        Assert.Contains("give --names FILE", error, StringComparison.Ordinal);
        (code, _, error) = await Run("uds", "--device", "virtual:demo", "--names", "missing.diag", "--dtcs");
        Assert.Equal(3, code);
        Assert.Contains("Cannot load missing.diag", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheApiDecodesAnswers()
    {
        var options = new HeadlessHostOptions { Permission = ToolBoxPermission.Transmit, DiagnosticNames = DiagnosticDatabase.Load(DiagnosticDatabaseTests.SamplePath) };
        await using var host = new HeadlessHost(options, DeviceCatalog.CreateAll(new VirtualBusNetwork()));
        await host.OpenAsOwnerAsync(new OpenChannelRequest("virtual:demo"));
        UdsResultDto speed = await host.UdsRequestAsync(new UdsRequest(1, "22 01 00", TimeoutMs: 10_000));
        DiagnosticValueDto value = Assert.Single(speed.Decoded);
        Assert.Equal(("0100 Engine speed", "rpm"), (value.Name, value.Unit));
        Assert.InRange(value.Value!.Value, 400, 3600);
        Assert.Equal(3, (await host.UdsRequestAsync(new UdsRequest(1, "19 02 FF", TimeoutMs: 10_000))).Decoded.Count);
        Assert.Empty((await host.UdsRequestAsync(new UdsRequest(1, "22 12 34", TimeoutMs: 10_000))).Decoded);

        DiagnosticNamesDto names = await host.GetDiagnosticNamesAsync();
        Assert.Contains(names.Dids, d => d is { Did: "0100", Name: "Engine speed", Fields: ["rpm"] });
        Assert.Equal(["P0301-00", "C1234-00", "U0100"], names.Dtcs.Select(d => d.Code));

        string listed = await new CanToolBox.Integration.Server.McpTools(host).ListDiagnosticNames("speed");
        Assert.Contains("DID 0100 Engine speed: rpm", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("VIN", listed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDiagnosticsTabReadsAndWritesByName()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo device = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == "demo");
        IBusChannel bus = await adapter.OpenAsync(device, new BusConfig { Channel = 1 });
        var dispatcher = new FrameDispatcher();
        dispatcher.Attach(bus);
        string? chosen = "nothing yet";
        string report = string.Empty;
        var vm = new DiagnosticsViewModel(() => bus, dispatcher, text => report = text, new DbcEditorFileChoiceTests.NoDialogs(), path => chosen = path);
        try
        {
            vm.Refresh();
            Assert.False(vm.ReadAllDidsCommand.CanExecute(null));
            Assert.True(vm.LoadDatabase(DiagnosticDatabaseTests.SamplePath));
            Assert.Equal(DiagnosticDatabaseTests.SamplePath, chosen);
            Assert.Contains("9 data identifiers", vm.DatabaseText, StringComparison.Ordinal);
            vm.SelectedDid = vm.KnownDids.Single(d => d.Name == "Workshop code");
            Assert.Equal("F198", vm.DidText);

            // The demo ECU takes writes in the extended session, unlocked.
            await vm.StartSessionCommand.ExecuteAsync(null);
            await vm.UnlockCommand.ExecuteAsync(null);
            vm.WriteDataText = "=GARAGE0007";
            await vm.WriteDidCommand.ExecuteAsync(null);
            await vm.ReadDidCommand.ExecuteAsync(null);
            Assert.Contains(new DiagResult("F198 Workshop code", "\"GARAGE0007\""), vm.Results);

            vm.WriteDataText = "=SHORT";
            await vm.WriteDidCommand.ExecuteAsync(null);
            Assert.Contains("takes 10 characters, not 5", report, StringComparison.Ordinal);
            vm.WriteDataText = string.Empty;
            await vm.WriteDidCommand.ExecuteAsync(null);
            Assert.Contains("Type what to write", report, StringComparison.Ordinal);

            await vm.ReadAllDidsCommand.ExecuteAsync(null);
            Assert.Contains(vm.Results, r => r.Item == "0100 Engine speed" && r.Value.EndsWith(" rpm", StringComparison.Ordinal));
            Assert.Contains(new DiagResult("0300 Variant coding · Language", "English  (0)"), vm.Results);
            await vm.ReadUdsDtcsCommand.ExecuteAsync(null);
            Assert.Contains(vm.Results, r => r.Item == "P0301-00" && r.Value.StartsWith("Cylinder 1 misfire", StringComparison.Ordinal));

            // A bad file leaves the loaded names alone.
            string bad = Path.Combine(Path.GetTempPath(), $"ctb-{Guid.NewGuid():N}.diag");
            File.WriteAllText(bad, "did 1 2");
            Assert.False(vm.LoadDatabase(bad));
            File.Delete(bad);
            Assert.Contains("Line 1", report, StringComparison.Ordinal);
            Assert.Equal(9, vm.KnownDids.Count);

            vm.UnloadDatabaseCommand.Execute(null);
            Assert.Null(chosen);
            Assert.Empty(vm.KnownDids);
        }
        finally
        {
            vm.Shutdown();
            await dispatcher.DetachAsync(bus);
            await bus.DisposeAsync();
        }
    }
}
