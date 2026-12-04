using System.Text;
using CanToolBox.Core;
using CanToolBox.Logging;

namespace CanToolBox.Tests;

public class Mf4Tests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void FileHasTheMdf4Layout()
    {
        var stream = new MemoryStream();
        using (var writer = new Mf4LogWriter(new KeepOpen(stream), new LogWriterOptions(Start, 0)))
        {
            writer.Write(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }) with { TimestampNs = 1_000_000 });
        }

        byte[] file = stream.ToArray();
        Assert.Equal("MDF     ", Encoding.ASCII.GetString(file, 0, 8));
        Assert.Equal("4.10    ", Encoding.ASCII.GetString(file, 8, 8));
        Assert.Equal(410, BitConverter.ToUInt16(file, 28));
        Assert.Equal("##HD", Encoding.ASCII.GetString(file, 64, 4));
        string all = Encoding.UTF8.GetString(file);
        foreach (string name in new[] { "CAN_DataFrame.ID", "CAN_DataFrame.DataBytes", "CAN_DataFrame.BusChannel", "CAN_RemoteFrame", "CAN_ErrorFrame", "LIN_Frame.Checksum", "Timestamp" })
        {
            Assert.Contains(name, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void UnfinishedFileIsStillReadable()
    {
        // The writer is never closed, as after a crash: the header says "UnFinMF " and the data block length is unset.
        var stream = new MemoryStream();
        var writer = new Mf4LogWriter(new KeepOpen(stream), new LogWriterOptions(Start, 0));
        for (int i = 0; i < 100; i++) writer.Write(CanFrame.Classic((uint)i, new byte[] { (byte)i }) with { TimestampNs = i * 1_000_000L });
        stream.Flush();

        using var reader = new Mf4LogReader(new MemoryStream(stream.ToArray()));
        Assert.True(reader.Unfinished);
        List<CanFrame> frames = reader.ReadFrames().ToList();
        Assert.Equal(100, frames.Count);
        Assert.Equal(99u, frames[^1].Id);
        Assert.Equal(99_000_000, frames[^1].TimestampNs);
        Assert.Equal(Start, reader.StartTime);
    }

    [Fact]
    public void ManyFramesStayInOrder()
    {
        var stream = new MemoryStream();
        using (var writer = new Mf4LogWriter(new KeepOpen(stream), new LogWriterOptions(Start, 0)))
        {
            for (int i = 0; i < 5000; i++)
            {
                CanFrame f = (i % 3) switch
                {
                    0 => CanFrame.Classic(0x100, new byte[] { (byte)i }),
                    1 => CanFrame.Fd(0x200, new byte[16]),
                    _ => CanFrame.Lin(0x20, new byte[] { (byte)i }),
                };
                writer.Write(f with { TimestampNs = i * 10_000L, Channel = 1 + i % 3 });
            }
        }

        using var reader = new Mf4LogReader(new MemoryStream(stream.ToArray()));
        List<CanFrame> back = reader.ReadFrames().ToList();
        Assert.Equal(5000, back.Count);
        for (int i = 0; i < back.Count; i++)
        {
            Assert.Equal(i * 10_000L, back[i].TimestampNs);
            Assert.Equal(1 + i % 3, back[i].Channel);
        }
    }

    [Fact]
    public void NotAnMdfFileIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => new Mf4LogReader(new MemoryStream(new byte[100])));
    }

    /// <summary>Lets a test read the memory stream after the writer disposed its stream.</summary>
    private sealed class KeepOpen(MemoryStream inner) : Stream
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
}
