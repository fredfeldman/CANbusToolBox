using System.Text;
using CanToolBox.Adapters.Slcan;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class SlcanProtocolTests
{
    [Fact]
    public void EncodesClassicStandardFrame() =>
        Assert.Equal("t1233112233", SlcanProtocol.EncodeFrame(CanFrame.Classic(0x123, new byte[] { 0x11, 0x22, 0x33 })));

    [Fact]
    public void EncodesExtendedFrame() =>
        Assert.Equal("T1F33445521122", SlcanProtocol.EncodeFrame(CanFrame.Classic(0x1F334455, new byte[] { 0x11, 0x22 }, extended: true)));

    [Fact]
    public void EncodesRemoteFrame() =>
        Assert.Equal("r7DF8", SlcanProtocol.EncodeFrame(CanFrame.Remote(0x7DF, 8)));

    [Fact]
    public void EncodesFdFrameWithBitRateSwitch()
    {
        string line = SlcanProtocol.EncodeFrame(CanFrame.Fd(0x100, new byte[12]));
        Assert.Equal("b1009" + new string('0', 24), line);
    }

    [Fact]
    public void RefusesXlFrames() =>
        Assert.Throws<NotSupportedException>(() => SlcanProtocol.EncodeFrame(CanFrame.XlFrame(0x10, new byte[4], default)));

    [Fact]
    public void DecodesFrameWithTimestamp()
    {
        Assert.True(SlcanProtocol.TryDecodeFrame("t12320102EA60", out CanFrame? frame, out int? ts));
        Assert.Equal(0x123u, frame!.Id);
        Assert.Equal(new byte[] { 0x01, 0x02 }, frame.Data.ToArray());
        Assert.Equal(0xEA60, ts);
    }

    [Fact]
    public void DecodesFdFrame()
    {
        // FD DLC 9 means 12 data bytes.
        Assert.True(SlcanProtocol.TryDecodeFrame("D123456789" + new string('A', 24), out CanFrame? frame, out _));
        Assert.Equal(FrameFormat.Fd, frame!.Format);
        Assert.True(frame.IsExtended);
        Assert.False(frame.BitRateSwitch);
        Assert.Equal(12, frame.Length);
        Assert.Equal(0x12345678u, frame.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x123")]
    [InlineData("t12")]
    [InlineData("t1232011")]     // too few data digits
    [InlineData("t12320102EA")]  // neither data alone nor data + 4-digit timestamp
    [InlineData("t8001FF")]      // 0x800 does not fit 11 bits
    [InlineData("t1231GG")]
    public void RejectsMalformedLines(string line) => Assert.False(SlcanProtocol.TryDecodeFrame(line, out _, out _));

    [Fact]
    public void RoundTripsThroughEncodeAndDecode()
    {
        CanFrame[] frames =
        [
            CanFrame.Classic(0x7FF, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }),
            CanFrame.Classic(0x0, ReadOnlyMemory<byte>.Empty, extended: true),
            CanFrame.Remote(0x1ABCDEF0, 3, extended: true),
            CanFrame.Fd(0x55, new byte[64], bitRateSwitch: false),
        ];
        foreach (CanFrame frame in frames)
        {
            Assert.True(SlcanProtocol.TryDecodeFrame(SlcanProtocol.EncodeFrame(frame), out CanFrame? back, out _));
            Assert.True(frame.ContentEquals(back), $"{frame} came back as {back}");
        }
    }

    [Fact]
    public void ReplyReaderSplitsOkErrorAckAndFrames()
    {
        var reader = new SlcanReplyReader();
        var replies = new List<SlcanReply>();
        reader.Feed(Encoding.ASCII.GetBytes("\r\az\rt1230\r\nV1013\r"), replies);
        Assert.Equal(
            [SlcanReplyKind.Ok, SlcanReplyKind.Error, SlcanReplyKind.TransmitAck, SlcanReplyKind.Frame, SlcanReplyKind.Other],
            replies.Select(r => r.Kind));
        Assert.Equal("t1230", replies[3].Text);
    }

    [Fact]
    public void ReplyReaderHandlesLinesSplitAcrossReads()
    {
        var reader = new SlcanReplyReader();
        var replies = new List<SlcanReply>();
        reader.Feed(Encoding.ASCII.GetBytes("t12"), replies);
        Assert.Empty(replies);
        reader.Feed(Encoding.ASCII.GetBytes("30\r"), replies);
        Assert.Equal("t1230", Assert.Single(replies).Text);
    }

    [Fact]
    public void UnsupportedBitrateIsRefusedBeforeTalkingToTheDevice() =>
        Assert.Throws<ArgumentException>(() => SlcanProtocol.SetNominalBitrateCommand(333_000));
}

public class SlcanChannelTests
{
    private static readonly DeviceInfo Device = new(SlcanAdapter.AdapterId, "FAKE", "Fake SLCAN", SlcanAdapter.Capabilities);

    [Fact]
    public async Task OpenSendsBitrateThenOpenAndReportsFirmware()
    {
        using var device = new FakeSlcanDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig { NominalBitrate = 250_000 });

        Assert.Equal("V1013", channel.FirmwareVersion);
        string[] commands = device.Commands.Where(c => c.Length > 0).ToArray();
        Assert.Equal(["C", "V", "S5", "O"], commands);
        Assert.Equal(BusState.ErrorActive, channel.Status.State);
    }

    [Fact]
    public async Task ListenOnlyUsesLCommandAndFdSetsDataBitrate()
    {
        using var device = new FakeSlcanDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device,
            new BusConfig { NominalBitrate = 500_000, FdEnabled = true, DataBitrate = 2_000_000, ListenOnly = true });

        Assert.Equal(["C", "V", "S6", "Y2", "L"], device.Commands.Where(c => c.Length > 0));
    }

    [Fact]
    public void RefusedDataBitrateMeansNoFdFirmware()
    {
        using var device = new FakeSlcanDevice { Refuse = { "Y2" } };
        var ex = Assert.Throws<SlcanException>(() =>
            SlcanChannel.Open(device, Device, new BusConfig { FdEnabled = true, DataBitrate = 2_000_000 }));
        Assert.Contains("CAN FD", ex.Message);
    }

    [Fact]
    public void SilentDeviceTimesOut()
    {
        using var device = new FakeSlcanDevice { Silent = true };
        Assert.Throws<SlcanException>(() =>
            SlcanChannel.Open(device, Device, new BusConfig(), commandTimeout: TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task ReceivedLinesBecomeFrames()
    {
        using var device = new FakeSlcanDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig { Channel = 3 });

        device.SendToHost("t1232ABCD\rT1FFFFFFF0\r");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CanFrame first = await channel.Received.ReadAsync(cts.Token);
        CanFrame second = await channel.Received.ReadAsync(cts.Token);
        Assert.Equal(0x123u, first.Id);
        Assert.Equal(3, first.Channel);
        Assert.Equal(new byte[] { 0xAB, 0xCD }, first.Data.ToArray());
        Assert.True(second.IsExtended);
    }

    [Fact]
    public async Task SendWritesLineAndEchoes()
    {
        using var device = new FakeSlcanDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig());

        await channel.SendAsync(CanFrame.Classic(0x7DF, new byte[] { 0x02, 0x01, 0x0C }));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CanFrame echo = await channel.Received.ReadAsync(cts.Token);
        Assert.Equal(FrameDirection.TxEcho, echo.Direction);
        Assert.Contains("t7DF302010C", device.Commands);
    }

    [Fact]
    public async Task CloseSendsCloseCommand()
    {
        using var device = new FakeSlcanDevice();
        SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig());
        int before = device.Commands.Count;
        await channel.DisposeAsync();
        Assert.Equal("C", device.Commands.Skip(before).Single());
    }
}

/// <summary>
/// A pretend SLCAN device: answers each command line with OK (or BEL for refused ones),
/// answers V with a version, and lets a test push frame lines to the host.
/// </summary>
internal sealed class FakeSlcanDevice : Stream
{
    private readonly object _lock = new();
    private readonly Queue<byte> _toHost = new();
    private readonly StringBuilder _line = new();
    private readonly List<string> _commands = [];
    private bool _disposed;

    public HashSet<string> Refuse { get; } = [];

    public bool Silent { get; init; }

    public bool ReleasedByHost { get; private set; }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_lock) return [.. _commands];
        }
    }

    public void SendToHost(string text)
    {
        lock (_lock)
        {
            foreach (byte b in Encoding.ASCII.GetBytes(text)) _toHost.Enqueue(b);
            Monitor.PulseAll(_lock);
        }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override bool CanTimeout => true;
    public override int ReadTimeout { get; set; } = 100;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_toHost.Count == 0 && !Monitor.Wait(_lock, ReadTimeout))
            {
                throw new TimeoutException();
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
            int n = 0;
            while (n < count && _toHost.Count > 0) buffer[offset + n++] = _toHost.Dequeue();
            return n == 0 ? throw new TimeoutException() : n;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        string reply = string.Empty;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int i = offset; i < offset + count; i++)
            {
                char c = (char)buffer[i];
                if (c != '\r')
                {
                    _line.Append(c);
                    continue;
                }

                string command = _line.ToString();
                _line.Clear();
                _commands.Add(command);
                if (Silent) continue;
                if (Refuse.Contains(command)) reply += "\a";
                else if (command == "V") reply += "V1013\r";
                else if (command.Length > 0 && command[0] is 't' or 'T' or 'r' or 'R' or 'd' or 'D' or 'b' or 'B') reply += command[0] is 'T' or 'R' or 'D' or 'B' ? "Z\r" : "z\r";
                else reply += "\r";
            }
        }

        if (reply.Length > 0) SendToHost(reply);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_lock)
        {
            _disposed = true;
            ReleasedByHost = true;
            Monitor.PulseAll(_lock);
        }

        base.Dispose(disposing);
    }
}
