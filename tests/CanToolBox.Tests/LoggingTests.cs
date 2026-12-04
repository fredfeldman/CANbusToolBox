using System.Buffers.Binary;
using System.Text;
using CanToolBox.Core;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

public sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cantoolbox-tests", Guid.NewGuid().ToString("N"));

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class LogRoundTripTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 14, 30, 15, 250, TimeSpan.FromHours(1));
    private const long StartNs = 5_000_000_000;

    /// <summary>Every frame kind, on two channels, both directions, timestamps with sub-microsecond parts.</summary>
    private static List<CanFrame> SampleFrames()
    {
        long t = StartNs;
        CanFrame At(CanFrame f, long offsetNs, int channel = 1, FrameDirection dir = FrameDirection.Rx) =>
            f with { TimestampNs = t + offsetNs, Channel = channel, Direction = dir };

        return
        [
            At(CanFrame.Classic(0x123, new byte[] { 0x11, 0x22, 0x33 }), 1_000),
            At(CanFrame.Classic(0x1F334455, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0, 1, 2, 3 }, extended: true), 2_345_000, 2),
            At(CanFrame.Classic(0x7FF, ReadOnlyMemory<byte>.Empty), 3_000_000),
            At(CanFrame.Remote(0x456, 4), 4_000_000),
            At(CanFrame.Remote(0x1ABCDEF0, 8, extended: true), 5_000_000, 2),
            At(CanFrame.Classic(0x100, new byte[8], dlc: 15), 6_000_000),
            At(CanFrame.Fd(0x200, Enumerable.Range(0, 64).Select(i => (byte)i).ToArray()), 7_000_000),
            At(CanFrame.Fd(0x18DAF110, new byte[12], extended: true, bitRateSwitch: false, errorStateIndicator: true), 8_000_000, 2),
            At(CanFrame.Fd(0x201, ReadOnlyMemory<byte>.Empty, bitRateSwitch: true, errorStateIndicator: true), 9_000_000),
            At(CanFrame.Classic(0x7DF, new byte[] { 0x02, 0x01, 0x0C }), 10_000_000, 1, FrameDirection.TxEcho),
            At(CanFrame.ErrorFrame(), 11_000_000),
            At(CanFrame.XlFrame(0x050, new byte[300], new XlFields(1, 2, 0x12345678)), 12_000_000),
            At(CanFrame.Lin(0x20, new byte[] { 0x01, 0x02, 0x03, 0x04 }), 12_500_000, 3),
            At(CanFrame.Lin(0x21, new byte[] { 0xAA, 0x55 }, classicChecksum: true), 12_600_000, 3, FrameDirection.TxEcho),
            At(CanFrame.Lin(0x3C, new byte[] { 0x0A, 0x06, 0xB2, 0, 0xFF, 0x7F, 0xFF, 0xFF }), 12_700_000, 3),
            At(CanFrame.LinErrorFrame(0x22, LinError.NoResponse), 12_800_000, 3),
            At(CanFrame.LinErrorFrame(0x23, LinError.Checksum), 12_900_000, 3),
            At(CanFrame.Classic(0x321, new byte[] { 1 }), 3_600_000_000_123), // an hour in
        ];
    }

    public static TheoryData<string, long, bool, bool, bool> Formats => new()
    {
        // extension, timestamp resolution (ns), holds error frames, holds CAN XL, holds LIN
        { ".blf", 1, true, false, false },
        { ".mf4", 2, true, false, true },
        { ".asc", 1_000, true, false, false },
        { ".trc", 1_000, false, false, false },
        { ".csv", 1, true, true, true },
        { ".log", 2_000, false, true, false }, // no start time in candump: zero is the first frame (1 µs in)
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public void FramesSurviveWriteAndRead(string extension, long resolutionNs, bool errors, bool xl, bool lin)
    {
        using var dir = new TempDir();
        string path = dir.File("roundtrip" + extension);
        List<CanFrame> frames = SampleFrames();

        long written, skipped;
        using (ILogWriter writer = LogFormats.CreateWriter(path, new LogWriterOptions(Start, StartNs)))
        {
            foreach (CanFrame f in frames) writer.Write(f);
            written = writer.Written;
            skipped = writer.Skipped;
        }

        List<CanFrame> expected = frames.Where(f => (errors || !f.IsError) && (xl || f.Format != FrameFormat.Xl) && (lin || !f.IsLin)).ToList();
        Assert.Equal(expected.Count, written);
        Assert.Equal(frames.Count - expected.Count, skipped);

        using ILogReader reader = LogFormats.OpenReader(path);
        List<CanFrame> back = reader.ReadFrames().ToList();
        Assert.Equal(expected.Count, back.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            CanFrame e = expected[i], b = back[i];
            Assert.True(e.ContentEquals(b), $"{extension} frame {i}: wrote {e}, read {b}");
            Assert.Equal(e.Channel, b.Channel);
            Assert.Equal(e.Direction, b.Direction);
            long offset = e.TimestampNs - StartNs;
            Assert.InRange(b.TimestampNs, offset - resolutionNs, offset + resolutionNs);
        }

        Assert.NotNull(reader.StartTime);
        Assert.InRange((reader.StartTime!.Value - Start).Duration().TotalMilliseconds, 0, 1.5);
    }

    [Fact]
    public void BlfSpanningManyContainersReadsBackCompletely()
    {
        using var dir = new TempDir();
        string path = dir.File("big.blf");
        const int count = 20_000; // FD objects of 116 bytes: about 2.3 MB, 18 containers, objects split across them
        using (ILogWriter writer = LogFormats.CreateWriter(path, new LogWriterOptions(Start, 0)))
        {
            for (int i = 0; i < count; i++)
            {
                byte[] data = new byte[64];
                BinaryPrimitives.WriteInt32LittleEndian(data, i);
                writer.Write(CanFrame.Fd((uint)(i % 0x7FF), data) with { TimestampNs = i * 100_000L });
            }
        }

        int n = 0;
        foreach (CanFrame f in LogFormats.ReadFrames(path))
        {
            Assert.Equal(n, BinaryPrimitives.ReadInt32LittleEndian(f.Data.Span));
            Assert.Equal(n * 100_000L, f.TimestampNs);
            n++;
        }

        Assert.Equal(count, n);
        Assert.True(new FileInfo(path).Length < count * 116 / 4, "the containers should be compressed");
    }

    [Fact]
    public void BlfReaderUnderstandsCanoeFd64AndCanMessage2Objects()
    {
        // A hand-built file with an uncompressed container holding a CAN_FD_MESSAGE_64 (as CANoe writes)
        // and a CAN_MESSAGE2, with 10 µs timestamps and a version-2 object header.
        var objects = new MemoryStream();

        byte[] fd64 = new byte[40 + 12];
        fd64[0] = 2;                                  // channel
        fd64[1] = 9;                                  // DLC 9 = 12 bytes
        fd64[2] = 12;                                 // valid payload length
        BinaryPrimitives.WriteUInt32LittleEndian(fd64.AsSpan(4), 0x80000000 | 0x18DAF110);
        BinaryPrimitives.WriteUInt32LittleEndian(fd64.AsSpan(12), 0x1000 | 0x2000); // EDL | BRS
        fd64[34] = 1;                                 // Tx
        for (int i = 0; i < 12; i++) fd64[40 + i] = (byte)(0xA0 + i);
        WriteObject(objects, 101, fd64, headerVersion: 2, timestampFlags: 1, timestamp: 150); // 1.5 ms

        byte[] msg2 = new byte[16 + 8];
        msg2[0] = 1;
        msg2[3] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(msg2.AsSpan(4), 0x123);
        msg2[8] = 0x55;
        msg2[9] = 0x66;
        WriteObject(objects, 86, msg2, headerVersion: 1, timestampFlags: 2, timestamp: 2_000_000);

        byte[] file = BuildFile(objects.ToArray());
        using var reader = new BlfLogReader(new MemoryStream(file));
        List<CanFrame> frames = reader.ReadFrames().ToList();

        Assert.Equal(2, frames.Count);
        CanFrame fd = frames[0];
        Assert.Equal(FrameFormat.Fd, fd.Format);
        Assert.True(fd.IsExtended);
        Assert.True(fd.BitRateSwitch);
        Assert.Equal(0x18DAF110u, fd.Id);
        Assert.Equal(2, fd.Channel);
        Assert.Equal(FrameDirection.TxEcho, fd.Direction);
        Assert.Equal(1_500_000, fd.TimestampNs);
        Assert.Equal(0xAB, fd.Data.Span[11]);

        CanFrame classic = frames[1];
        Assert.Equal(new byte[] { 0x55, 0x66 }, classic.Data.ToArray());
        Assert.Equal(2_000_000, classic.TimestampNs);
    }

    [Fact]
    public void NotABlfFileIsRefused() =>
        Assert.Throws<InvalidDataException>(() => new BlfLogReader(new MemoryStream(new byte[200])));

    private static void WriteObject(Stream s, uint type, byte[] body, int headerVersion, uint timestampFlags, ulong timestamp)
    {
        int headerSize = 16 + (headerVersion == 1 ? 16 : 24);
        byte[] h = new byte[headerSize];
        "LOBJ"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(4), (ushort)headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(6), (ushort)headerVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), (uint)(headerSize + body.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), type);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), timestampFlags);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(24), timestamp);
        s.Write(h);
        s.Write(body);
        for (int i = 0; i < body.Length % 4; i++) s.WriteByte(0);
    }

    private static byte[] BuildFile(byte[] containerData)
    {
        var s = new MemoryStream();
        byte[] header = new byte[144];
        "LOGG"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 144);
        s.Write(header);

        byte[] c = new byte[48];
        "LOBJ"u8.CopyTo(c);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(8), (uint)(48 + containerData.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(12), 10);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(32), 0); // no compression
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(40), (uint)containerData.Length);
        s.Write(c);
        s.Write(containerData);
        return s.ToArray();
    }
}

public class ForeignLogTests
{
    private static List<CanFrame> Read(ILogReader reader) => reader.ReadFrames().ToList();

    private static MemoryStream Text(string s) => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void AscFromCanoeWithSymbolicNamesRelativeTimestampsAndEvents()
    {
        const string asc = """
            date Wed Dec 3 02:30:15.250 pm 2026
            base hex  timestamps relative
            internal events logged
            // version 17.0.0
            Begin Triggerblock Wed Dec 3 02:30:15.250 pm 2026
               0.000000 Start of measurement
               0.001000 1  123             Rx   d 3 11 22 33  Length = 0 BitCount = 64 ID = 291
               0.001000 2  1F334455x       Tx   d 1 AA
               0.500000 CANFD   1 Rx        200  EngineData                       1 0 9 12 00 01 02 03 04 05 06 07 08 09 0a 0b   123456  250 3000 0 0 0 0 0
               0.001000 1  Statistic: D 0 R 0 XD 0 XR 0 E 0 O 0 B 0.00%
               0.001000 1  ErrorFrame
            End TriggerBlock
            """;
        using var reader = new AscLogReader(Text(asc));
        List<CanFrame> f = Read(reader);

        Assert.Equal(4, f.Count);
        Assert.Equal(1_000_000, f[0].TimestampNs);
        Assert.Equal(2_000_000, f[1].TimestampNs);
        Assert.True(f[1].IsExtended);
        Assert.Equal(FrameDirection.TxEcho, f[1].Direction);
        Assert.Equal(2, f[1].Channel);
        Assert.Equal(FrameFormat.Fd, f[2].Format);
        Assert.True(f[2].BitRateSwitch);
        Assert.Equal(12, f[2].Length);
        Assert.Equal(502_000_000, f[2].TimestampNs);
        Assert.True(f[3].IsError);
        Assert.Equal(new DateTime(2026, 12, 3, 14, 30, 15, 250), reader.StartTime!.Value.DateTime);
    }

    [Fact]
    public void AscWithDecimalBase()
    {
        const string asc = """
            base dec  timestamps absolute
            Begin Triggerblock
               0.010000 1  291             Rx   d 2 17 34
            """;
        using var reader = new AscLogReader(Text(asc));
        CanFrame f = Assert.Single(Read(reader));
        Assert.Equal(0x123u, f.Id);
        Assert.Equal(new byte[] { 0x11, 0x22 }, f.Data.ToArray());
    }

    [Fact]
    public void TrcVersion11()
    {
        const string trc = """
            ;$FILEVERSION=1.1
            ;$STARTTIME=46024.6043981482
            ;   Message Number
            ;   |         Time Offset (ms)
            ;   |         |        Type
            ;   |         |        |        ID (hex)
            ;   |         |        |        |     Data Length
            ;---+--   ----+----  --+--  ----+---  +  -+ -- -- -- -- -- -- --
                 1)      1059.9  Rx         0300  8  00 00 00 00 04 00 00 00
                 2)      1063.3  Tx     18FEF100  2  AA BB
                 3)      1064.0  Rx         0123  4  RTR
            """;
        using var reader = new TrcLogReader(Text(trc));
        List<CanFrame> f = Read(reader);
        Assert.Equal(3, f.Count);
        Assert.Equal(1_059_900_000, f[0].TimestampNs);
        Assert.True(f[1].IsExtended);
        Assert.Equal(FrameDirection.TxEcho, f[1].Direction);
        Assert.True(f[2].IsRemote);
        Assert.NotNull(reader.StartTime);
    }

    [Fact]
    public void TrcVersion20WithDefaultColumnsSkipsStatusLines()
    {
        const string trc = """
            ;$FILEVERSION=2.0
            ;$STARTTIME=46024.6043981482
                 1         1.000 DT     0123 Rx 2  11 22
                 2         2.000 FB     0200 Rx 12 00 01 02 03 04 05 06 07 08 09 0A 0B
                 3         3.000 ST          Rx    00 00 00 08
            """;
        using var reader = new TrcLogReader(Text(trc));
        List<CanFrame> f = Read(reader);
        Assert.Equal(2, f.Count);
        Assert.Equal(FrameFormat.Fd, f[1].Format);
        Assert.True(f[1].BitRateSwitch);
        Assert.Equal(12, f[1].Length);
    }

    [Fact]
    public void CandumpFromLinux()
    {
        const string log = """
            (1733236215.250000) vcan0 123#112233
            (1733236215.251500) can1 1F334455##1AABB
            (1733236215.252000) vcan0 7DF#R
            this line is not a frame
            """;
        using var reader = new CandumpLogReader(Text(log));
        List<CanFrame> f = Read(reader);
        Assert.Equal(3, f.Count);
        Assert.Equal(0, f[0].TimestampNs);
        Assert.Equal(1_500_000, f[1].TimestampNs);
        Assert.Equal(2, f[1].Channel);
        Assert.Equal(FrameFormat.Fd, f[1].Format);
        Assert.True(f[2].IsRemote);
    }
}

public class RecorderAndPlaybackTests
{
    [Fact]
    public async Task RecorderWritesOnlyFramesPassingItsFilter()
    {
        using var dir = new TempDir();
        string path = dir.File("rec.asc");
        await using (LogRecorder recorder = LogRecorder.Start(path, FrameFilter.Parse("100-1FF")))
        {
            for (uint i = 0; i < 0x300; i += 0x10)
            {
                recorder.OnFrame(CanFrame.Classic(i, new byte[] { 1 }) with { TimestampNs = HostClock.NowNs });
            }
        }

        List<CanFrame> back = LogFormats.ReadFrames(path).ToList();
        Assert.Equal(16, back.Count);
        Assert.All(back, f => Assert.InRange(f.Id, 0x100u, 0x1FFu));
    }

    [Fact]
    public async Task PlaybackChannelDeliversFileFramesWithTheirChannels()
    {
        using var dir = new TempDir();
        string path = dir.File("play.log");
        File.WriteAllText(path, """
            (1733236215.000000) can0 123#01
            (1733236215.010000) can1 456#02
            (1733236215.020000) can0 789#03
            """);

        var adapter = new LogPlaybackAdapter();
        await using IBusChannel channel = await adapter.OpenAsync(LogPlaybackAdapter.Device, new BusConfig
        {
            AdapterOptions = new Dictionary<string, string> { [LogPlaybackAdapter.FileOption] = path, [LogPlaybackAdapter.SpeedOption] = "0" },
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var got = new List<CanFrame>();
        for (int i = 0; i < 3; i++) got.Add(await channel.Received.ReadAsync(cts.Token));
        Assert.Equal([0x123u, 0x456u, 0x789u], got.Select(f => f.Id));
        Assert.Equal([1, 2, 1], got.Select(f => f.Channel));
    }

    [Fact]
    public async Task PlaybackNeedsAKnownFile()
    {
        var adapter = new LogPlaybackAdapter();
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.OpenAsync(LogPlaybackAdapter.Device, new BusConfig()).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => adapter.OpenAsync(LogPlaybackAdapter.Device, new BusConfig
        {
            AdapterOptions = new Dictionary<string, string> { [LogPlaybackAdapter.FileOption] = "x.unknown" },
        }).AsTask());
    }
}
