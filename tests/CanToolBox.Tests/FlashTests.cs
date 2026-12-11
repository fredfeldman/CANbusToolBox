using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using CanToolBox.Scripting;

namespace CanToolBox.Tests;

public class FirmwareImageTests
{
    [Fact]
    public void IntelHexWithLinearAddressesJoinsAdjacentRecords()
    {
        const string hex = """
            :020000040002F8
            :0400000001020304F2
            :0400040005060708DE
            :04010000AABBCCDDED
            :00000001FF
            """;
        FirmwareImage image = FirmwareImage.ParseIntelHex(hex);
        Assert.Equal(2, image.Segments.Count);
        Assert.Equal(0x0002_0000u, image.Segments[0].Address);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, image.Segments[0].Data);
        Assert.Equal(0x0002_0100u, image.Segments[1].Address);
        Assert.Equal(12, image.TotalBytes);
    }

    [Fact]
    public void IntelHexChecksumAndOverlapsAreRefused()
    {
        Assert.Contains("checksum", Assert.Throws<FormatException>(() => FirmwareImage.ParseIntelHex(":0400000001020304F3")).Message);
        Assert.Contains("overlaps", Assert.Throws<FormatException>(() => FirmwareImage.ParseIntelHex(":0400000001020304F2\n:0400020001020304F0")).Message);
        Assert.Throws<FormatException>(() => FirmwareImage.ParseIntelHex(":00000001FF"));
    }

    [Fact]
    public void SRecordsOfEveryAddressSize()
    {
        const string srec = """
            S00600004844521B
            S107010001020304ED
            S20802010005060708DA
            S309030000009900AABBF5
            S9030000FC
            """;
        FirmwareImage image = FirmwareImage.ParseSRecord(srec);
        Assert.Equal([0x0100u, 0x020100u, 0x03000000u], image.Segments.Select(s => s.Address));
        Assert.Equal(new byte[] { 0x99, 0x00, 0xAA, 0xBB }, image.Segments[2].Data);
        Assert.Contains("checksum", Assert.Throws<FormatException>(() => FirmwareImage.ParseSRecord("S1070100010203046E")).Message);
    }

    [Fact]
    public void BinaryFilesGoAtTheGivenAddress()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ctb-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            FirmwareImage image = FirmwareImage.Load(path, 0x8000);
            Assert.Equal(0x8000u, image.Segments.Single().Address);
            Assert.Equal(path, image.Path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Crc32IsTheZipOne() => Assert.Equal(0xCBF43926u, FirmwareImage.Crc32("123456789"u8));

    [Fact]
    public void AddressAndSizeFollowTheAlfid()
    {
        Assert.Equal(new byte[] { 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00 }, UdsClient.AddressAndSize(0x20000, 0x1000, 0x44));
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x10, 0x00 }, UdsClient.AddressAndSize(0x20000, 0x1000, 0x23));
        Assert.Throws<ArgumentException>(() => UdsClient.AddressAndSize(0x1_0000, 1, 0x12));
        Assert.Throws<ArgumentException>(() => UdsClient.AddressAndSize(0, 1, 0x50));
    }
}

public class FlashTests
{
    private static async Task UnlockForProgrammingAsync(UdsClient uds)
    {
        await uds.StartSessionAsync(3);
        await uds.StartSessionAsync(2);
        Assert.True(await uds.UnlockAsync(1, new SeedKeyAlgorithms.DemoSeedKey()));
    }

    [Fact]
    public async Task FlashingTheDemoEcuWritesReadsBackAndChecks()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        byte[] first = Enumerable.Range(0, 5000).Select(i => (byte)(i * 13)).ToArray();
        byte[] second = Encoding.ASCII.GetBytes("second segment");
        string hex = string.Join('\n', IntelHex(0x0002_0000, first).Concat(IntelHex(0x0003_0010, second)));
        FirmwareImage image = FirmwareImage.ParseIntelHex(hex + "\n:00000001FF");
        Assert.Equal(2, image.Segments.Count);

        var steps = new List<FlashProgress>();
        await new UdsFlasher(uds).FlashAsync(
            image,
            new FlashOptions { SeedKey = new SeedKeyAlgorithms.DemoSeedKey(), VerifyByUpload = true, ResetAfter = false },
            new SyncProgress<FlashProgress>(steps.Add));

        Assert.Equal("Done", steps[^1].Step);
        Assert.Equal(1.0, steps[^1].Fraction);
        Assert.Contains(steps, s => s.Step.StartsWith("Erase", StringComparison.Ordinal));
        Assert.Contains(steps, s => s.Step.StartsWith("Read back", StringComparison.Ordinal));
        // Byte counts only go up.
        Assert.True(steps.Zip(steps.Skip(1)).All(p => p.Second.Done >= p.First.Done));

        // 5 000 bytes at 1 024 per TransferData: five blocks, counted 1 to 5.
        Assert.Equal(first.AsSpan(0, 64).ToArray(), await uds.ReadMemoryAsync(0x0002_0000, 64));
        Assert.Equal(second, await uds.ReadMemoryAsync(0x0003_0010, (uint)second.Length));
        byte[] whole = await uds.UploadAsync(0x0002_0000, (uint)first.Length);
        Assert.Equal(first, whole);
    }

    [Fact]
    public async Task TheDemoEcuRefusesWhatARealOneWould()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();

        // Not in the programming session, then not unlocked.
        Assert.Equal(0x7F, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestDownloadAsync(0x20000, 16))).Code);
        await uds.StartSessionAsync(3);
        await uds.StartSessionAsync(2);
        Assert.Equal(0x33, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestDownloadAsync(0x20000, 16))).Code);
        Assert.True(await uds.UnlockAsync(1, new SeedKeyAlgorithms.DemoSeedKey()));

        // Outside the flash, and into a sector not erased yet.
        Assert.Equal(0x31, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestDownloadAsync(0x50000, 16))).Code);
        Assert.Equal(0x70, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestDownloadAsync(0x20000, 16))).Code);
        Assert.Equal(0x01, (await uds.RoutineAsync(1, 0xFF01))[0]); // nothing programmed

        await uds.RoutineAsync(1, 0xFF00, [0x44, .. UdsClient.AddressAndSize(0x20000, 16, 0x44)]);
        Assert.Equal(1026, await uds.RequestDownloadAsync(0x20000, 16));
        Assert.Equal(0x73, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.TransferDataAsync(2, new byte[8]))).Code);
        await uds.TransferDataAsync(1, new byte[8]);
        await uds.TransferDataAsync(1, new byte[8]); // the same block again: answered, not written twice
        Assert.Equal(0x24, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestTransferExitAsync())).Code); // 8 bytes still due
        Assert.Equal(0x71, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.TransferDataAsync(2, new byte[9]))).Code);
        await uds.TransferDataAsync(2, Enumerable.Repeat((byte)0xAB, 8).ToArray());
        await uds.RequestTransferExitAsync();
        Assert.Equal(0x00, (await uds.RoutineAsync(1, 0xFF01))[0]);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0, 0xAB, 0xAB], (await uds.ReadMemoryAsync(0x20000, 10)).Select(b => (int)b));
    }

    [Fact]
    public async Task UploadReadsTheShippedApplication()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        await UnlockForProgrammingAsync(uds);
        var seen = new List<long>();
        byte[] data = await uds.UploadAsync(DemoEcu.FlashStart, 3000, new SyncProgress<long>(seen.Add));
        Assert.StartsWith("CTB demo application", Encoding.ASCII.GetString(data, 0, 20), StringComparison.Ordinal);
        Assert.Equal([1024L, 2048, 3000], seen);
    }

    /// <summary>Intel HEX data records of 32 bytes, with an extended linear address record first.</summary>
    private static IEnumerable<string> IntelHex(uint address, byte[] data)
    {
        yield return Record(0x04, 0, [(byte)(address >> 24), (byte)(address >> 16)]);
        for (int i = 0; i < data.Length; i += 32)
        {
            yield return Record(0x00, (ushort)(address + i), data.AsSpan(i, Math.Min(32, data.Length - i)).ToArray());
        }

        static string Record(byte type, ushort offset, byte[] bytes)
        {
            byte[] r = [(byte)bytes.Length, (byte)(offset >> 8), (byte)offset, type, .. bytes];
            byte sum = 0;
            foreach (byte b in r) sum += b;
            return ":" + Convert.ToHexString(r) + ((byte)-sum).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public class ScriptDiagnosticsTests
{
    private sealed class BusHost(IBusChannel channel) : IScriptHost
    {
        public System.Collections.Concurrent.ConcurrentQueue<ScriptOutput> Output { get; } = new();

        public IBusChannel? Channel { get; } = channel;

        public CanToolBox.Dbc.DbcSet Dbc { get; } = new();

        public void Write(ScriptOutput output) => Output.Enqueue(output);

        public string Text(ScriptOutputKind kind) => string.Join("\n", Output.Where(o => o.Kind == kind).Select(o => o.Text));
    }

    private static async Task<string> RunAgainstDemoEcuAsync(string code, ScriptRunState expected = ScriptRunState.Finished)
    {
        await using var bench = new DemoEcuBench();
        var host = new BusHost(bench.Tester);
        using var runner = new ScriptRunner("Diag.csx", host);
        bench.Add(runner);
        Assert.True(await runner.StartAsync(code), string.Join("\n", host.Output.Select(o => o.Text)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (runner.IsRunning && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(20);
        string all = string.Join("\n", host.Output.Select(o => $"{o.Kind}: {o.Text}"));
        Assert.True(runner.State == expected, all);
        return all;
    }

    [Fact]
    public async Task ScriptsTalkUdsAndIsoTp()
    {
        string output = await RunAgainstDemoEcuAsync("""
            var uds = OpenUds(log: true);
            uds.ResponseTimeout = TimeSpan.FromSeconds(5); // slow CI runners have missed the 1 s default
            Print("VIN " + Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF190)));
            await uds.StartSessionAsync(3);
            Print("unlocked " + await uds.UnlockAsync(1, SeedKey("demo")));
            try { await uds.ReadDataAsync(0x1234); }
            catch (UdsNegativeResponseException ex) { Print("NRC " + ex.Code.ToString("X2")); }

            // The 300-byte record straight over ISO-TP.
            var tp = OpenIsoTp(0x7E0, 0x7E8);
            await tp.SendAsync(Bytes("22 02 00"));
            byte[] answer = await tp.ReceiveAsync(TimeSpan.FromSeconds(1));
            Print("length " + answer.Length);
            Print("vin over obd " + await OpenObd().ReadVinAsync());
            """);
        Assert.Contains("Print: VIN " + DemoEcu.Vin, output);
        Assert.Contains("Print: unlocked True", output);
        Assert.Contains("Print: NRC 31", output);
        Assert.Contains("Print: length 303", output);
        Assert.Contains("Print: vin over obd " + DemoEcu.Vin, output);
        Assert.Contains("Info: → 22 F1 90   ← 62 F1 90", output); // log: true prints exchanges
    }

    [Fact]
    public async Task TheFlashExampleRuns()
    {
        string output = await RunAgainstDemoEcuAsync(ScriptLibrary.Examples["Flash the demo ECU"]);
        Assert.Contains("Print: Flashed 1 segment", output);
        Assert.Contains("00020000–00021FFF", output);
        Assert.Contains("Read back", output);
    }

    [Fact]
    public async Task UnknownSeedKeyNamesListTheChoices()
    {
        string output = await RunAgainstDemoEcuAsync("SeedKey(\"nope\");", ScriptRunState.Failed);
        Assert.Contains("Key = seed", output);
    }

    [Fact]
    public void ExamplesAddedByAnOlderVersionAreNotAddedAgain()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cantoolbox-scripts-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, ".examples-added"), "The example scripts were added once; delete this file to add them again.");
            var library = new ScriptLibrary(folder);
            library.AddExamplesOnce();
            Assert.Equal(["Flash the demo ECU", "UDS requests"], library.List());

            library.Delete("UDS requests");
            library.AddExamplesOnce();
            Assert.Equal(["Flash the demo ECU"], library.List());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
