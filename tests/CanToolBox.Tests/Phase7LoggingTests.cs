using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

/// <summary>Crash safety and robustness of the log readers and writers against damaged files.</summary>
public class BlfRobustnessTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.FromHours(1));

    private static CanFrame Numbered(int i)
    {
        byte[] data = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(data, i);
        return CanFrame.Classic((uint)(i % 0x7FF), data) with { TimestampNs = i * 100_000L };
    }

    private static void AssertNumbered(CanFrame f)
    {
        int i = BinaryPrimitives.ReadInt32LittleEndian(f.Data.Span);
        Assert.Equal(i * 100_000L, f.TimestampNs);
        Assert.Equal((uint)(i % 0x7FF), f.Id);
    }

    [Fact]
    public void UnclosedBlfIsReadableAfterAFlush()
    {
        var stream = new MemoryStream();
        var writer = new BlfLogWriter(stream, new LogWriterOptions(Start, 0)); // never disposed, as after a crash
        for (int i = 0; i < 100; i++) writer.Write(Numbered(i));
        writer.Flush();

        byte[] file = stream.ToArray();
        Assert.Equal("LOGG", Encoding.ASCII.GetString(file, 0, 4));
        using var reader = new BlfLogReader(new MemoryStream(file));
        Assert.Equal(0, reader.ObjectCount); // the provisional header
        Assert.NotNull(reader.StartTime);
        List<CanFrame> frames = reader.ReadFrames().ToList();
        Assert.Equal(100, frames.Count);
        Assert.All(frames, AssertNumbered);
    }

    [Fact]
    public void BlfWriterFlushesOnItsOwnWhenTheIntervalPasses()
    {
        var stream = new MemoryStream();
        var writer = new BlfLogWriter(stream, new LogWriterOptions(Start, 0)) { FlushInterval = TimeSpan.Zero };
        for (int i = 0; i < 10; i++) writer.Write(Numbered(i));

        using var reader = new BlfLogReader(new MemoryStream(stream.ToArray()));
        Assert.Equal(10, reader.ReadFrames().Count());
    }

    [Fact]
    public void UnclosedBlfWithoutAFlushStillHasAValidHeader()
    {
        var stream = new MemoryStream();
        _ = new BlfLogWriter(stream, new LogWriterOptions(Start, 0));
        using var reader = new BlfLogReader(new MemoryStream(stream.ToArray()));
        Assert.Empty(reader.ReadFrames());
    }

    [Fact]
    public void InnerObjectWithHeaderLargerThanItselfIsSkipped()
    {
        var objects = new MemoryStream();
        byte[] bad = Object(1, new byte[16], timestamp: 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(4), 200); // header size > object size
        objects.Write(bad);
        objects.Write(Object(1, ClassicBody(0x123), timestamp: 2));

        List<CanFrame> frames = Read(File(Container(objects.ToArray())));
        Assert.Equal(0x123u, Assert.Single(frames).Id);
    }

    [Fact]
    public void InnerObjectWithHugeSizeIsSkipped()
    {
        var objects = new MemoryStream();
        byte[] bad = Object(1, new byte[16], timestamp: 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(8), 0xFFFF_FFF0);
        objects.Write(bad);
        objects.Write(Object(1, ClassicBody(0x456), timestamp: 2));

        List<CanFrame> frames = Read(File(Container(objects.ToArray())));
        Assert.Equal(0x456u, Assert.Single(frames).Id);
    }

    [Fact]
    public void TopLevelObjectWithHugeSizeIsSkipped()
    {
        byte[] bogus = new byte[16];
        "LOBJ"u8.CopyTo(bogus);
        BinaryPrimitives.WriteUInt16LittleEndian(bogus.AsSpan(4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(bogus.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(bogus.AsSpan(12), 10);
        byte[] good = Container(Object(1, ClassicBody(0x321), timestamp: 5));

        List<CanFrame> frames = Read(File([.. bogus, .. good]));
        Assert.Equal(0x321u, Assert.Single(frames).Id);
    }

    [Fact]
    public void ContainerThatClaimsTooMuchIsSkipped()
    {
        byte[] huge = Container(Object(1, ClassicBody(0x111), timestamp: 1), compress: true);
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(40), uint.MaxValue); // uncompressed size
        byte[] good = Container(Object(1, ClassicBody(0x222), timestamp: 2), compress: true);

        List<CanFrame> frames = Read(File([.. huge, .. good]));
        Assert.Equal(0x222u, Assert.Single(frames).Id);
    }

    [Fact]
    public void CorruptContainerMidFileLosesOnlyItsOwnFrames()
    {
        const int count = 30_000;
        var stream = new MemoryStream();
        using (var writer = new BlfLogWriter(new Phase7KeepOpen(stream), new LogWriterOptions(Start, 0)) { FlushInterval = TimeSpan.FromHours(1) })
        {
            for (int i = 0; i < count; i++) writer.Write(Numbered(i));
        }

        byte[] file = stream.ToArray();
        List<int> containers = TopLevelObjects(file);
        Assert.True(containers.Count >= 4, $"expected several containers, got {containers.Count}");
        int second = containers[1];
        for (int i = 48 + 8; i < 48 + 400; i++) file[second + i] ^= 0x5A; // scramble the compressed data

        List<CanFrame> frames = Read(file);
        Assert.All(frames, AssertNumbered);
        Assert.True(frames.Count > count / 2, $"only {frames.Count} frames survived");
        Assert.True(frames.Count < count);
        Assert.Equal(count - 1, BinaryPrimitives.ReadInt32LittleEndian(frames[^1].Data.Span)); // the rest of the file is still read
    }

    [Fact]
    public void FileCutInsideTheLastContainerStopsCleanly()
    {
        var stream = new MemoryStream();
        using (var writer = new BlfLogWriter(new Phase7KeepOpen(stream), new LogWriterOptions(Start, 0)))
        {
            for (int i = 0; i < 20_000; i++) writer.Write(Numbered(i));
        }

        byte[] file = stream.ToArray();
        int last = TopLevelObjects(file)[^1];
        List<CanFrame> frames = Read(file[..(last + 100)]);
        Assert.NotEmpty(frames);
        Assert.All(frames, AssertNumbered);
    }

    [Fact]
    public void RandomDamageOnlyEverRaisesInvalidData()
    {
        var stream = new MemoryStream();
        using (var writer = new BlfLogWriter(new Phase7KeepOpen(stream), new LogWriterOptions(Start, 0)))
        {
            for (int i = 0; i < 3000; i++) writer.Write(i % 2 == 0 ? Numbered(i) : CanFrame.Fd((uint)(i % 0x7FF), new byte[64]) with { TimestampNs = i });
        }

        byte[] original = stream.ToArray();
        var random = new Random(1234);
        for (int round = 0; round < 300; round++)
        {
            byte[] file = (byte[])original.Clone();
            int hits = random.Next(1, 20);
            for (int h = 0; h < hits; h++) file[random.Next(file.Length)] = (byte)random.Next(256);
            if (round % 3 == 0) file = file[..random.Next(file.Length)];
            try
            {
                using var reader = new BlfLogReader(new MemoryStream(file));
                _ = reader.ReadFrames().Count();
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    [Fact]
    public void TruncatedHeaderIsInvalidData() =>
        Assert.Throws<InvalidDataException>(() => new BlfLogReader(new MemoryStream("LOGG"u8.ToArray())));

    internal static List<int> TopLevelObjects(byte[] file)
    {
        var at = new List<int>();
        for (int pos = 144; pos + 16 <= file.Length;)
        {
            Assert.Equal("LOBJ", Encoding.ASCII.GetString(file, pos, 4));
            at.Add(pos);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos + 8));
            pos += size + size % 4;
        }

        return at;
    }

    private static List<CanFrame> Read(byte[] file)
    {
        using var reader = new BlfLogReader(new MemoryStream(file));
        return reader.ReadFrames().ToList();
    }

    private static byte[] ClassicBody(uint id)
    {
        byte[] body = new byte[16];
        body[0] = 1;
        body[3] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), id);
        body[8] = 0xAA;
        body[9] = 0xBB;
        return body;
    }

    private static byte[] Object(uint type, byte[] body, ulong timestamp)
    {
        byte[] o = new byte[32 + body.Length];
        "LOBJ"u8.CopyTo(o);
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(4), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(8), (uint)o.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(12), type);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(16), 2); // nanoseconds
        BinaryPrimitives.WriteUInt64LittleEndian(o.AsSpan(24), timestamp);
        body.CopyTo(o, 32);
        return o;
    }

    private static byte[] Container(byte[] objects, bool compress = false)
    {
        byte[] data = objects;
        if (compress)
        {
            var z = new MemoryStream();
            using (var zlib = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(objects);
            data = z.ToArray();
        }

        byte[] c = new byte[48 + data.Length + (data.Length % 4 == 0 ? 0 : 4 - data.Length % 4)];
        "LOBJ"u8.CopyTo(c);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(8), (uint)(48 + data.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(12), 10);
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(32), compress ? (ushort)2 : (ushort)0);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(40), (uint)objects.Length);
        data.CopyTo(c, 48);
        return c;
    }

    private static byte[] File(byte[] objects)
    {
        byte[] header = new byte[144];
        "LOGG"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 144);
        return [.. header, .. objects];
    }
}

public class Mf4RobustnessTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.FromHours(1));

    private static byte[] SmallFile(int frames = 10, long blockLimit = 64L << 20, bool close = true)
    {
        var stream = new MemoryStream();
        var writer = new Mf4LogWriter(new Phase7KeepOpen(stream), new LogWriterOptions(Start, 0)) { DataBlockLimit = blockLimit };
        for (int i = 0; i < frames; i++)
        {
            CanFrame f = (i % 3) switch
            {
                0 => CanFrame.Classic(0x100, new byte[] { (byte)i }),
                1 => CanFrame.Fd(0x200, new byte[16]),
                _ => CanFrame.Lin(0x20, new byte[] { (byte)i }),
            };
            writer.Write(f with { TimestampNs = i * 10_000L, Channel = 1 + i % 3 });
        }

        if (close) writer.Dispose();
        return stream.ToArray();
    }

    private static long Link(byte[] file, long block, int index) => BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)block + 24 + 8 * index));

    private static void SetLink(byte[] file, long block, int index, long value) => BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan((int)block + 24 + 8 * index), value);

    private static List<CanFrame> Read(byte[] file)
    {
        using var reader = new Mf4LogReader(new MemoryStream(file));
        return reader.ReadFrames().ToList();
    }

    [Fact]
    public void SelfLinkedDataGroupIsInvalidData()
    {
        byte[] file = SmallFile();
        long dg = Link(file, 64, 0);
        SetLink(file, dg, 0, dg);
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void SelfLinkedChannelGroupIsInvalidData()
    {
        byte[] file = SmallFile();
        long cg = Link(file, Link(file, 64, 0), 1);
        SetLink(file, cg, 0, cg);
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void ChannelComposedOfItselfIsInvalidData()
    {
        byte[] file = SmallFile();
        long cg = Link(file, Link(file, 64, 0), 1);
        long time = Link(file, cg, 1);
        long composed = Link(file, time, 0);
        SetLink(file, composed, 1, composed);
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void ChannelChainLoopIsInvalidData()
    {
        byte[] file = SmallFile();
        long cg = Link(file, Link(file, 64, 0), 1);
        long time = Link(file, cg, 1);
        long composed = Link(file, time, 0);
        long firstChild = Link(file, composed, 1);
        SetLink(file, firstChild, 0, composed); // a child's next points back up to its parent
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void LargeRecordingIsSplitIntoBlocksLinkedByAList()
    {
        byte[] file = SmallFile(frames: 5000, blockLimit: 4096);
        Assert.Contains("##DL", Encoding.ASCII.GetString(file), StringComparison.Ordinal);
        List<CanFrame> back = Read(file);
        Assert.Equal(5000, back.Count);
        for (int i = 0; i < back.Count; i++)
        {
            Assert.Equal(i * 10_000L, back[i].TimestampNs);
            Assert.Equal(1 + i % 3, back[i].Channel);
        }
    }

    [Fact]
    public void UnfinishedFileWithSeveralBlocksIsReadable()
    {
        byte[] file = SmallFile(frames: 3000, blockLimit: 4096, close: false);
        using var reader = new Mf4LogReader(new MemoryStream(file));
        Assert.True(reader.Unfinished);
        List<CanFrame> back = reader.ReadFrames().ToList();
        Assert.Equal(3000, back.Count);
        Assert.Equal(2999 * 10_000L, back[^1].TimestampNs);
    }

    [Fact]
    public void DataListLoopIsInvalidData()
    {
        byte[] file = SmallFile(frames: 2000, blockLimit: 4096);
        long dl = Link(file, Link(file, 64, 0), 2);
        Assert.Equal("##DL", Encoding.ASCII.GetString(file, (int)dl, 4));
        SetLink(file, dl, 0, dl);
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void ShortDzBlockIsInvalidData()
    {
        byte[] file = SmallFile();
        long dt = Link(file, Link(file, 64, 0), 2);
        "##DZ"u8.CopyTo(file.AsSpan((int)dt));
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan((int)dt + 8), 24 + 10); // 10 bytes: less than a DZ header
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void DzBlockClaimingAHugeSizeIsInvalidData()
    {
        byte[] file = SmallFile();
        long dt = Link(file, Link(file, 64, 0), 2);
        "##DZ"u8.CopyTo(file.AsSpan((int)dt));
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan((int)dt + 24 + 8), ulong.MaxValue); // original size
        Assert.Throws<InvalidDataException>(() => Read(file));
    }

    [Fact]
    public void LocalTimeFlagIsHonoured()
    {
        byte[] file = SmallFile();
        var wallClock = new DateTime(2026, 7, 1, 8, 30, 0, DateTimeKind.Unspecified);
        int hdData = 64 + 24 + 6 * 8;
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(hdData), (wallClock.Ticks - DateTime.UnixEpoch.Ticks) * 100);
        file[hdData + 12] = 0x01; // local time; no time zone offsets
        using var reader = new Mf4LogReader(new MemoryStream(file));
        _ = reader.ReadFrames();
        Assert.Equal(wallClock, reader.StartTime!.Value.DateTime);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(wallClock), reader.StartTime!.Value.Offset);
    }

    [Fact]
    public void RandomDamageOnlyEverRaisesInvalidData()
    {
        byte[] original = SmallFile(frames: 600, blockLimit: 2048);
        var random = new Random(4321);
        for (int round = 0; round < 300; round++)
        {
            byte[] file = (byte[])original.Clone();
            int hits = random.Next(1, 12);
            for (int h = 0; h < hits; h++) file[random.Next(file.Length)] = (byte)random.Next(256);
            if (round % 4 == 0) file = file[..random.Next(file.Length)];
            try
            {
                using var reader = new Mf4LogReader(new MemoryStream(file));
                _ = reader.ReadFrames().Count();
            }
            catch (InvalidDataException)
            {
            }
        }
    }
}

public class LogWriterFailureTests
{
    private static readonly LogWriterOptions Options = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero), 0);

    public static TheoryData<string> Formats => new() { ".blf", ".mf4", ".asc", ".trc", ".csv", ".log" };

    [Theory]
    [MemberData(nameof(Formats))]
    public void StreamIsClosedEvenWhenTheLastWriteFails(string extension)
    {
        var stream = new FailingStream();
        ILogWriter writer = LogFormats.ForPath("x" + extension).CreateWriter(stream, Options);
        writer.Write(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }) with { TimestampNs = 1000 });
        stream.Fail = true; // the disk is full
        Assert.Throws<IOException>(writer.Dispose);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task RecorderStopsOnAnyWriterException()
    {
        var writer = new ThrowingWriter();
        var recorder = new LogRecorder(writer, "x.blf");
        for (int i = 0; i < 5; i++) recorder.OnFrame(CanFrame.Classic(0x100, new byte[] { 1 }));
        await recorder.DisposeAsync();

        Assert.IsType<InvalidOperationException>(recorder.Error);
        Assert.True(writer.Disposed);
        recorder.OnFrame(CanFrame.Classic(0x100, new byte[] { 1 }));
        Assert.True(recorder.Dropped >= 1); // the queue no longer takes frames
    }

    [Fact]
    public async Task PlaybackFailureDoesNotBreakClosing()
    {
        var channel = new LogPlaybackChannel(LogPlaybackAdapter.Device, new BusConfig(), "missing.unknown-format", new ReplayOptions { Speed = 0 });
        for (int i = 0; i < 500 && !channel.Finished; i++) await Task.Delay(10);
        Assert.True(channel.Finished);
        Assert.IsType<NotSupportedException>(channel.PlaybackError);
        await channel.DisposeAsync(); // must not throw
    }

    private sealed class ThrowingWriter : ILogWriter
    {
        public long Written => 0;

        public long Skipped => 0;

        public bool Disposed { get; private set; }

        public void Write(CanFrame frame) => throw new InvalidOperationException("broken writer");

        public void Dispose() => Disposed = true;
    }

    /// <summary>A seekable stream that starts failing on demand, as a full disk does.</summary>
    private sealed class FailingStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public bool Fail { get; set; }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush()
        {
            if (Fail) throw new IOException("There is not enough space on the disk.");
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fail) throw new IOException("There is not enough space on the disk.");
            _inner.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

public class LdfAndHistoryTests
{
    private const string Ldf = """
        LIN_description_file;
        LIN_protocol_version = "2.1";
        LIN_language_version = "2.1";
        LIN_speed = 19.2 kbps;
        Nodes { Master: M, 5 ms, 0.1 ms; Slaves: S; }
        Signals { Temp: 8, 0, S, M; }
        Frames { TempFrame: 0x20, S, 1 { Temp, 0; } }
        Signal_encoding_types { Celsius { physical_value, 0, 250, 1, -40, "°C"; } }
        Signal_representation { Celsius: Temp; }
        """;

    [Fact]
    public void LdfInWindows1252IsRead()
    {
        using var dir = new TempDir();
        string path = dir.File("cp1252.ldf");
        System.IO.File.WriteAllBytes(path, Encoding.Latin1.GetBytes(Ldf)); // '°' is 0xB0, as in Windows-1252
        DbcDatabase db = LdfParser.Load(path);
        Assert.Equal("°C", db.FindByName("TempFrame")!.FindSignal("Temp")!.Unit);
    }

    [Fact]
    public void LdfInUtf8IsStillRead()
    {
        using var dir = new TempDir();
        string path = dir.File("utf8.ldf");
        System.IO.File.WriteAllText(path, Ldf, new UTF8Encoding(false));
        Assert.Equal("°C", LdfParser.Load(path).FindByName("TempFrame")!.FindSignal("Temp")!.Unit);
    }

    [Theory]
    [InlineData("0xFFFFFFFFFFFFFFFFFF")] // too big for 64 bits
    [InlineData("0x8000000000000000")]
    [InlineData("1e30")]
    public void MalformedNumbersBecomeWarnings(string number)
    {
        string ldf = Ldf.Replace("TempFrame: 0x20", $"TempFrame: {number}", StringComparison.Ordinal);
        DbcDatabase db = LdfParser.Parse(ldf);
        Assert.NotEmpty(db.Warnings);
    }

    [Fact]
    public void SignalHistoryStaysWithinItsSampleBudget()
    {
        var set = new DbcSet();
        set.Add(DbcParser.Parse("""
            VERSION ""
            BU_: ECU
            BO_ 256 Wide: 8 ECU
             SG_ S0 : 0|8@1+ (1,0) [0|255] "" ECU
             SG_ S1 : 8|8@1+ (1,0) [0|255] "" ECU
             SG_ S2 : 16|8@1+ (1,0) [0|255] "" ECU
             SG_ S3 : 24|8@1+ (1,0) [0|255] "" ECU
            """));
        var history = new SignalHistory(set, samplesPerSignal: 1000, totalSamples: 2000);
        for (int i = 0; i < 5000; i++) history.OnFrame(CanFrame.Classic(256, new byte[8]) with { TimestampNs = i });

        Assert.Equal(500, history.SamplesPerSeries);
        Assert.All(history.All(), s => Assert.Equal(500, s.Count));
        Assert.Equal(4999, history.All()[0].Last!.Value.TimeNs);
    }

    [Fact]
    public void SignalHistoryKeepsTheFullCapWhenFewSignals()
    {
        var set = new DbcSet();
        set.Add(DbcParser.Parse("""
            VERSION ""
            BU_: ECU
            BO_ 256 One: 1 ECU
             SG_ S0 : 0|8@1+ (1,0) [0|255] "" ECU
            """));
        var history = new SignalHistory(set, samplesPerSignal: 300);
        for (int i = 0; i < 1000; i++) history.OnFrame(CanFrame.Classic(256, new byte[1]) with { TimestampNs = i });
        SignalSeries s = Assert.Single(history.All());
        Assert.Equal(300, s.Count);
        Assert.Equal(700, s.First!.Value.TimeNs);
    }
}

/// <summary>Lets a test read the memory stream after the writer disposed its stream.</summary>
internal sealed class Phase7KeepOpen(MemoryStream inner) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
}
