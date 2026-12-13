using System.Threading.Channels;
using CanToolBox.Adapters.GsUsb;
using CanToolBox.Adapters.Pcan;
using CanToolBox.Adapters.Vector;
using CanToolBox.Adapters.Virtual;
using CanToolBox.App.Health;
using CanToolBox.Core;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

/// <summary>Error frames: the shared payload, and what each adapter's report turns into.</summary>
public class CanErrorInfoTests
{
    [Fact]
    public void PayloadRoundTrips()
    {
        var info = new CanErrorInfo(CanErrorType.Stuff, CanErrorPosition.Data, Transmitting: false, TransmitErrorCounter: 3, ReceiveErrorCounter: 130);
        CanFrame frame = info.ToFrame();
        Assert.True(frame.IsError);
        Assert.Equal(8, frame.Length);
        Assert.Equal(info, CanErrorInfo.FromFrame(frame));
        Assert.Equal(CanFrameField.Data, info.Field);
        Assert.Equal("Stuff error in data field, receiving, TEC 3, REC 130", info.ToString());
        Assert.Equal("ERROR Stuff error in data field, receiving, TEC 3, REC 130", frame.ToString());

        var bare = new CanErrorInfo(CanErrorType.Ack);
        Assert.Equal(bare, CanErrorInfo.FromFrame(bare.ToFrame()));
        Assert.Equal("ACK error", bare.ToString());
    }

    [Fact]
    public void ForeignPayloadsAreUnknown()
    {
        Assert.Equal(CanErrorType.Unknown, CanErrorInfo.FromFrame(CanFrame.ErrorFrame())!.Value.Type);
        Assert.Equal(CanErrorType.Unknown, CanErrorInfo.FromFrame(CanFrame.ErrorFrame(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }))!.Value.Type);
        Assert.Equal("01 02", CanErrorInfo.Describe(CanFrame.ErrorFrame(new byte[] { 1, 2 })));
        Assert.Equal("Unknown error", CanErrorInfo.Describe(CanFrame.ErrorFrame()));
        Assert.Null(CanErrorInfo.FromFrame(CanFrame.Classic(0x100, new byte[] { 1 })));
        Assert.Null(CanErrorInfo.FromFrame(CanFrame.LinErrorFrame(0x20, LinError.Checksum)));
    }

    [Fact]
    public void SocketCanErrors()
    {
        // CAN_ERR_PROT | CAN_ERR_CNT: stuff error while sending, in the data field, TEC 8, REC 0
        CanErrorInfo stuff = CanErrorInfo.FromSocketCan(0x008 | 0x200, new byte[] { 0, 0, 0x04 | 0x80, 0x0A, 0, 0, 8, 0 });
        Assert.Equal(new CanErrorInfo(CanErrorType.Stuff, CanErrorPosition.Data, true, 8, 0), stuff);

        // CAN_ERR_ACK alone: an ACK error at the ACK slot while sending
        CanErrorInfo ack = CanErrorInfo.FromSocketCan(0x020, new byte[8]);
        Assert.Equal(CanErrorType.Ack, ack.Type);
        Assert.Equal(CanErrorPosition.AckSlot, ack.Position);
        Assert.True(ack.Transmitting);
        Assert.Null(ack.TransmitErrorCounter);

        // No type but the CRC sequence as the location: a CRC error
        Assert.Equal(CanErrorType.Crc, CanErrorInfo.FromSocketCan(0x008, new byte[] { 0, 0, 0, 0x08, 0, 0, 0, 0 }).Type);
        Assert.Equal(CanErrorType.Bit0, CanErrorInfo.FromSocketCan(0x008, new byte[] { 0, 0, 0x08, 0x02, 0, 0, 0, 0 }).Type);
        Assert.Equal(CanErrorType.Form, CanErrorInfo.FromSocketCan(0x008, new byte[] { 0, 0, 0x02, 0x18, 0, 0, 0, 0 }).Type);
    }

    [Fact]
    public void AdaptersSendTheSharedPayload()
    {
        (CanFrame? frame, _, _, _) = GsUsbProtocol.DecodeError(GsUsbProtocol.ErrProt | GsUsbProtocol.ErrBusError, new byte[] { 0, 0, 0x04, 0x0A, 0, 0, 0, 0 });
        Assert.Equal(CanErrorType.Stuff, CanErrorInfo.FromFrame(frame!)!.Value.Type);

        // PCAN: the ID is the type (4 = stuff), then direction (1 = receiving), position, REC, TEC
        CanFrame pcan = PcanChannel.MapMessage(4, PcanNative.MsgErrFrame, 4, new byte[] { 1, 0x0A, 9, 2, 0, 0, 0, 0 }, false);
        Assert.Equal(new CanErrorInfo(CanErrorType.Stuff, CanErrorPosition.Data, false, 2, 9), CanErrorInfo.FromFrame(pcan));
        Assert.Equal(CanErrorType.Bit, CanErrorInfo.FromPcan(1, new byte[] { 0, 0x02, 0, 0 }).Type);
        Assert.True(CanErrorInfo.FromPcan(1, new byte[] { 0, 0x02, 0, 0 }).Transmitting);

        CanFrame vector = VectorChannel.FromRxEvent(new VectorNative.CanRxEvent { Tag = VectorNative.TagRxError, ErrorCode = 5 })!;
        Assert.Equal(CanErrorType.Crc, CanErrorInfo.FromFrame(vector)!.Value.Type);
        Assert.Equal(CanErrorType.Ack, CanErrorInfo.FromVector(7).Type);
    }

    [Fact]
    public void PositionsBelongToFields()
    {
        Assert.Equal(CanFrameField.Arbitration, CanErrorInfo.FieldOf(CanErrorPosition.Id12To5));
        Assert.Equal(CanFrameField.Control, CanErrorInfo.FieldOf(CanErrorPosition.Dlc));
        Assert.Equal(CanFrameField.Crc, CanErrorInfo.FieldOf(CanErrorPosition.CrcDelimiter));
        Assert.Equal(CanFrameField.Ack, CanErrorInfo.FieldOf(CanErrorPosition.AckDelimiter));
        Assert.Equal(CanFrameField.EndOfFrame, CanErrorInfo.FieldOf(CanErrorPosition.Intermission));
        Assert.Equal(CanFrameField.ErrorOrOverload, CanErrorInfo.FieldOf(CanErrorPosition.OverloadFlag));
        Assert.Equal(CanFrameField.Unknown, CanErrorInfo.FieldOf(CanErrorPosition.Unknown));
    }

    [Fact]
    public void LogsKeepTheDecodedError()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CanFrame error = new CanErrorInfo(CanErrorType.Form, CanErrorPosition.CrcDelimiter, false, null, 17).ToFrame() with { TimestampNs = 1_000_000 };
            foreach (string ext in new[] { ".blf", ".mf4", ".csv" })
            {
                string path = Path.Combine(dir, "e" + ext);
                using (ILogWriter w = LogFormats.CreateWriter(path, new LogWriterOptions(DateTimeOffset.Now, 0))) w.Write(error);
                CanFrame back = Assert.Single(LogFormats.ReadFrames(path));
                Assert.Equal(CanErrorInfo.FromFrame(error), CanErrorInfo.FromFrame(back));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>Bus health: error breakdowns, the one-second history, load and states.</summary>
public class BusHealthMonitorTests
{
    private const long S = 1_000_000_000;

    private static CanFrame Data(long ns, int channel = 1) => CanFrame.Classic(0x100, new byte[8]) with { TimestampNs = ns, Channel = channel };

    private static CanFrame Error(long ns, CanErrorType type, CanErrorPosition position, bool? tx = false, int? rec = null) =>
        new CanErrorInfo(type, position, tx, null, rec).ToFrame() with { TimestampNs = ns };

    [Fact]
    public void CountsErrorsByTypeFieldAndDirection()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.OnFrame(Data(0));
        m.OnFrame(Data(S / 2));
        m.OnFrame(Error(S / 4, CanErrorType.Stuff, CanErrorPosition.Data));
        m.OnFrame(Error(S / 3, CanErrorType.Stuff, CanErrorPosition.Id28To21));
        m.OnFrame(Error(S / 2, CanErrorType.Ack, CanErrorPosition.AckSlot, tx: true));
        m.OnFrame(CanFrame.ErrorFrame() with { TimestampNs = S / 2 });
        m.OnFrame(CanFrame.LinErrorFrame(0x20, LinError.NoResponse) with { TimestampNs = S / 2 });
        m.OnFrame(Data(S / 2) with { Direction = FrameDirection.Tx }); // not on the bus yet: ignored
        m.Finish();

        ChannelHealth h = m.Report(1)!;
        Assert.Equal(2, h.Frames);
        Assert.Equal(4, h.ErrorFrames);
        Assert.Equal(1, h.LinErrors);
        Assert.Equal(2, h.ByType[CanErrorType.Stuff]);
        Assert.Equal(1, h.ByType[CanErrorType.Ack]);
        Assert.Equal(1, h.ByType[CanErrorType.Unknown]);
        Assert.Equal(1, h.ByField[CanFrameField.Data]);
        Assert.Equal(1, h.ByField[CanFrameField.Arbitration]);
        Assert.Equal(1, h.ByField[CanFrameField.Ack]);
        Assert.Equal(1, h.WhileSending);
        Assert.Equal(2, h.WhileReceiving);
        Assert.Equal(5, h.PeakErrorsPerSecond);
        Assert.Equal(4.0 / 6, h.ErrorRate, 6);
        Assert.Equal(5, m.RecentErrors().Count);
        Assert.Equal(5, m.RecentErrors(1).Count);
        Assert.Empty(m.RecentErrors(2));
        Assert.Null(m.Report(2));
    }

    [Fact]
    public void HistoryHasASampleForEverySecondIncludingQuietOnes()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 125_000, 125_000);
        // 100 eight-byte frames in second 0, none in seconds 1 and 2, 10 in second 3
        for (int i = 0; i < 100; i++) m.OnFrame(Data(i * 5_000_000L));
        for (int i = 0; i < 10; i++) m.OnFrame(Data((3 * S) + (i * 1_000_000L)));
        m.OnFrame(Error((3 * S) + 500_000_000, CanErrorType.Form, CanErrorPosition.EndOfFrame));
        m.Finish();

        ChannelHealth h = m.Report(1)!;
        Assert.Equal(4, h.History.Count);
        Assert.Equal([100, 0, 0, 10], h.History.Select(s => s.Frames));
        Assert.Equal([0, 0, 0, 1], h.History.Select(s => s.Errors));
        Assert.Equal([0, S, 2 * S, 3 * S], h.History.Select(s => s.TimeNs));
        double first = h.History[0].Load!.Value;
        Assert.Equal(100 * FrameBitCounter.Count(Data(0)).Seconds(125_000, 125_000), first, 9);
        Assert.Equal(0, h.History[1].Load);
        Assert.Equal(first, h.PeakLoad);
        Assert.Equal(h.History.Average(s => s.Load!.Value), h.AverageLoad!.Value, 9);
        Assert.Equal(4, h.CompletedSeconds);
    }

    [Fact]
    public void WithoutABitrateTheLoadIsUnknown()
    {
        var m = new BusHealthMonitor();
        m.OnFrame(Data(0, channel: 3));
        m.Finish();
        ChannelHealth h = m.Report(3)!;
        Assert.Null(h.History[0].Load);
        Assert.Null(h.PeakLoad);
        Assert.Null(h.AverageLoad);
    }

    [Fact]
    public void KeepsOnlyTheNewestHistory()
    {
        var m = new BusHealthMonitor(historySeconds: 10, recentErrors: 3);
        for (int i = 0; i < 30; i++) m.OnFrame(Error(i * S, CanErrorType.Bit, CanErrorPosition.Unknown));
        m.OnFrame(Data(1000 * S)); // a long gap is not filled beyond the history length
        m.Finish();
        ChannelHealth h = m.Report(1)!;
        Assert.Equal(10, h.History.Count);
        Assert.Equal(1000 * S, h.History[^1].TimeNs);
        Assert.Equal(30, h.ErrorFrames);
        Assert.Equal(3, m.RecentErrors().Count);
    }

    [Fact]
    public void TicksCloseQuietSecondsLive()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.Tick(10 * S); // starts the clock at the second that ended a grace period ago
        m.OnFrame(Data((9 * S) + 900_000_000)); // late, for a second not yet closed
        m.Tick((10 * S) + BusHealthMonitor.GraceNs - 1);
        Assert.Empty(m.Report(1)!.History);
        m.Tick((12 * S) + BusHealthMonitor.GraceNs);
        ChannelHealth h = m.Report(1)!;
        Assert.Equal([9 * S, 10 * S, 11 * S], h.History.Select(s => s.TimeNs));
        Assert.Equal([1, 0, 0], h.History.Select(s => s.Frames));

        m.EndChannel(1);
        m.Tick(20 * S); // ended: no more seconds
        Assert.Equal(4, m.Report(1)!.History.Count);
    }

    [Fact]
    public void TracksStatesAndCounters()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.OnFrame(Data(0));
        m.UpdateStatus(1, new BusStatus(BusState.ErrorActive, 0, 0, 0, 0));
        m.UpdateStatus(1, new BusStatus(BusState.ErrorPassive, 130, 4, 0, 0));
        m.UpdateStatus(1, new BusStatus(BusState.BusOff, 256, 4, 0, 0));
        m.UpdateStatus(1, new BusStatus(BusState.ErrorActive, 0, 0, 0, 0));
        m.OnFrame(Data(S));
        m.UpdateStatus(1, new BusStatus(BusState.ErrorWarning, 100, 0, 0, 0));
        m.OnFrame(Error(S + 1, CanErrorType.Bit, CanErrorPosition.Unknown, rec: 7)); // counters inside error frames count too
        m.Finish();

        ChannelHealth h = m.Report(1)!;
        Assert.Equal(1, h.BusOffCount);
        Assert.Equal(1, h.ErrorPassiveCount);
        Assert.Equal(BusState.BusOff, h.WorstState);
        Assert.Equal(BusState.ErrorWarning, h.State);
        Assert.Equal(256, h.MaxTransmitErrorCounter);
        Assert.Equal(7, h.MaxReceiveErrorCounter);
        Assert.Equal(100, h.TransmitErrorCounter);
        Assert.Equal(7, h.ReceiveErrorCounter);
        Assert.Equal(BusState.BusOff, h.History[0].State);
        Assert.Equal(256, h.History[0].TransmitErrorCounter);
        Assert.Equal(BusState.ErrorWarning, h.History[1].State);
        Assert.Equal(100, h.History[1].TransmitErrorCounter);
        Assert.Equal(7, h.History[1].ReceiveErrorCounter);
    }

    [Fact]
    public void ResetKeepsOpenChannelsAndForgetsEndedOnes()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.SetBitrates(2, 250_000, 250_000);
        m.OnFrame(Data(0));
        m.OnFrame(Data(0, channel: 2));
        m.EndChannel(2);
        long before = m.Version;
        m.Reset();
        Assert.True(m.Version > before);
        Assert.Equal([1], m.Channels);
        Assert.Equal(0, m.Report(1)!.Frames);
        Assert.Empty(m.RecentErrors());
        m.OnFrame(Data(5 * S));
        m.Finish();
        Assert.NotNull(m.Report(1)!.PeakLoad); // the bitrate survived
    }

    [Fact]
    public void ReportsAsTextAndCsv()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.OnFrame(Data(0));
        m.OnFrame(Error(1, CanErrorType.Crc, CanErrorPosition.CrcSequence));
        m.UpdateStatus(1, new BusStatus(BusState.ErrorActive, 0, 1, 0, 0));
        m.OnFrame(Data(S));
        m.Finish();
        ChannelHealth h = m.Report(1)!;

        string summary = HealthReport.Summary(h);
        Assert.Contains("Channel 1: 2 frames, 1 error frames", summary, StringComparison.Ordinal);
        Assert.Contains("CRC error 1", summary, StringComparison.Ordinal);
        Assert.Contains("Where: CRC 1", summary, StringComparison.Ordinal);
        Assert.Contains("Highest TEC 0, REC 1", summary, StringComparison.Ordinal);

        var csv = new StringWriter();
        HealthReport.WriteHistoryCsv(csv, [h]);
        string[] lines = csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(HealthReport.CsvHeader, lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("1,0,", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",1,1,0,1,ErrorActive", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("1,1,", lines[2], StringComparison.Ordinal);
    }
}

/// <summary>The virtual bus at different bitrates, and the receive error counter it keeps.</summary>
public class VirtualBitrateTests
{
    private static async Task<CanFrame> NextAsync(IBusChannel channel)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await channel.Received.ReadAsync(cts.Token);
    }

    [Fact]
    public async Task AWrongBitrateGivesErrorsAndRaisesRec()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        IReadOnlyList<DeviceInfo> devices = await adapter.EnumerateAsync();
        await using IBusChannel fast = await adapter.OpenAsync(devices.Single(d => d.DeviceId == "1"), new BusConfig { NominalBitrate = 500_000 });
        await using IBusChannel slow = await adapter.OpenAsync(devices.Single(d => d.DeviceId == "2"), new BusConfig { NominalBitrate = 250_000, Channel = 2 });

        for (int i = 0; i < 100; i++) await fast.SendAsync(CanFrame.Classic(0x100, new byte[] { 1 }));
        CanFrame first = await NextAsync(slow);
        Assert.True(first.IsError);
        Assert.Equal(CanErrorType.Stuff, CanErrorInfo.FromFrame(first)!.Value.Type);
        Assert.Equal(100, slow.Status.ReceiveErrorCounter);
        Assert.Equal(BusState.ErrorWarning, slow.Status.State);
        for (int i = 0; i < 40; i++) await fast.SendAsync(CanFrame.Classic(0x101, new byte[] { 1 }));
        Assert.Equal(140, slow.Status.ReceiveErrorCounter);
        Assert.Equal(BusState.ErrorPassive, slow.Status.State);
        Assert.Equal(0, fast.Status.ReceiveErrorCounter); // the sender's frames are fine for itself
    }

    [Fact]
    public async Task GoodFramesBringRecDownAndListenOnlyKeepsItStill()
    {
        var network = new VirtualBusNetwork();
        var adapter = new VirtualAdapter(network);
        IReadOnlyList<DeviceInfo> devices = await adapter.EnumerateAsync();
        DeviceInfo one = devices.Single(d => d.DeviceId == "1"), two = devices.Single(d => d.DeviceId == "2");
        await using IBusChannel sender = await adapter.OpenAsync(one, new BusConfig { NominalBitrate = 250_000 });
        await using IBusChannel listener = await adapter.OpenAsync(two, new BusConfig { NominalBitrate = 500_000, ListenOnly = true });
        await using IBusChannel node = await adapter.OpenAsync(two, new BusConfig { NominalBitrate = 500_000 });

        for (int i = 0; i < 130; i++) await sender.SendAsync(CanFrame.Classic(0x100, new byte[] { 1 }));
        Assert.Equal(0, listener.Status.ReceiveErrorCounter);
        Assert.True((await NextAsync(listener)).IsError);
        Assert.Equal(130, node.Status.ReceiveErrorCounter);

        // A good frame from error-passive goes back to 120 (ISO 11898-1), then one down per frame.
        await using IBusChannel rightRate = await adapter.OpenAsync(one, new BusConfig { NominalBitrate = 500_000 });
        await rightRate.SendAsync(CanFrame.Classic(0x200, new byte[] { 2 }));
        Assert.Equal(120, node.Status.ReceiveErrorCounter);
        Assert.Equal(BusState.ErrorWarning, node.Status.State);
        for (int i = 0; i < 30; i++) await rightRate.SendAsync(CanFrame.Classic(0x200, new byte[] { 2 }));
        Assert.Equal(90, node.Status.ReceiveErrorCounter);
        Assert.Equal(BusState.ErrorActive, node.Status.State);
    }
}

/// <summary>Bitrate detection by listening at each rate.</summary>
public class BitrateDetectorTests
{
    private static readonly AdapterCapabilities ListenOnly = new() { ListenOnly = true };

    [Fact]
    public async Task FindsTheDemoBusRate()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo demo = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.DemoDeviceId);
        var seen = new List<BitrateProbe>();
        BitrateDetectResult result = await BitrateDetector.DetectAsync(adapter, demo,
            new BitrateDetectOptions { Bitrates = [250_000, 125_000, 500_000, 1_000_000], ListenTime = TimeSpan.FromSeconds(1.5) },
            new Sync(seen.Add));

        Assert.Equal(500_000, result.Bitrate);
        Assert.Equal([250_000, 125_000, 500_000], result.Probes.Select(p => p.Bitrate)); // stopped at the first clean rate
        Assert.Equal(result.Probes, seen);
        Assert.All(result.Probes.Take(2), p => Assert.True(p.Frames == 0 && p.Errors > 0));
        Assert.True(result.Probes[2].Frames >= 20);
        Assert.Equal(0, result.Probes[2].Errors);
        Assert.StartsWith("The bus runs at 500 kbit/s", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsWhenNoRateFits()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo demo = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.DemoDeviceId);
        BitrateDetectResult result = await BitrateDetector.DetectAsync(adapter, demo,
            new BitrateDetectOptions { Bitrates = [250_000], ListenTime = TimeSpan.FromMilliseconds(600) });
        Assert.Null(result.Bitrate);
        Assert.StartsWith("No rate gave clean frames", result.Message, StringComparison.Ordinal);

        // A quiet bus: nothing at all
        DeviceInfo one = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == "1");
        BitrateDetectResult quiet = await BitrateDetector.DetectAsync(adapter, one,
            new BitrateDetectOptions { Bitrates = [500_000, 250_000], ListenTime = TimeSpan.FromMilliseconds(100) });
        Assert.Null(quiet.Bitrate);
        Assert.StartsWith("No traffic at any rate", quiet.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesDevicesWithoutListenOnly()
    {
        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        var plain = new DeviceInfo("virtual", "1", "Plain", new AdapterCapabilities());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => BitrateDetector.DetectAsync(adapter, plain));
        Assert.Contains("no listen-only mode", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(BitrateDetector.WhyNot(new DeviceInfo("x", "1", "LIN", new AdapterCapabilities { IsLin = true, ListenOnly = true })));
        Assert.Null(BitrateDetector.WhyNot(new DeviceInfo("x", "1", "Good", ListenOnly)));
    }

    [Fact]
    public async Task RatesTheDeviceRefusesAreSkippedAndEveryRateCanBeTried()
    {
        var adapter = new ScriptedAdapter();
        var device = new DeviceInfo(adapter.Id, "1", "Scripted", ListenOnly);
        BitrateDetectResult result = await BitrateDetector.DetectAsync(adapter, device,
            new BitrateDetectOptions { Bitrates = [1_000_000, 500_000, 250_000, 125_000], ListenTime = TimeSpan.FromMilliseconds(200), StopAtFirstMatch = false });

        Assert.Equal(4, result.Probes.Count); // tried them all
        Assert.Equal("cannot time 1 Mbit/s", result.Probes[0].Problem);
        Assert.Equal(250_000, result.Bitrate); // more clean frames than 500k, which had a few errors
        Assert.True(result.Probes[1].Matches);
        Assert.True(adapter.Configs.All(c => c.ListenOnly));
        Assert.Contains("1 Mbit/s: skipped, cannot time 1 Mbit/s", result.Probes[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DecidesFromTheProbes()
    {
        Assert.Equal(250_000, BitrateDetector.Decide([new(500_000, 50, 6), new(250_000, 30, 0)]).Bitrate); // 6 errors in 50 is too many
        Assert.Equal(500_000, BitrateDetector.Decide([new(500_000, 200, 2), new(250_000, 30, 0)]).Bitrate);
        Assert.StartsWith("No rate could be tried", BitrateDetector.Decide([new(500_000, 0, 0, "busy")]).Message, StringComparison.Ordinal);
        Assert.Equal("83.333 kbit/s", BitrateDetector.Format(83_333));
        Assert.Equal("1 Mbit/s", BitrateDetector.Format(1_000_000));
    }

    [Fact]
    public void UsesTheDevicesFixedRates()
    {
        var device = new DeviceInfo("x", "1", "Fixed", new AdapterCapabilities { ListenOnly = true, FixedNominalBitrates = [1_000_000, 125_000, 47_619] });
        Assert.Equal([125_000, 1_000_000, 47_619], BitrateDetector.RatesFor(device, new BitrateDetectOptions()));
        Assert.Equal([125_000], BitrateDetector.RatesFor(device, new BitrateDetectOptions { Bitrates = [500_000, 125_000] }));
    }

    private sealed class Sync(Action<BitrateProbe> report) : IProgress<BitrateProbe>
    {
        public void Report(BitrateProbe value) => report(value);
    }

    /// <summary>An adapter whose channels give set traffic per bitrate: none at 1M (refused), 50 frames + 3 errors at 500k, 80 clean frames at 250k.</summary>
    private sealed class ScriptedAdapter : IBusAdapter
    {
        public List<BusConfig> Configs { get; } = [];

        public string Id => "scripted";

        public string DisplayName => "Scripted";

        public bool IsAvailable => true;

        public string? UnavailableReason => null;

        public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<DeviceInfo>>([]);

        public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
        {
            Configs.Add(config);
            if (config.NominalBitrate == 1_000_000) throw new ArgumentException("cannot time 1 Mbit/s");
            var ch = Channel.CreateUnbounded<CanFrame>();
            (int frames, int errors) = config.NominalBitrate switch { 500_000 => (50, 3), 250_000 => (80, 0), _ => (0, 0) };
            for (int i = 0; i < frames; i++) ch.Writer.TryWrite(CanFrame.Classic(0x100, new byte[] { 1 }));
            for (int i = 0; i < errors; i++) ch.Writer.TryWrite(new CanErrorInfo(CanErrorType.Stuff).ToFrame());
            return ValueTask.FromResult<IBusChannel>(new FixedChannel(device, config, ch.Reader));
        }
    }

    private sealed class FixedChannel(DeviceInfo device, BusConfig config, ChannelReader<CanFrame> received) : IBusChannel
    {
        public DeviceInfo Device { get; } = device;

        public BusConfig Config { get; } = config;

        public ChannelReader<CanFrame> Received { get; } = received;

        public BusStatus Status => new(BusState.ErrorActive, 0, 0, 0, 0);

        public event EventHandler<BusStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default) => throw new InvalidOperationException("listen-only");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>The command line's detect-bitrate and health commands.</summary>
public sealed class HealthCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ctb-health-" + Guid.NewGuid().ToString("N"));
    private readonly VirtualBusNetwork _network = new();

    public HealthCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, _network);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task DetectsTheBitrate()
    {
        (int code, string output, _) = await Run("detect-bitrate", "--device", "virtual:demo", "--rates", "125k,500k", "--listen", "1500ms");
        Assert.Equal(0, code);
        Assert.Contains("125 kbit/s: 0 frames", output, StringComparison.Ordinal);
        Assert.Contains("The bus runs at 500 kbit/s", output, StringComparison.Ordinal);
        Assert.Contains("Use: --bitrate 500k", output, StringComparison.Ordinal);

        (code, output, _) = await Run("detect-bitrate", "--device", "virtual:demo", "--rates", "250k", "--listen", "300ms");
        Assert.Equal(1, code);
        Assert.Contains("No rate gave clean frames", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DetectRefusesWhatItCannotDo()
    {
        Assert.Equal(2, (await Run("detect-bitrate", "--device", "virtual:demo", "--rates", "fast")).Code);
        Assert.Equal(2, (await Run("detect-bitrate")).Code);
        (int code, _, string error) = await Run("detect-bitrate", "--device", "virtual:lin-demo");
        Assert.Equal(3, code);
        Assert.Contains("for CAN", error, StringComparison.Ordinal);
        string log = P("x.csv");
        File.WriteAllText(log, "time_s\n");
        (code, _, error) = await Run("detect-bitrate", "--device", log);
        Assert.Equal(3, code);
        Assert.Contains("no bitrate to detect", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnalysesALog()
    {
        string log = P("errors.blf");
        using (ILogWriter w = LogFormats.CreateWriter(log, new LogWriterOptions(DateTimeOffset.Now, 0)))
        {
            for (int i = 0; i < 300; i++) w.Write(CanFrame.Classic(0x100, new byte[8]) with { TimestampNs = i * 10_000_000L });
            w.Write(new CanErrorInfo(CanErrorType.Stuff, CanErrorPosition.Data, false).ToFrame() with { TimestampNs = 1_500_000_000 });
            w.Write(new CanErrorInfo(CanErrorType.Ack, CanErrorPosition.AckSlot, true).ToFrame() with { TimestampNs = 2_500_000_000 });
        }

        string csv = P("history.csv");
        (int code, string output, _) = await Run("health", log, "--bitrate", "250k", "--errors", "5", "--csv", csv);
        Assert.Equal(0, code);
        Assert.Contains("Channel 1: 300 frames, 2 error frames", output, StringComparison.Ordinal);
        Assert.Contains("Stuff error 1", output, StringComparison.Ordinal);
        Assert.Contains("Last 2 error frames:", output, StringComparison.Ordinal);
        Assert.Contains("1.500000  ch1  Stuff error in data field, receiving", output, StringComparison.Ordinal);
        string[] lines = File.ReadAllLines(csv);
        Assert.Equal(HealthReport.CsvHeader, lines[0]);
        Assert.Equal(4, lines.Length); // seconds 0, 1 and 2

        Assert.Equal(1, (await Run("health", log, "--fail-on-errors")).Code);
    }

    [Fact]
    public async Task WatchesABus()
    {
        (int code, string output, _) = await Run("health", "--device", "virtual:demo", "--bitrate", "250k", "--duration", "4s", "--fail-on-errors"); // 96 errors needed; a loaded runner delivers fewer per second
        Assert.Equal(1, code);
        Assert.Contains("Stuff error", output, StringComparison.Ordinal);
        Assert.Matches("worst Error(Warning|Passive)", output); // the virtual node's REC climbs by one per error
    }

    [Fact]
    public async Task HealthUsageMistakes()
    {
        Assert.Equal(2, (await Run("health")).Code);
        Assert.Equal(2, (await Run("health", "x.blf", "--device", "virtual:demo")).Code);
        Assert.Equal(2, (await Run("health", "x.blf", "--duration", "1s")).Code);
        Assert.Equal(3, (await Run("health", P("missing.blf"))).Code);
    }
}

/// <summary>The Bus health tab's view model.</summary>
public class HealthViewModelTests
{
    private sealed class Status
    {
        public string Text { get; set; } = string.Empty;
    }

    private static (HealthViewModel Vm, Status Status) Make(BusHealthMonitor monitor, (IBusAdapter, DeviceInfo)? device = null, bool open = false)
    {
        var status = new Status();
        var vm = new HealthViewModel(monitor, () => device, _ => open, _ => { }, _ => { }, t => status.Text = t, new DbcEditorFileChoiceTests.NoDialogs());
        return (vm, status);
    }

    [Fact]
    public void ShowsTheSelectedChannel()
    {
        var m = new BusHealthMonitor();
        m.SetBitrates(1, 500_000, 500_000);
        m.SetBitrates(2, 500_000, 500_000);
        m.OnFrame(CanFrame.Classic(0x100, new byte[8]));
        m.OnFrame(new CanErrorInfo(CanErrorType.Stuff, CanErrorPosition.Data, false, 0, 1).ToFrame() with { TimestampNs = 2_000 });
        m.OnFrame(new CanErrorInfo(CanErrorType.Form, CanErrorPosition.EndOfFrame).ToFrame() with { TimestampNs = 3_000, Channel = 2 });
        m.Finish();
        (HealthViewModel vm, _) = Make(m);

        vm.Refresh(0);
        Assert.Equal([1, 2], vm.Channels);
        Assert.Equal(1, vm.SelectedChannel);
        Assert.Equal("Stuff error", Assert.Single(vm.TypeRows).Name);
        Assert.Equal("Data", Assert.Single(vm.FieldRows).Name);
        ErrorRow row = Assert.Single(vm.RecentErrors);
        Assert.Equal(new ErrorRow("0.000002", "1", "Stuff error", "data field", "Receiving", "0 / 1"), row);
        Assert.Single(vm.History);
        Assert.True(vm.ExportCsvCommand.CanExecute(null));

        vm.SelectedChannel = 2;
        Assert.Equal("Form error", Assert.Single(vm.TypeRows).Name);
        Assert.Equal("End of frame", Assert.Single(vm.FieldRows).Name);

        vm.ResetCountsCommand.Execute(null);
        Assert.Empty(vm.Channels); // both had ended, so Reset forgets them
        Assert.False(vm.HasData);
    }

    [Fact]
    public async Task DetectExplainsWhyItCannotStart()
    {
        (HealthViewModel vm, _) = Make(new BusHealthMonitor());
        await vm.DetectCommand.ExecuteAsync(null);
        Assert.Equal("Pick a device in the connect bar first.", vm.DetectText);

        var adapter = new VirtualAdapter(new VirtualBusNetwork());
        DeviceInfo one = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == "1");
        (vm, _) = Make(new BusHealthMonitor(), (adapter, one), open: true);
        await vm.DetectCommand.ExecuteAsync(null);
        Assert.Contains("disconnect it first", vm.DetectText, StringComparison.Ordinal);

        DeviceInfo lin = (await adapter.EnumerateAsync()).Single(d => d.DeviceId == VirtualAdapter.LinDemoDeviceId);
        (vm, _) = Make(new BusHealthMonitor(), (adapter, lin));
        await vm.DetectCommand.ExecuteAsync(null);
        Assert.Contains("for CAN", vm.DetectText, StringComparison.Ordinal);
        Assert.False(vm.UseDetectedCommand.CanExecute(null));
    }
}
