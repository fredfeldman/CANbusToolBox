using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CanToolBox.Tests;

/// <summary>A tester's ISO-TP channel wired straight to a scripted ECU that answers each request with a list of messages.</summary>
internal sealed class ScriptedEcu : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public ScriptedEcu(Func<byte[], IEnumerable<byte[]>> answer, IsoTpOptions? tester = null)
    {
        IsoTpChannel? left = null, right = null;
        left = new IsoTpChannel(tester ?? new IsoTpOptions { TxId = 0x7E0, RxId = 0x7E8 }, (f, _) => { right!.OnFrame(f); return ValueTask.CompletedTask; });
        right = new IsoTpChannel(new IsoTpOptions { TxId = 0x7E8, RxId = 0x7E0 }, (f, _) => { left.OnFrame(f); return ValueTask.CompletedTask; });
        Tester = left;
        _loop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                byte[] request;
                try
                {
                    request = await right.ReceiveAsync(TimeSpan.FromSeconds(1), _cts.Token);
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                Requests.Enqueue(request);
                foreach (byte[] message in answer(request)) await right.SendAsync(message);
            }
        });
    }

    public IsoTpChannel Tester { get; }

    public ConcurrentQueue<byte[]> Requests { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _loop;
        _cts.Dispose();
    }
}

public class Phase7FlashTests
{
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>Intel HEX data records with an extended linear address record first.</summary>
    internal static IEnumerable<string> IntelHex(uint address, byte[] data)
    {
        yield return Record(0x04, 0, [(byte)(address >> 24), (byte)(address >> 16)]);
        for (int i = 0; i < data.Length; i += 32)
        {
            yield return Record(0x00, (ushort)(address + i), data.AsSpan(i, Math.Min(32, data.Length - i)).ToArray());
        }
    }

    internal static string Record(byte type, ushort offset, byte[] bytes)
    {
        byte[] r = [(byte)bytes.Length, (byte)(offset >> 8), (byte)offset, type, .. bytes];
        byte sum = 0;
        foreach (byte b in r) sum += b;
        return ":" + Convert.ToHexString(r) + ((byte)-sum).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task SegmentsSharingASectorAreAllErasedBeforeAnyIsWritten()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();

        // Both in the 4 KB sector at 0x20000: erasing the second after writing the first would wipe the first.
        byte[] first = Enumerable.Range(0, 0x300).Select(i => (byte)(i * 3 + 1)).ToArray();
        byte[] second = Enumerable.Range(0, 0x200).Select(i => (byte)(i ^ 0x5A)).ToArray();
        Assert.Equal(0x20000 / DemoEcu.SectorSize, 0x20800 / DemoEcu.SectorSize);
        string hex = string.Join('\n', IntelHex(0x0002_0000, first).Concat(IntelHex(0x0002_0800, second))) + "\n:00000001FF";
        FirmwareImage image = FirmwareImage.ParseIntelHex(hex);
        Assert.Equal(2, image.Segments.Count);

        var steps = new List<string>();
        await new UdsFlasher(uds).FlashAsync(image, new FlashOptions { SeedKey = new SeedKeyAlgorithms.DemoSeedKey(), ResetAfter = false }, new SyncProgress<FlashProgress>(p => steps.Add(p.Step)));

        Assert.Equal(first, await uds.UploadAsync(0x0002_0000, (uint)first.Length));
        Assert.Equal(second, await uds.UploadAsync(0x0002_0800, (uint)second.Length));
        int lastErase = steps.FindLastIndex(s => s.StartsWith("Erase", StringComparison.Ordinal));
        int firstWrite = steps.FindIndex(s => s.StartsWith("Write", StringComparison.Ordinal));
        Assert.True(lastErase >= 0 && lastErase < firstWrite, string.Join(" | ", steps));
    }

    [Fact]
    public async Task AQuietBusIsUndoneWithoutAReset()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        var sent = new ConcurrentQueue<string>();
        uds.Exchanged += (_, e) => sent.Enqueue(UdsClient.Hex(e.Request));
        FirmwareImage image = FirmwareImage.FromBytes(0x30000, [1, 2, 3, 4]);

        await new UdsFlasher(uds).FlashAsync(image, new FlashOptions { QuietBus = true, SeedKey = new SeedKeyAlgorithms.DemoSeedKey(), ResetAfter = false });
        Assert.Contains("85 82", sent);
        Assert.Contains("28 83 01", sent);
        Assert.Equal(["28 80 01", "85 81"], sent.TakeLast(2));
    }

    [Fact]
    public async Task AFailedFlashUndoesTheQuietBusAndSaysWhetherMemoryChanged()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        var sent = new ConcurrentQueue<string>();
        uds.Exchanged += (_, e) => sent.Enqueue(UdsClient.Hex(e.Request));
        var flasher = new UdsFlasher(uds);

        // The wrong key: refused before anything is erased; no reset came, so the bus is woken up again.
        await Assert.ThrowsAsync<UdsNegativeResponseException>(() => flasher.FlashAsync(FirmwareImage.FromBytes(0x30000, [1]), new FlashOptions { QuietBus = true, SeedKey = new SeedKeyAlgorithms.SeedIsKey() }));
        Assert.False(flasher.MemoryChanged);
        Assert.Equal(["28 80 01", "85 81"], sent.TakeLast(2));

        // Outside the flash: the erase is refused, but it went out, so the ECU may have lost something.
        await Assert.ThrowsAsync<UdsNegativeResponseException>(() => flasher.FlashAsync(FirmwareImage.FromBytes(0x50000, [1]), new FlashOptions { SeedKey = new SeedKeyAlgorithms.DemoSeedKey() }));
        Assert.True(flasher.MemoryChanged);
    }

    [Fact]
    public async Task ACheckRoutineWithoutAStatusRecordPassesAndSaysSo()
    {
        await using var ecu = new ScriptedEcu(r => r[0] switch
        {
            0x34 => [[0x74, 0x20, 0x04, 0x02]],
            0x36 => [[0x76, r[1]]],
            0x37 => [[0x77]],
            0x31 => [[0x71, 0x01, r[2], r[3]]], // no status record
            _ => [[0x7F, r[0], 0x11]],
        });
        var uds = new UdsClient(ecu.Tester) { ResponseTimeout = TimeSpan.FromSeconds(5) };
        var steps = new List<string>();
        var options = new FlashOptions { ExtendedSessionFirst = false, Session = null, SecurityLevel = null, EraseRoutine = null, ResetAfter = false };
        await new UdsFlasher(uds).FlashAsync(FirmwareImage.FromBytes(0x1000, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]), options, new SyncProgress<FlashProgress>(p => steps.Add(p.Step)));
        Assert.Contains("Check programming dependencies: passed (no status record)", steps);
        Assert.Equal("Done", steps[^1]);
    }

    [Fact]
    public async Task ALateRepeatOfThePreviousBlockAnswerIsPassedOver()
    {
        await using var ecu = new ScriptedEcu(r => r[0] == 0x36 && r[1] == 2
            ? [[0x76, 0x01], [0x76, 0x02]] // the answer to block 1 once more, then the real one
            : [[(byte)(r[0] + 0x40), r[1]]]);
        var uds = new UdsClient(ecu.Tester) { ResponseTimeout = TimeSpan.FromSeconds(5) };
        Assert.Empty(await uds.TransferDataAsync(1, new byte[] { 0xAA }));
        Assert.Empty(await uds.TransferDataAsync(2, new byte[] { 0xBB }));

        // A different wrong block is still an error.
        await using var wrong = new ScriptedEcu(r => [[0x76, 0x07]]);
        await Assert.ThrowsAsync<InvalidDataException>(() => new UdsClient(wrong.Tester).TransferDataAsync(2, new byte[] { 0xBB }));
    }
}

public class Phase7FirmwareTests
{
    [Fact]
    public void IntelHexWithoutAnEndRecordIsRefused()
    {
        string data = Phase7FlashTests.Record(0x00, 0x0100, [1, 2, 3, 4]);
        FormatException ex = Assert.Throws<FormatException>(() => FirmwareImage.ParseIntelHex(data));
        Assert.Equal("The file ends without an end-of-file record: it may be cut off.", ex.Message);
        Assert.Single(FirmwareImage.ParseIntelHex(data + "\n:00000001FF").Segments);
    }

    [Fact]
    public void SRecordsWithoutATerminatorAreRefused()
    {
        const string data = "S107010001020304ED";
        FormatException ex = Assert.Throws<FormatException>(() => FirmwareImage.ParseSRecord(data));
        Assert.Contains("end-of-file record", ex.Message, StringComparison.Ordinal);
        Assert.Single(FirmwareImage.ParseSRecord(data + "\nS9030000FC").Segments);
        Assert.Single(FirmwareImage.ParseSRecord(data + "\nS804000000FB").Segments);
        Assert.Single(FirmwareImage.ParseSRecord(data + "\nS70500000000FA").Segments);
    }

    [Fact]
    public void AnSRecordCountMustMatchTheDataRecords()
    {
        const string data = "S107010001020304ED\nS107010405060708D9";
        Assert.Equal(8, FirmwareImage.ParseSRecord(data + "\nS5030002FA\nS9030000FC").TotalBytes);
        FormatException ex = Assert.Throws<FormatException>(() => FirmwareImage.ParseSRecord(data + "\nS5030003F9\nS9030000FC"));
        Assert.Contains("count record says 3", ex.Message, StringComparison.Ordinal);
        Assert.Equal(8, FirmwareImage.ParseSRecord(data + "\nS604000002F9\nS9030000FC").TotalBytes);
    }
}

public class Phase7IsoTpTests
{
    [Fact]
    public async Task P2CoversOnlyTheStartOfALongAnswer()
    {
        await using var bench = new DemoEcuBench();

        // We ask the ECU for 10 ms between consecutive frames: the 303-byte answer takes 43 × 10 ms, far beyond P2.
        var transport = bench.Add(new IsoTpChannel(new() { TxId = DemoEcu.RequestId, RxId = DemoEcu.ResponseId, SeparationTime = 10 }, bench.Send));
        var uds = new UdsClient(transport) { ResponseTimeout = TimeSpan.FromMilliseconds(150) };
        var clock = Stopwatch.StartNew();
        byte[] big = await uds.ReadDataAsync(0x0200);
        Assert.Equal(300, big.Length);
        Assert.True(clock.Elapsed > TimeSpan.FromMilliseconds(300), $"took only {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task AnAnswerThatStopsAfterItsFirstFrameBreaksOffAfterNcr()
    {
        var rx = new IsoTpChannel(new() { TxId = 0x7E0, RxId = 0x7E8, Timeout = TimeSpan.FromMilliseconds(100) }, (_, _) => ValueTask.CompletedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => rx.ReceiveStartedWithinAsync(TimeSpan.FromMilliseconds(50)));

        var clock = Stopwatch.StartNew();
        Task<byte[]> receive = rx.ReceiveStartedWithinAsync(TimeSpan.FromSeconds(5));
        rx.OnFrame(CanFrame.Classic(0x7E8, new byte[] { 0x10, 0x20, 0x62, 0x02, 0x00, 1, 2, 3 }));
        rx.OnFrame(CanFrame.Classic(0x7E8, new byte[] { 0x21, 4, 5, 6, 7, 8, 9, 10 }));
        IsoTpException ex = await Assert.ThrowsAsync<IsoTpException>(() => receive);
        Assert.Contains("broke off", ex.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task PacingByStminHonoursCancellation()
    {
        IsoTpChannel? left = null, right = null;
        left = new IsoTpChannel(new() { TxId = 1, RxId = 2 }, (f, _) => { right!.OnFrame(f); return ValueTask.CompletedTask; });
        right = new IsoTpChannel(new() { TxId = 2, RxId = 1, SeparationTime = 100 }, (f, _) => { left.OnFrame(f); return ValueTask.CompletedTask; });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var clock = Stopwatch.StartNew();

        // 60 consecutive frames 100 ms apart would take 6 s.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.SendAsync(new byte[420], cts.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task SubMillisecondStminStillPaces()
    {
        IsoTpChannel? left = null, right = null;
        left = new IsoTpChannel(new() { TxId = 1, RxId = 2 }, (f, _) => { right!.OnFrame(f); return ValueTask.CompletedTask; });
        right = new IsoTpChannel(new() { TxId = 2, RxId = 1, SeparationTime = 0xF5 }, (f, _) => { left.OnFrame(f); return ValueTask.CompletedTask; });
        byte[] message = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        var clock = Stopwatch.StartNew();
        await left.SendAsync(message);
        Assert.Equal(message, await right.ReceiveAsync(TimeSpan.FromSeconds(1)));

        // 28 consecutive frames, 500 µs apart: at least 13 ms.
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(13), $"took only {clock.Elapsed.TotalMilliseconds:0.0} ms");
    }
}

public class Phase7SeedKeyPluginTests
{
    private const string PluginSource = """
        using System;
        using CanToolBox.Diagnostics;

        namespace Plugins;

        public sealed class AddOne : ISeedKeyAlgorithm
        {
            public string Name => "Plug-in: add one";

            public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed)
            {
                byte[] key = seed.ToArray();
                for (int i = 0; i < key.Length; i++) key[i]++;
                return key;
            }
        }

        public sealed class ThrowsOnCreate : ISeedKeyAlgorithm
        {
            public ThrowsOnCreate() => throw new InvalidOperationException("constructor says no");

            public string Name => "never";

            public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed) => [];
        }

        public sealed class ThrowsOnName : ISeedKeyAlgorithm
        {
            public string Name => throw new NotSupportedException("name says no");

            public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed) => [];
        }
        """;

    private static void CompilePlugin(string path)
    {
        string[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        IEnumerable<MetadataReference> references = platform
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
            .Append(typeof(ISeedKeyAlgorithm).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => MetadataReference.CreateFromFile(p));
        CSharpCompilation compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(path),
            [CSharpSyntaxTree.ParseText(PluginSource)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void BrokenPluginsAreReportedAndTheGoodOnesStillLoad()
    {
        string folder = Path.Combine(Path.GetTempPath(), "seedkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            CompilePlugin(Path.Combine(folder, "Good.dll"));
            File.WriteAllText(Path.Combine(folder, "broken.dll"), "not a DLL");
            File.Copy(typeof(ISeedKeyAlgorithm).Assembly.Location, Path.Combine(folder, "CanToolBox.Diagnostics.dll")); // a stray copy of the contract

            var problems = new List<string>();
            IReadOnlyList<ISeedKeyAlgorithm> all = SeedKeyAlgorithms.Load(folder, problems);

            ISeedKeyAlgorithm plugin = Assert.Single(all.Skip(SeedKeyAlgorithms.BuiltIn.Count));
            Assert.Equal("Plug-in: add one", plugin.Name);
            Assert.Equal(new byte[] { 2, 3 }, plugin.ComputeKey(1, [1, 2]));
            Assert.Equal(3, problems.Count);
            Assert.Contains(problems, p => p.StartsWith("broken.dll", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("constructor says no", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("name says no", StringComparison.Ordinal));

            // Loaded from memory: the files are not locked.
            File.Delete(Path.Combine(folder, "Good.dll"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AMissingFolderGivesTheBuiltInsWithoutProblems()
    {
        var problems = new List<string>();
        Assert.Equal(SeedKeyAlgorithms.BuiltIn.Count, SeedKeyAlgorithms.Load(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N")), problems).Count);
        Assert.Empty(problems);
    }
}

public class Phase7CanOpenTests
{
    private const int Node = 5;

    /// <summary>A master whose SDO requests are answered at once by <paramref name="server"/> (null: no answer); every request is kept.</summary>
    private static CanOpenMaster Master(Func<byte[], byte[]?> server, ConcurrentQueue<byte[]> requests)
    {
        CanOpenMaster? master = null;
        master = new CanOpenMaster((f, _) =>
        {
            byte[] request = f.Data.ToArray();
            requests.Enqueue(request);
            if (server(request) is { } answer) master!.OnFrame(CanFrame.Classic(CanOpen.SdoResponseBase + Node, answer));
            return ValueTask.CompletedTask;
        });
        return master;
    }

    private static byte[] Frame(byte command, uint value = 0)
    {
        byte[] f = [command, 0x00, 0x20, 0x01, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), value);
        return f;
    }

    [Fact]
    public async Task ASegmentedUploadShorterThanAnnouncedIsAnError()
    {
        var requests = new ConcurrentQueue<byte[]>();
        using CanOpenMaster master = Master(r => (r[0] & 0xE0) switch
        {
            0x40 => Frame(0x41, 10), // segmented, 10 bytes announced
            0x60 => [(byte)((r[0] & 0x10) | (2 << 1) | 1), 1, 2, 3, 4, 5, 0, 0], // the last segment, with only 5 bytes
            _ => null,
        }, requests);
        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => master.UploadAsync(Node, 0x2000, 1));
        Assert.Contains("announced 10 bytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASegmentedDownloadWithABadToggleIsAborted()
    {
        var requests = new ConcurrentQueue<byte[]>();
        using CanOpenMaster master = Master(r => (r[0] & 0xE0) switch
        {
            0x20 => [0x60, 0x00, 0x20, 0x01, 0, 0, 0, 0],
            0x00 => [0x30, 0, 0, 0, 0, 0, 0, 0], // toggle 1 where 0 was due
            _ => null,
        }, requests);
        SdoAbortException ex = await Assert.ThrowsAsync<SdoAbortException>(() => master.DownloadAsync(Node, 0x2000, 1, new byte[20]));
        Assert.Equal(0x0503_0000u, ex.Code);
        byte[] abort = requests.Last();
        Assert.Equal(0x80, abort[0]);
        Assert.Equal(0x0503_0000u, BinaryPrimitives.ReadUInt32LittleEndian(abort.AsSpan(4)));
    }

    [Fact]
    public async Task ACancelledSegmentedDownloadIsAborted()
    {
        var requests = new ConcurrentQueue<byte[]>();
        using CanOpenMaster master = Master(r => (r[0] & 0xE0) == 0x20 ? [0x60, 0x00, 0x20, 0x01, 0, 0, 0, 0] : null, requests);
        master.SdoTimeout = TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.DownloadAsync(Node, 0x2000, 1, new byte[20], cts.Token));
        byte[] abort = requests.Last();
        Assert.Equal(0x80, abort[0]);
        Assert.Equal(0x0800_0000u, BinaryPrimitives.ReadUInt32LittleEndian(abort.AsSpan(4)));
    }
}

public class Phase7ObdTests
{
    [Fact]
    public async Task AnEcuThatSaysResponsePendingGetsLonger()
    {
        ObdClient? obd = null;
        obd = new ObdClient((f, ct) =>
        {
            if (f.Id == Obd.FunctionalRequestId)
            {
                _ = Task.Run(async () =>
                {
                    obd!.OnFrame(CanFrame.Classic(0x7E8, new byte[] { 0x03, 0x7F, 0x01, 0x78, 0, 0, 0, 0 }));
                    await Task.Delay(700);
                    obd.OnFrame(CanFrame.Classic(0x7E8, new byte[] { 0x04, 0x41, 0x0C, 0x1A, 0xF8, 0, 0, 0 }));
                });
            }

            return ValueTask.CompletedTask;
        });
        using (obd)
        {
            ObdValue value = Assert.Single(await obd.ReadPidAsync(0x0C));
            Assert.Equal(0x7E8u, value.EcuId);
            Assert.Equal(1726.0, value.Value);
        }
    }
}

public class Phase7J1939Tests
{
    private static readonly J1939Name Ours = J1939Name.Build(1, 1, 1);

    private static CanFrame Tp(uint pgn, byte source, byte destination, params byte[] data) =>
        CanFrame.Classic(J1939Id.Build(pgn, source, 7, destination), data, extended: true);

    /// <summary>A node at 0x20 whose sent frames are kept.</summary>
    private static (J1939Node Node, ConcurrentQueue<CanFrame> Sent, List<string> Problems) Node()
    {
        var sent = new ConcurrentQueue<CanFrame>();
        var node = new J1939Node((f, _) => { sent.Enqueue(f); return ValueTask.CompletedTask; }, Ours, 0x20);
        var problems = new List<string>();
        node.Problem += (_, p) => problems.Add(p);
        return (node, sent, problems);
    }

    private static IEnumerable<byte[]> Aborts(IEnumerable<CanFrame> frames) =>
        frames.Where(f => J1939Id.Pgn(f.Id) == J1939Node.TpConnectionPgn && f.Data.Span[0] == 255).Select(f => f.Data.ToArray());

    [Fact]
    public void ASizeThatDoesNotFitThePacketsIsRefused()
    {
        (J1939Node node, ConcurrentQueue<CanFrame> sent, List<string> problems) = Node();
        using (node)
        {
            node.OnFrame(Tp(J1939Node.TpConnectionPgn, 0x10, 0x20, 16, 100, 0, 3, 0xFF, 0x00, 0xEF, 0x00)); // RTS: 100 bytes in 3 packets
            Assert.Contains("do not fit 3 packets", Assert.Single(problems), StringComparison.Ordinal);
            Assert.Equal(250, Assert.Single(Aborts(sent))[1]);

            node.OnFrame(Tp(J1939Node.TpConnectionPgn, 0x10, 0xFF, 32, 0x00, 0x08, 255, 0xFF, 0x00, 0xFF, 0x00)); // BAM: 2048 bytes
            Assert.Contains("more than the 1785", problems[1], StringComparison.Ordinal);
            Assert.Single(Aborts(sent)); // nobody to tell about a BAM
        }
    }

    [Fact]
    public void ABadSequenceInAnRtsCtsTransferIsAborted()
    {
        (J1939Node node, ConcurrentQueue<CanFrame> sent, _) = Node();
        using (node)
        {
            node.OnFrame(Tp(J1939Node.TpConnectionPgn, 0x10, 0x20, 16, 20, 0, 3, 0xFF, 0x00, 0xEF, 0x00));
            node.OnFrame(Tp(J1939Node.TpDataPgn, 0x10, 0x20, 1, 1, 2, 3, 4, 5, 6, 7));
            node.OnFrame(Tp(J1939Node.TpDataPgn, 0x10, 0x20, 3, 1, 2, 3, 4, 5, 6, 7));
            Assert.Equal(7, Assert.Single(Aborts(sent))[1]);
        }
    }

    [Fact]
    public async Task AStaleTransferIsDroppedWhenTheNextFrameComes()
    {
        (J1939Node node, ConcurrentQueue<CanFrame> sent, List<string> problems) = Node();
        using (node)
        {
            node.OnFrame(Tp(J1939Node.TpConnectionPgn, 0x10, 0x20, 16, 20, 0, 3, 0xFF, 0x00, 0xEF, 0x00));
            await Task.Delay(J1939Node.T2 + TimeSpan.FromMilliseconds(150));
            node.OnFrame(Tp(J1939Node.TpDataPgn, 0x10, 0x20, 1, 1, 2, 3, 4, 5, 6, 7));
            Assert.Contains("timed out", Assert.Single(problems), StringComparison.Ordinal);
            Assert.Equal(3, Assert.Single(Aborts(sent))[1]);
        }
    }

    [Fact]
    public async Task ANodeThatLostItsAddressSaysCannotClaimAndSendsNothingElse()
    {
        J1939Node? weak = null, strong = null;
        var weakSent = new ConcurrentQueue<CanFrame>();
        weak = new J1939Node((f, _) => { weakSent.Enqueue(f); strong!.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(9, 9, 9), 0x80);
        strong = new J1939Node((f, _) => { weak.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(1, 1, 1), 0x80);
        using (weak)
        using (strong)
        {
            Assert.False(await weak.ClaimAddressAsync());
            weakSent.Clear();

            await Assert.ThrowsAsync<InvalidOperationException>(() => weak.RequestAsync(J1939Dm.Dm1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => weak.SendAsync(0xFF00, new byte[20]));
            Assert.Empty(weakSent);

            weak.OnFrame(CanFrame.Classic(J1939Id.Build(J1939Node.RequestPgn, 0x30, 6, J1939Node.Global), new byte[] { 0x00, 0xEE, 0x00 }, extended: true));
            CanFrame cannotClaim = Assert.Single(weakSent);
            Assert.Equal(J1939Node.AddressClaimPgn, J1939Id.Pgn(cannotClaim.Id));
            Assert.Equal(J1939Node.Null, J1939Id.SourceAddress(cannotClaim.Id));
        }
    }
}
