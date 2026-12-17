using System.Collections.Concurrent;
using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Tests;

public class IsoTpTests
{
    /// <summary>Two ISO-TP channels wired to each other, with every frame recorded.</summary>
    private static (IsoTpChannel A, IsoTpChannel B, ConcurrentQueue<CanFrame> Frames) Pair(IsoTpOptions a, IsoTpOptions b)
    {
        var frames = new ConcurrentQueue<CanFrame>();
        IsoTpChannel? left = null, right = null;
        left = new IsoTpChannel(a, (f, _) => { frames.Enqueue(f); right!.OnFrame(f); return ValueTask.CompletedTask; });
        right = new IsoTpChannel(b, (f, _) => { frames.Enqueue(f); left.OnFrame(f); return ValueTask.CompletedTask; });
        return (left, right, frames);
    }

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)(i * 7)).ToArray();

    [Fact]
    public async Task SingleFrameIsPadded()
    {
        (IsoTpChannel a, IsoTpChannel b, ConcurrentQueue<CanFrame> frames) = Pair(new() { TxId = 0x7E0, RxId = 0x7E8 }, new() { TxId = 0x7E8, RxId = 0x7E0 });
        await a.SendAsync(new byte[] { 0x22, 0xF1, 0x90 });
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x90 }, await b.ReceiveAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal("7E0#0322F190CCCCCCCC", CandumpText.Format(Assert.Single(frames)));
    }

    [Fact]
    public async Task MultiFrameWithBlockSizeAndSeparationTime()
    {
        (IsoTpChannel a, IsoTpChannel b, ConcurrentQueue<CanFrame> frames) = Pair(
            new() { TxId = 0x7E0, RxId = 0x7E8 },
            new() { TxId = 0x7E8, RxId = 0x7E0, BlockSize = 4, SeparationTime = 2 });
        byte[] message = Bytes(100);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await a.SendAsync(message);
        Assert.Equal(message, await b.ReceiveAsync(TimeSpan.FromSeconds(1)));

        // FF + 14 CFs, and a flow control before the first CF and after every 4 CFs: 1 + 3 more.
        Assert.Equal(15, frames.Count(f => f.Id == 0x7E0));
        Assert.Equal(4, frames.Count(f => f.Id == 0x7E8));
        Assert.Equal("7E0#106400070E151C23", CandumpText.Format(frames.First()));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(15), $"14 CFs with 2 ms between most of them took only {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task FdUsesLongFramesAndTheEscapes()
    {
        var fdA = new IsoTpOptions { TxId = 0x18DA10F1, RxId = 0x18DAF110, Extended = true, Fd = true, FrameLength = 64, MaxLength = 100_000 };
        var fdB = fdA with { TxId = 0x18DAF110, RxId = 0x18DA10F1 };
        (IsoTpChannel a, IsoTpChannel b, ConcurrentQueue<CanFrame> frames) = Pair(fdA, fdB);

        // 30 bytes: one FD single frame with the length in byte 1.
        await a.SendAsync(Bytes(30));
        Assert.Equal(Bytes(30), await b.ReceiveAsync(TimeSpan.FromSeconds(1)));
        CanFrame sf = Assert.Single(frames);
        Assert.Equal(FrameFormat.Fd, sf.Format);
        Assert.Equal(32, sf.Length);
        Assert.Equal(new byte[] { 0, 30 }, sf.Data[..2].ToArray());

        // 5000 bytes: first frame with the 32-bit length, then 63-byte consecutive frames.
        frames.Clear();
        await a.SendAsync(Bytes(5000));
        Assert.Equal(Bytes(5000), await b.ReceiveAsync(TimeSpan.FromSeconds(2)));
        CanFrame ff = frames.First();
        Assert.Equal(new byte[] { 0x10, 0, 0, 0, 0x13, 0x88 }, ff.Data[..6].ToArray());
        Assert.All(frames.Where(f => f.Id == 0x18DA10F1), f => Assert.True(Dlc.IsValidFdLength(f.Length)));
        Assert.Equal(1 + (int)Math.Ceiling((5000 - 58) / 63.0), frames.Count(f => f.Id == 0x18DA10F1));
    }

    [Fact]
    public async Task TooLongIsRefusedAndSilenceTimesOut()
    {
        (IsoTpChannel a, _, _) = Pair(new() { TxId = 1, RxId = 2 }, new() { TxId = 2, RxId = 1, MaxLength = 50 });
        IsoTpException tooLong = await Assert.ThrowsAsync<IsoTpException>(() => a.SendAsync(Bytes(51)));
        Assert.Contains("too long", tooLong.Message, StringComparison.Ordinal);

        var alone = new IsoTpChannel(new() { TxId = 1, RxId = 2, Timeout = TimeSpan.FromMilliseconds(100) }, (_, _) => ValueTask.CompletedTask);
        IsoTpException silence = await Assert.ThrowsAsync<IsoTpException>(() => alone.SendAsync(Bytes(20)));
        Assert.Contains("No flow control", silence.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<TimeoutException>(() => alone.ReceiveAsync(TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public void WrongSequenceDropsTheMessage()
    {
        var problems = new List<string>();
        var rx = new IsoTpChannel(new() { TxId = 0x7E8, RxId = 0x7E0 }, (_, _) => ValueTask.CompletedTask);
        rx.Problem += (_, p) => problems.Add(p);
        rx.OnFrame(CanFrame.Classic(0x7E0, new byte[] { 0x10, 0x10, 1, 2, 3, 4, 5, 6 }));
        rx.OnFrame(CanFrame.Classic(0x7E0, new byte[] { 0x22, 7, 8, 9, 10, 11, 12, 13 }));
        Assert.Contains("Consecutive frame 2", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Fact]
    public void SeparationTimeValues()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(20), IsoTpChannel.SeparationTime(20));
        Assert.Equal(TimeSpan.FromMicroseconds(300), IsoTpChannel.SeparationTime(0xF3));
        Assert.Equal(TimeSpan.FromMilliseconds(127), IsoTpChannel.SeparationTime(0x80));
    }
}

/// <summary>A tester node and the demo ECU on a private virtual bus.</summary>
internal sealed class DemoEcuBench : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private readonly List<IFrameSink> _sinks = [];
    private readonly DemoEcu _ecu;

    public DemoEcuBench()
    {
        var bus = new VirtualBus("diag-" + Guid.NewGuid().ToString("N"));
        Tester = new VirtualChannel(bus, new DeviceInfo("virtual", "tester", "Tester", new AdapterCapabilities { SupportsFd = true }), new BusConfig { FdEnabled = true });
        _ecu = new DemoEcu(new VirtualChannel(bus, new DeviceInfo("virtual", "ecu", "ECU", new AdapterCapabilities { SupportsFd = true }), new BusConfig { FdEnabled = true, ReceiveOwnMessages = false }));
        _pump = Task.Run(async () =>
        {
            await foreach (CanFrame f in Tester.Received.ReadAllAsync(_cts.Token))
            {
                Frames.Enqueue(f);
                lock (_sinks)
                {
                    foreach (IFrameSink s in _sinks) s.OnFrame(f);
                }
            }
        });
    }

    public VirtualChannel Tester { get; }

    public ConcurrentQueue<CanFrame> Frames { get; } = new();

    public FrameSender Send => (f, ct) => Tester.SendAsync(f, ct);

    public T Add<T>(T sink)
        where T : IFrameSink
    {
        lock (_sinks) _sinks.Add(sink);
        return sink;
    }

    /// <summary>
    /// A UDS client for the demo ECU. The answer window and the wait for each consecutive frame are longer than the
    /// 1 s defaults: slow CI runners have missed both.
    /// </summary>
    public UdsClient Uds() => new(Add(new IsoTpChannel(new() { TxId = DemoEcu.RequestId, RxId = DemoEcu.ResponseId, Timeout = TimeSpan.FromSeconds(5) }, Send))) { ResponseTimeout = TimeSpan.FromSeconds(5) };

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

        await _ecu.DisposeAsync();
        await Tester.DisposeAsync();
    }
}

public class UdsTests
{
    [Fact]
    public async Task ReadsDidsIncludingMultiFrameOnes()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        Assert.Equal(DemoEcu.Vin, Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF190)));
        byte[] big = await uds.ReadDataAsync(0x0200);
        Assert.Equal(300, big.Length);
        Assert.Equal(299 & 0xFF, big[299]);
        UdsNegativeResponseException unknown = await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.ReadDataAsync(0x1234));
        Assert.Equal(0x31, unknown.Code);
        Assert.Contains("requestOutOfRange", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionsSecurityAndWriting()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        var log = new List<UdsExchange>();
        uds.Exchanged += (_, e) => log.Add(e);

        Assert.Equal(0x7F, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RequestSeedAsync(1))).Code); // not in the default session
        (TimeSpan P2, TimeSpan P2Star)? timing = await uds.StartSessionAsync(3);
        Assert.Equal((TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)), timing);
        Assert.Equal(0x33, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.WriteDataAsync(0xF198, Encoding.ASCII.GetBytes("GARAGE0002")))).Code);

        Assert.Equal(0x35, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.UnlockAsync(1, new SeedKeyAlgorithms.SeedIsKey()))).Code);
        Assert.True(await uds.UnlockAsync(1, new SeedKeyAlgorithms.DemoSeedKey()));
        Assert.False(await uds.UnlockAsync(1, new SeedKeyAlgorithms.DemoSeedKey())); // already unlocked: zero seed

        await uds.WriteDataAsync(0xF198, Encoding.ASCII.GetBytes("GARAGE0002"));
        Assert.Equal("GARAGE0002", Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF198)));
        Assert.Empty(await uds.TesterPresentAsync());
        Assert.Equal(new byte[] { 3 }, await uds.ReadDataAsync(0xF186));

        await uds.ResetAsync();
        Assert.Equal(new byte[] { 1 }, await uds.ReadDataAsync(0xF186));
        Assert.Contains(log, e => e.Response is [0x7F, 0x27, 0x35]);
    }

    [Fact]
    public async Task DtcsAndARoutineWithResponsePending()
    {
        await using var bench = new DemoEcuBench();
        UdsClient uds = bench.Uds();
        (byte availability, IReadOnlyList<UdsDtc> dtcs) = await uds.ReadDtcsAsync();
        Assert.Equal(0xAF, availability);
        Assert.Equal(["P0301-00", "U0100-00", "C1234-00"], dtcs.Select(d => d.Name));
        Assert.True(dtcs[0].Confirmed && dtcs[0].WarningIndicator);
        Assert.Equal(["P0301-00"], (await uds.ReadDtcsAsync(0x80)).Dtcs.Select(d => d.Name));

        await uds.StartSessionAsync(3);
        Assert.Equal(0x24, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.RoutineAsync(3, 0x0202))).Code);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(new byte[] { 0x00 }, await uds.RoutineAsync(1, 0x0202)); // the ECU says "pending" first, then answers after 300 ms
        Assert.True(clock.ElapsedMilliseconds >= 250);
        Assert.Equal(new byte[] { 0x00, 0x01 }, await uds.RoutineAsync(3, 0x0202));

        await uds.ClearDtcsAsync();
        Assert.Empty((await uds.ReadDtcsAsync()).Dtcs);
    }

    [Fact]
    public async Task NoAnswerTimesOut()
    {
        var silent = new IsoTpChannel(new() { TxId = 0x7E1, RxId = 0x7E9 }, (_, _) => ValueTask.CompletedTask);
        var uds = new UdsClient(silent) { ResponseTimeout = TimeSpan.FromMilliseconds(50) };
        UdsExchange? logged = null;
        uds.Exchanged += (_, e) => logged = e;
        await Assert.ThrowsAsync<TimeoutException>(() => uds.ReadDataAsync(0xF190));
        Assert.NotNull(logged?.Error);
    }

    [Fact]
    public void Helpers()
    {
        Assert.Equal("22 F1 90", UdsClient.Hex([0x22, 0xF1, 0x90]));
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x90 }, UdsClient.ParseHex("0x22, 0xF1 90"));
        Assert.Throws<FormatException>(() => UdsClient.ParseHex("2"));
        Assert.Equal("VIN12", UdsClient.AsText("VIN12\0\0"u8));
        Assert.Null(UdsClient.AsText([0x01, 0x02]));
        Assert.Equal(new byte[] { 0xF0, 0xE8 }, new SeedKeyAlgorithms.DemoSeedKey().ComputeKey(1, [0x2E, 0x22]));
        Assert.Contains("testFailed", new UdsDtc(0x030100, 0x09).StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginFolderWithoutDllsGivesTheBuiltIns()
    {
        string folder = Path.Combine(Path.GetTempPath(), "seedkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "broken.dll"), "not a DLL");
            var problems = new List<string>();
            IReadOnlyList<ISeedKeyAlgorithm> all = SeedKeyAlgorithms.Load(folder, problems);
            Assert.Equal(SeedKeyAlgorithms.BuiltIn.Count, all.Count);
            Assert.Contains("broken.dll", Assert.Single(problems), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

public class ObdTests
{
    [Fact]
    public async Task AsksEveryEcu()
    {
        await using var bench = new DemoEcuBench();
        using ObdClient obd = bench.Add(new ObdClient(bench.Send));
        obd.Window = TimeSpan.FromSeconds(1); // the default 300 ms is too short on a busy CI runner

        Assert.Equal(DemoEcu.Vin, await obd.ReadVinAsync()); // 20 bytes: multi-frame with flow control from us

        IReadOnlyDictionary<uint, IReadOnlyList<byte>> supported = await obd.SupportedPidsAsync();
        Assert.Contains((byte)0x0C, supported[0x7E8]);
        Assert.Contains((byte)0x46, supported[0x7E8]); // reached through PIDs 20 and 40
        Assert.Equal([0x0D], supported[0x7E9]);

        IReadOnlyList<ObdValue> speed = await obd.ReadPidAsync(0x0D);
        Assert.Equal([0x7E8u, 0x7E9u], speed.Select(v => v.EcuId).Order());
        Assert.All(speed, v => Assert.EndsWith("km/h", v.Text, StringComparison.Ordinal));
        ObdValue rpm = Assert.Single(await obd.ReadPidAsync(0x0C));
        Assert.InRange(rpm.Value!.Value, 500, 3500);
        Assert.Equal("MIL on, 2 DTCs", Assert.Single(await obd.ReadPidAsync(0x01)).Text);

        Assert.Equal(2800, Assert.Single(await obd.ReadFreezeFrameAsync(0x0C)).Value);
        Assert.Equal(["P0301", "P0700", "U0100"], (await obd.ReadDtcsAsync()).Select(d => d.Dtc).Order());
        Assert.Equal(["P0301", "C1234"], (await obd.ReadDtcsAsync(0x07)).Select(d => d.Dtc)); // P0301 is confirmed and still pending
        Assert.Equal(2, (await obd.ClearDtcsAsync()).Count);
        Assert.Empty(await obd.ReadDtcsAsync(0x07));
    }

    [Fact]
    public void DtcText()
    {
        Assert.Equal("P0301", Obd.FormatDtc(0x0301));
        Assert.Equal("U0100", Obd.FormatDtc(0xC100));
        Assert.Equal("B1A2F", Obd.FormatDtc(0x9A2F));
        Assert.Equal(0x9A2F, Obd.ParseDtc("b1a2f"));
        Assert.Equal([0x01, 0x0C, 0x20], Obd.SupportedPids(0, Obd.SupportedBitmap(0, [0x01, 0x0C, 0x20])));
    }
}

public class J1939Tests
{
    [Fact]
    public void NameAndDtcCoding()
    {
        J1939Name name = J1939Name.Build(12345, 0x7FF, function: 0x81, industryGroup: 2, arbitraryAddressCapable: true, ecuInstance: 5);
        J1939Name back = J1939Name.FromBytes(name.ToBytes());
        Assert.Equal((12345u, (ushort)0x7FF, (byte)0x81, (byte)2, true, (byte)5), (back.IdentityNumber, back.ManufacturerCode, back.Function, back.IndustryGroup, back.ArbitraryAddressCapable, back.EcuInstance));

        var dtc = new J1939Dtc(524287, 31, 126, false);
        J1939DiagnosticMessage parsed = J1939Dm.Parse(J1939Dm.Build(0x04, [dtc, new(110, 0, 3, false)]));
        Assert.Equal([dtc, new(110, 0, 3, false)], parsed.Dtcs);
        Assert.Equal("amber warning", parsed.LampText);
        Assert.Empty(J1939Dm.Parse(J1939Dm.Build(0, [])).Dtcs);
    }

    [Fact]
    public async Task ClaimsDm1Dm2AndTransportProtocol()
    {
        await using var bench = new DemoEcuBench();
        using J1939Node tester = bench.Add(new J1939Node(bench.Send, J1939Name.Build(1, 0x7FF, 0xF9), 0xF9));
        Assert.True(await tester.ClaimAddressAsync());
        await tester.RequestAddressClaimsAsync();

        // DM1 every second with two codes: 10 bytes, so a BAM.
        J1939Message dm1 = await tester.ReceiveAsync(J1939Dm.Dm1, DemoEcu.J1939Address, TimeSpan.FromSeconds(3));
        Assert.True(dm1.Transported);
        Assert.Equal([110u, 100u], J1939Dm.Parse(dm1.Data).Dtcs.Select(d => d.Spn));
        Assert.Equal(DemoEcu.J1939EngineName, tester.Claims[DemoEcu.J1939Address]);

        var dm2 = await tester.RequestDiagnosticsAsync(J1939Dm.Dm2, DemoEcu.J1939Address, TimeSpan.FromSeconds(1));
        Assert.Equal(190u, Assert.Single(Assert.Single(dm2).Message.Dtcs).Spn);

        // The VIN to us alone: RTS/CTS.
        tester.DiscardReceived();
        await tester.RequestAsync(0xFEEC, DemoEcu.J1939Address);
        J1939Message vin = await tester.ReceiveAsync(0xFEEC, DemoEcu.J1939Address, TimeSpan.FromSeconds(2));
        Assert.Equal(DemoEcu.Vin + "*", Encoding.ASCII.GetString(vin.Data));
        Assert.Contains(bench.Frames, f => f.Id == J1939Id.Build(J1939Node.TpConnectionPgn, DemoEcu.J1939Address, 7, 0xF9) && f.Data.Span[0] == 16); // request to send
    }

    [Fact]
    public async Task SendsLongMessagesBothWays()
    {
        var frames = new ConcurrentQueue<CanFrame>();
        J1939Node? a = null, b = null;
        a = new J1939Node((f, _) => { frames.Enqueue(f); b!.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(1, 1, 1), 0x10) { BamGap = TimeSpan.FromMilliseconds(1) };
        b = new J1939Node((f, _) => { frames.Enqueue(f); a.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(2, 1, 1), 0x20);
        byte[] data = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();

        await a.SendAsync(0xFF00, data);
        Assert.Equal(data, (await b.ReceiveAsync(0xFF00, 0x10, TimeSpan.FromSeconds(1))).Data);
        await a.SendAsync(0xEF00, data, destination: 0x20);
        J1939Message direct = await b.ReceiveAsync(0xEF00, 0x10, TimeSpan.FromSeconds(1));
        Assert.Equal(data, direct.Data);
        Assert.Equal(0x20, direct.Destination);
    }

    [Fact]
    public async Task LowerNameWinsTheAddress()
    {
        J1939Node? weak = null, strong = null;
        weak = new J1939Node((f, _) => { strong!.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(9, 9, 9), 0x80);
        strong = new J1939Node((f, _) => { weak.OnFrame(f); return ValueTask.CompletedTask; }, J1939Name.Build(1, 1, 1), 0x80);
        Assert.False(await weak.ClaimAddressAsync()); // the strong node answers with its own claim, and the weak one gives up
        Assert.Equal(J1939Node.Null, weak.Address);
        Assert.Equal(0x80, strong.Address);
    }
}
