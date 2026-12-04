using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CanToolBox.Adapters.Network;
using CanToolBox.Core;

namespace CanToolBox.Tests;

public class NetworkEndpointTests
{
    [Theory]
    [InlineData("socketcand://192.168.1.10/can0", BridgeKind.Socketcand, "192.168.1.10", 29536, "can0", 0)]
    [InlineData("socketcand://pi.local:3000/vcan1", BridgeKind.Socketcand, "pi.local", 3000, "vcan1", 0)]
    [InlineData("cannelloni://10.0.0.2", BridgeKind.Cannelloni, "10.0.0.2", 20000, "", 20000)]
    [InlineData("cannelloni://10.0.0.2:21000?local=22000", BridgeKind.Cannelloni, "10.0.0.2", 21000, "", 22000)]
    public void UrlsParseAndRoundTrip(string url, BridgeKind kind, string host, int port, string bus, int local)
    {
        NetworkEndpoint e = NetworkEndpoint.Parse(url);
        Assert.Equal(new NetworkEndpoint(kind, host, port, bus, local), e);
        Assert.Equal(e, NetworkEndpoint.Parse(e.Url));
        Assert.Equal(e.Url, e.ToDevice().DeviceId);
    }

    [Theory]
    [InlineData("socketcand://192.168.1.10")]
    [InlineData("http://192.168.1.10/can0")]
    [InlineData("cannelloni://10.0.0.2?remote=5")]
    [InlineData("")]
    public void BadUrlsAreRefused(string url) => Assert.False(NetworkEndpoint.TryParse(url, out _, out _));

    [Fact]
    public void SocketcandBeaconsListTheirBuses()
    {
        const string beacon = "<CANBeacon name=\"pi\" type=\"SocketCAN\" description=\"socketcand\"><URL>can://192.168.1.10:29536</URL><Bus name=\"can0\"/><Bus name=\"can1\"/></CANBeacon>";
        var found = NetworkAdapter.ParseBeacon(beacon);
        Assert.Equal(["socketcand://192.168.1.10:29536/can0", "socketcand://192.168.1.10:29536/can1"], found.Select(f => f.Endpoint.Url));
        Assert.All(found, f => Assert.Equal("pi", f.Name));
        Assert.Empty(NetworkAdapter.ParseBeacon("not xml"));
    }
}

public class SocketcandTests
{
    [Theory]
    [InlineData("frame 123 1712345678.123456 11223344", 0x123u, false, "11223344")]
    [InlineData("frame 123 1712345678.123456 11 22 33 44", 0x123u, false, "11223344")]
    [InlineData("frame 1ABCDEF0 0.5 ", 0x1ABCDEF0u, true, "")]
    [InlineData("frame 00000123 0.5 AA", 0x123u, true, "AA")]
    public void FramesParse(string element, uint id, bool extended, string hex)
    {
        CanFrame frame = SocketcandChannel.ParseFrame(element)!;
        Assert.Equal(id, frame.Id);
        Assert.Equal(extended, frame.IsExtended);
        Assert.Equal(hex, Convert.ToHexString(frame.Data.Span));
    }

    [Fact]
    public void SendIsWrittenWithSpacedBytes()
    {
        Assert.Equal("< send 123 3 01 02 FF >", SocketcandChannel.FormatSend(CanFrame.Classic(0x123, new byte[] { 1, 2, 0xFF })));
        Assert.Equal("< send 1ABCDEF0 0 >", SocketcandChannel.FormatSend(CanFrame.Classic(0x1ABCDEF0, ReadOnlyMemory<byte>.Empty, extended: true)));
    }

    [Fact]
    public async Task TalksToAServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = new ConcurrentQueue<string>();
        Task server = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream s = client.GetStream();
            var reader = new SocketcandChannel.ElementReader(s);
            async Task Say(string text) => await s.WriteAsync(Encoding.ASCII.GetBytes(text));
            await Say("< hi >");
            Assert.Equal("open vcan0", await reader.ReadAsync(default));
            await Say("< ok >");
            Assert.Equal("rawmode", await reader.ReadAsync(default));
            await Say("< ok >< frame 321 1.000000 DEADBEEF >");
            await Say("< frame 18FF0001 1.0");
            await Say("10000 0102 >");
            string? sent = await reader.ReadAsync(default);
            received.Enqueue(sent!);
            await Task.Delay(200);
        });

        var adapter = new NetworkAdapter(() => [NetworkEndpoint.Socketcand("127.0.0.1", "vcan0", port)], listenForBeacons: false);
        DeviceInfo device = (await adapter.EnumerateAsync()).Single();
        await using IBusChannel channel = await adapter.OpenAsync(device, new BusConfig());
        CanFrame first = await channel.Received.ReadAsync();
        Assert.Equal("321#DEADBEEF", CandumpText.Format(first));
        CanFrame second = await channel.Received.ReadAsync();
        Assert.Equal("18FF0001#0102", CandumpText.Format(second));

        await channel.SendAsync(CanFrame.Classic(0x7DF, new byte[] { 0x02, 0x01, 0x0C }));
        CanFrame echo = await channel.Received.ReadAsync();
        Assert.Equal(FrameDirection.TxEcho, echo.Direction);
        await server;
        Assert.Equal("send 7DF 3 02 01 0C", received.Single());
        await Assert.ThrowsAsync<NotSupportedException>(async () => await channel.SendAsync(CanFrame.Remote(0x123)));
        listener.Stop();
        adapter.Dispose();
    }

    [Fact]
    public async Task RefusedOpenSaysWhy()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream s = client.GetStream();
            await s.WriteAsync("< hi >"u8.ToArray());
            await new SocketcandChannel.ElementReader(s).ReadAsync(default);
            await s.WriteAsync("< error could not open bus >"u8.ToArray());
            await Task.Delay(200);
        });

        var adapter = new NetworkAdapter(listenForBeacons: false);
        var ex = await Assert.ThrowsAsync<IOException>(async () => await adapter.OpenAsync(NetworkEndpoint.Socketcand("127.0.0.1", "can9", port).ToDevice(), new BusConfig()));
        Assert.Contains("could not open bus", ex.Message, StringComparison.Ordinal);
        await server;
        listener.Stop();
    }
}

public class CannelloniTests
{
    [Fact]
    public void PacketsRoundTrip()
    {
        CanFrame[] frames =
        [
            CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }),
            CanFrame.Classic(0x1ABCDEF0, new byte[8], extended: true),
            CanFrame.Remote(0x456, 4),
            CanFrame.Fd(0x200, new byte[64], bitRateSwitch: true, errorStateIndicator: true),
            CanFrame.Fd(0x18DA00F1, new byte[12], extended: true, bitRateSwitch: false),
        ];
        byte[] packet = CannelloniChannel.BuildPacket(7, frames);
        Assert.Equal([2, 0, 7, 0, 5], packet[..5]);
        Assert.Equal([0x00, 0x00, 0x01, 0x23, 0x03, 1, 2, 3], packet[5..13]);
        List<CanFrame> back = CannelloniChannel.ParsePacket(packet)!;
        Assert.Equal(frames.Length, back.Count);
        for (int i = 0; i < frames.Length; i++) Assert.True(frames[i].ContentEquals(back[i]), $"frame {i}: {frames[i]} vs {back[i]}");
        Assert.Null(CannelloniChannel.ParsePacket(packet[..^1]));
        Assert.Null(CannelloniChannel.ParsePacket([1, 0, 0, 0, 0]));
    }

    [Fact]
    public async Task ExchangesDatagramsWithAPeer()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int peerPort = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        int localPort;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) localPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        var adapter = new NetworkAdapter(listenForBeacons: false);
        await using IBusChannel channel = await adapter.OpenAsync(NetworkEndpoint.Cannelloni("127.0.0.1", peerPort, localPort).ToDevice(), new BusConfig { FdEnabled = true });

        await channel.SendAsync(CanFrame.Fd(0x300, new byte[] { 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 0, 0 }));
        UdpReceiveResult got = await peer.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0x300u, CannelloniChannel.ParsePacket(got.Buffer)!.Single().Id);
        Assert.Equal(FrameDirection.TxEcho, (await channel.Received.ReadAsync()).Direction);

        byte[] packet = CannelloniChannel.BuildPacket(1, [CanFrame.Classic(0x7E8, new byte[] { 0x03, 0x41, 0x0D, 0x37 })]);
        await peer.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, localPort));
        CanFrame frame = await channel.Received.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("7E8#03410D37", CandumpText.Format(frame));
        Assert.Equal(FrameDirection.Rx, frame.Direction);
    }
}
