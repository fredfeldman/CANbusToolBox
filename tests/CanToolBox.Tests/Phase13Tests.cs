using System.Net;
using System.Net.Sockets;
using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Diagnostics;
using Xunit;

namespace CanToolBox.Tests;

public class DoIpMessageTests
{
    [Fact]
    public void HeadersRoundTripAndBadPatternsAreRefused()
    {
        DoIpMessage m = DoIpMessage.Diagnostic(0x0E80, 0x1001, [0x22, 0xF1, 0x90]);
        byte[] bytes = m.ToBytes();
        Assert.Equal(new byte[] { 0x02, 0xFD, 0x80, 0x01, 0, 0, 0, 7, 0x0E, 0x80, 0x10, 0x01, 0x22, 0xF1, 0x90 }, bytes);
        DoIpMessage back = DoIpMessage.FromDatagram(bytes)!;
        Assert.Equal(0x0E80, back.SourceAddress);
        Assert.Equal(0x1001, back.TargetAddress);
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x90 }, back.UserData.ToArray());
        Assert.Equal("Diagnostic message 0x0E80 → 0x1001: 22 F1 90", back.ToString());

        bytes[1] = 0x00;
        Assert.Equal(DoIp.NackIncorrectPattern, Assert.Throws<DoIpHeaderException>(() => DoIpMessage.FromDatagram(bytes)).NackCode);
        byte[] shortened = m.ToBytes()[..^1];
        DoIpHeaderException wrongLength = Assert.Throws<DoIpHeaderException>(() => DoIpMessage.FromDatagram(shortened));
        Assert.Equal(DoIp.NackInvalidPayloadLength, wrongLength.NackCode);
        Assert.True(wrongLength.MustClose);
    }

    [Fact]
    public async Task ATooLongPayloadIsSkippedAndTheNextMessageStillReads()
    {
        using var stream = new MemoryStream([.. new DoIpMessage(DoIp.DiagnosticMessage, new byte[100]).ToBytes(), .. new DoIpMessage(DoIp.AliveCheckRequest, []).ToBytes()]);
        DoIpHeaderException tooLong = await Assert.ThrowsAsync<DoIpHeaderException>(() => DoIpMessage.ReadAsync(stream, 50, default));
        Assert.Equal(DoIp.NackMessageTooLarge, tooLong.NackCode);
        Assert.False(tooLong.MustClose);
        Assert.Equal(DoIp.AliveCheckRequest, (await DoIpMessage.ReadAsync(stream, 50, default))!.PayloadType);
        Assert.Null(await DoIpMessage.ReadAsync(stream, 50, default));
    }

    [Fact]
    public void RecordsRoundTrip()
    {
        byte[] eid = [1, 2, 3, 4, 5, 6];
        var from = new IPEndPoint(IPAddress.Loopback, 13400);
        DoIpEntity entity = DoIpEntity.Parse(from, new DoIpMessage(DoIp.VehicleAnnouncement, DoIpEntity.Payload("WVWZZZ1JZXW000001", 0x1010, eid, eid, 0x10, 0)))!;
        Assert.Equal("WVWZZZ1JZXW000001", entity.Vin);
        Assert.Equal(0x1010, entity.LogicalAddress);
        Assert.Equal("01:02:03:04:05:06", entity.EidText);
        Assert.Equal("routing activation for central security", entity.FurtherActionText);
        Assert.Equal((byte)0, entity.SyncStatus);

        var activation = new DoIpRoutingActivation(0x0E80, 0x1000, DoIp.RoutingActivated);
        Assert.Equal(activation, DoIpRoutingActivation.Parse(activation.ToMessage()));
        Assert.Equal("activated (tester 0x0E80, entity 0x1000)", activation.ToString());
        var status = new DoIpEntityStatus(true, 4, 1, 4099);
        Assert.Equal(status, DoIpEntityStatus.Parse(status.ToMessage()));
        Assert.Equal("gateway, 1 of 4 connections open, messages up to 4,099 bytes", status.ToString());
    }

    [Theory]
    [InlineData("192.168.0.10", "192.168.0.10", 13400)]
    [InlineData("127.0.0.1:5000", "127.0.0.1", 5000)]
    [InlineData("ecu.local", "ecu.local", 13400)]
    [InlineData("ecu.local:13401", "ecu.local", 13401)]
    [InlineData("[::1]:6000", "::1", 6000)]
    public void HostsParse(string text, string host, int port) => Assert.Equal((host, port), DoIp.ParseHost(text));

    [Fact]
    public void AddressesParse()
    {
        Assert.Equal(0x0E80, DoIp.ParseAddress("0E80"));
        Assert.Equal(0x1001, DoIp.ParseAddress("0x1001"));
        Assert.Contains("hex logical address", Assert.Throws<FormatException>(() => DoIp.ParseAddress("tester")).Message);
        Assert.True(DoIp.IsTesterAddress(0x0E80));
        Assert.False(DoIp.IsTesterAddress(0x1001));
    }
}

public sealed class DoIpGatewayTests : IAsyncLifetime
{
    private DemoDoIpGateway _demo = null!;

    private int TcpPort => _demo.Gateway.TcpEndPoint.Port;

    private int UdpPort => _demo.Gateway.UdpEndPoint!.Port;

    public Task InitializeAsync()
    {
        _demo = DemoDoIpGateway.Start(IPAddress.Loopback, 0, 0);
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _demo.DisposeAsync().AsTask();

    private Task<DoIpConnection> ConnectAsync(ushort tester = DoIp.DefaultTesterAddress, byte activationType = 0) =>
        DoIpConnection.ConnectAsync(new DoIpConnectionOptions { Host = "127.0.0.1", Port = TcpPort, TesterAddress = tester, ActivationType = activationType, ControlTimeout = TimeSpan.FromSeconds(10) }); // a loaded CI runner has missed 2 s

    private static UdsClient Patient(UdsClient uds)
    {
        uds.ResponseTimeout = TimeSpan.FromSeconds(5);
        return uds;
    }

    [Fact]
    public async Task DiscoveryFindsTheGatewayByAddressVinAndEid()
    {
        var at = new DoIpDiscoveryOptions { Address = IPAddress.Loopback, Port = UdpPort, Listen = TimeSpan.FromMilliseconds(500) };
        DoIpEntity entity = Assert.Single(await DoIpDiscovery.DiscoverAsync(at));
        Assert.Equal(DemoEcu.Vin, entity.Vin);
        Assert.Equal(DemoDoIpGateway.GatewayAddress, entity.LogicalAddress);
        Assert.Equal(DemoDoIpGateway.Eid, entity.Eid);
        Assert.Equal(UdpPort, entity.EndPoint.Port);

        Assert.Single(await DoIpDiscovery.DiscoverAsync(at with { Vin = DemoEcu.Vin }));
        Assert.Empty(await DoIpDiscovery.DiscoverAsync(at with { Vin = "WVWZZZ1JZXW000001" }));
        Assert.Single(await DoIpDiscovery.DiscoverAsync(at with { Eid = DemoDoIpGateway.Eid }));

        // Without an address: every network's broadcast and this PC.
        Assert.Contains(await DoIpDiscovery.DiscoverAsync(new DoIpDiscoveryOptions { Port = UdpPort, Listen = TimeSpan.FromMilliseconds(500) }), e => e.Vin == DemoEcu.Vin);
    }

    [Fact]
    public async Task EntityStatusAndPowerModeAnswer()
    {
        var at = new IPEndPoint(IPAddress.Loopback, UdpPort);
        DoIpEntityStatus status = await DoIpDiscovery.GetEntityStatusAsync(at);
        Assert.True(status.IsGateway);
        Assert.Equal(0, status.OpenSockets);
        Assert.Equal(4099u, status.MaxDataSize);
        Assert.Equal(1, await DoIpDiscovery.GetPowerModeAsync(at));

        await using DoIpConnection connection = await ConnectAsync();
        Assert.Equal(1, (await DoIpDiscovery.GetEntityStatusAsync(at)).OpenSockets);
    }

    [Fact]
    public async Task UdsRunsOverDoIpToEveryEcuBehindTheGateway()
    {
        await using DoIpConnection connection = await ConnectAsync();
        Assert.Equal(DemoDoIpGateway.GatewayAddress, connection.Activation.EntityAddress);
        var traffic = new List<DoIpTraffic>();
        connection.Traffic += (_, t) =>
        {
            lock (traffic) traffic.Add(t);
        };

        UdsClient engine = Patient(connection.OpenUds(DemoDoIpGateway.EngineAddress));
        Assert.Equal(DemoEcu.Vin, Encoding.ASCII.GetString(await engine.ReadDataAsync(0xF190)));
        await engine.StartSessionAsync(3);
        Assert.True(await engine.UnlockAsync(1, new SeedKeyAlgorithms.DemoSeedKey()));
        Assert.Equal(3, (await engine.ReadDtcsAsync()).Dtcs.Count);
        Assert.Equal(0x31, (await Assert.ThrowsAsync<UdsNegativeResponseException>(() => engine.ReadDataAsync(0x1234))).Code);

        // A routine that answers "response pending" first, passed through by the gateway.
        await engine.RoutineAsync(1, 0x0202);
        Assert.Equal(new byte[] { 0x00, 0x01 }, await engine.RoutineAsync(3, 0x0202)); // passed

        // The body controller: extended addressing on CAN, a multi-frame answer.
        UdsClient body = Patient(connection.OpenUds(DemoDoIpGateway.BodyAddress));
        Assert.Equal(120, (await body.ReadDataAsync(0x0301)).Length);

        // The gateway answers for itself.
        UdsClient gateway = Patient(connection.OpenUds(DemoDoIpGateway.GatewayAddress));
        Assert.Equal("Demo DoIP gateway", Encoding.ASCII.GetString(await gateway.ReadDataAsync(0xF197)));
        Assert.Empty(await gateway.TesterPresentAsync());

        lock (traffic)
        {
            Assert.Contains(traffic, t => t.Sent && t.Message.PayloadType == DoIp.DiagnosticMessage);
            Assert.Contains(traffic, t => !t.Sent && t.Message.PayloadType == DoIp.DiagnosticAck);
        }
    }

    [Fact]
    public async Task FlashingWorksOverDoIp()
    {
        await using DoIpConnection connection = await ConnectAsync();
        UdsClient uds = Patient(connection.OpenUds(DemoDoIpGateway.EngineAddress));
        byte[] data = Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray();
        var steps = new List<string>();
        await new UdsFlasher(uds).FlashAsync(
            FirmwareImage.FromBytes(0x0002_0000, data),
            new FlashOptions { SeedKey = new SeedKeyAlgorithms.DemoSeedKey(), VerifyByUpload = true, ResetAfter = false },
            new InlineProgress<FlashProgress>(p => steps.Add(p.Step)));
        Assert.Equal("Done", steps[^1]);
        Assert.Equal(data, await uds.UploadAsync(0x0002_0000, (uint)data.Length));
    }

    [Fact]
    public async Task AnUnknownTargetIsRefusedAndTheConnectionStays()
    {
        await using DoIpConnection connection = await ConnectAsync();
        UdsClient nobody = connection.OpenUds(0x1234);
        DoIpException refused = await Assert.ThrowsAsync<DoIpException>(() => nobody.ReadDataAsync(0xF190));
        Assert.Equal("0x1234 refused the message: unknown target address.", refused.Message);
        Assert.True(connection.IsOpen);
        Assert.Equal(DemoEcu.Vin, Encoding.ASCII.GetString(await Patient(connection.OpenUds(DemoDoIpGateway.EngineAddress)).ReadDataAsync(0xF190)));
    }

    [Fact]
    public async Task RoutingActivationRefusesWhatTheStandardSays()
    {
        Assert.Equal("Routing activation denied: unknown source address.", (await Assert.ThrowsAsync<DoIpException>(() => ConnectAsync(tester: 0x1234))).Message);
        Assert.Equal("Routing activation denied: unsupported activation type.", (await Assert.ThrowsAsync<DoIpException>(() => ConnectAsync(activationType: 0x05))).Message);

        // The same tester again while the first connection still answers its alive checks.
        await using (DoIpConnection first = await ConnectAsync())
        {
            Assert.Contains("active on another connection", (await Assert.ThrowsAsync<DoIpException>(() => ConnectAsync())).Message);
            Assert.True(first.IsOpen);
        }

        // Once it is gone, the address is free again.
        await using DoIpConnection again = await ConnectAsync();
        Assert.True(again.IsOpen);
    }

    [Fact]
    public async Task ATesterThatDoesNotAnswerTheAliveCheckLosesItsConnection()
    {
        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, TcpPort);
        NetworkStream stream = silent.GetStream();
        await stream.WriteAsync(DoIpMessage.RoutingActivation(DoIp.DefaultTesterAddress, 0).ToBytes());
        DoIpMessage answer = (await DoIpMessage.ReadAsync(stream, 1000, default))!;
        Assert.True(DoIpRoutingActivation.Parse(answer)!.IsActivated);

        // A second connection with the same address: the gateway checks the first, which never answers.
        await using DoIpConnection second = await ConnectAsync();
        Assert.Equal(DoIp.AliveCheckRequest, (await DoIpMessage.ReadAsync(stream, 1000, default))!.PayloadType);
        Assert.Null(await DoIpMessage.ReadAsync(stream, 1000, default));
        Assert.True(second.IsOpen);
    }

    [Fact]
    public async Task TheGatewayGoingAwayEndsPendingRequests()
    {
        DoIpConnection connection = await ConnectAsync();
        var closed = new TaskCompletionSource<string>();
        connection.Closed += (_, why) => closed.TrySetResult(why);
        UdsClient uds = connection.OpenUds(DemoDoIpGateway.EngineAddress);
        uds.ResponseTimeout = TimeSpan.FromSeconds(10);
        await _demo.Gateway.DisposeAsync();
        Assert.Equal("The DoIP entity closed the connection.", await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        UdsTransportException ex = await Assert.ThrowsAnyAsync<UdsTransportException>(() => uds.ReadDataAsync(0xF190));
        Assert.IsType<DoIpException>(ex);
        Assert.False(connection.IsOpen);
        await connection.DisposeAsync();
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

/// <summary>The gateway's refusals, seen from a raw socket.</summary>
public sealed class DoIpGatewayProtocolTests : IAsyncLifetime
{
    private readonly DoIpGateway _gateway = new(new DoIpGatewayOptions { TcpPort = 0, UdpPort = 0, Vin = "TESTVIN0000000001", InitialInactivity = TimeSpan.FromMilliseconds(300) }, null);

    public Task InitializeAsync()
    {
        _gateway.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _gateway.DisposeAsync().AsTask();

    private async Task<NetworkStream> OpenAsync(TcpClient client)
    {
        await client.ConnectAsync(IPAddress.Loopback, _gateway.TcpEndPoint.Port);
        return client.GetStream();
    }

    private static Task<DoIpMessage?> ReadAsync(NetworkStream stream) => DoIpMessage.ReadAsync(stream, 4096, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

    [Fact]
    public async Task AConnectionThatNeverActivatesIsClosed()
    {
        using var client = new TcpClient();
        NetworkStream stream = await OpenAsync(client);
        Assert.Null(await ReadAsync(stream));
    }

    [Fact]
    public async Task ABadHeaderGetsANackAndTheConnectionCloses()
    {
        using var client = new TcpClient();
        NetworkStream stream = await OpenAsync(client);
        await stream.WriteAsync(new byte[] { 0x02, 0x02, 0x00, 0x05, 0, 0, 0, 0 });
        DoIpMessage nack = (await ReadAsync(stream))!;
        Assert.Equal(DoIp.GenericNack, nack.PayloadType);
        Assert.Equal(DoIp.NackIncorrectPattern, nack.Payload[0]);
        Assert.Null(await ReadAsync(stream));
    }

    [Fact]
    public async Task UnknownTypesGetANackAndTheConnectionStays()
    {
        using var client = new TcpClient();
        NetworkStream stream = await OpenAsync(client);
        await stream.WriteAsync(new DoIpMessage(0x1234, [1, 2]).ToBytes());
        Assert.Equal(DoIp.NackUnknownPayloadType, (await ReadAsync(stream))!.Payload[0]);
        await stream.WriteAsync(DoIpMessage.RoutingActivation(0x0E00, 0).ToBytes());
        Assert.True(DoIpRoutingActivation.Parse((await ReadAsync(stream))!)!.IsActivated);
    }

    [Fact]
    public async Task ADiagnosticMessageBeforeRoutingIsRefusedAndClosed()
    {
        using var client = new TcpClient();
        NetworkStream stream = await OpenAsync(client);
        await stream.WriteAsync(DoIpMessage.Diagnostic(0x0E80, 0x1000, [0x3E, 0x00]).ToBytes());
        DoIpMessage nack = (await ReadAsync(stream))!;
        Assert.Equal(DoIp.DiagnosticNack, nack.PayloadType);
        Assert.Equal(DoIp.DiagInvalidSource, nack.Payload[4]);
        Assert.Null(await ReadAsync(stream));
    }

    [Fact]
    public async Task ADatagramWithAWrongLengthGetsANack()
    {
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendToAsync(new DoIpMessage(DoIp.VehicleIdRequest, [1]).ToBytes(), SocketFlags.None, _gateway.UdpEndPoint!);
        byte[] buffer = new byte[100];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int n = (await udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token)).ReceivedBytes;
        DoIpMessage nack = DoIpMessage.FromDatagram(buffer.AsSpan(0, n))!;
        Assert.Equal(DoIp.GenericNack, nack.PayloadType);
        Assert.Equal(DoIp.NackInvalidPayloadLength, nack.Payload[0]);
    }
}

public sealed class DoIpCommandLineTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ctb-doip-" + Guid.NewGuid().ToString("N"));
    private DemoDoIpGateway _demo = null!;

    private string Host => $"127.0.0.1:{_demo.Gateway.TcpEndPoint.Port}";

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _demo = DemoDoIpGateway.Start(IPAddress.Loopback, 0, 0);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _demo.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, output, error, CancellationToken.None, new VirtualBusNetwork());
        return (code, output.ToString(), error.ToString());
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    [Fact]
    public async Task DiscoverFindsTheGatewayAndItsStatus()
    {
        string port = _demo.Gateway.UdpEndPoint!.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        (int code, string output, string error) = await Run("doip-discover", "--address", "127.0.0.1", "--port", port, "--listen", "500ms");
        Assert.True(code == 0, output + error);
        Assert.Contains("logical address 0x1000  VIN " + DemoEcu.Vin, output);
        Assert.Contains("status: gateway, 0 of 4 connections open", output);
        Assert.Contains("power mode: ready", output);

        (code, output, _) = await Run("doip-discover", "--address", "127.0.0.1", "--port", FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture), "--listen", "300ms");
        Assert.Equal(1, code);
        Assert.Contains("No DoIP entity answered.", output);
    }

    [Fact]
    public async Task DoipSendsRequestsAndFailsOnANegativeAnswer()
    {
        (int code, string output, string error) = await Run("doip", Host, "--target", "1001", "--timeout", "5s", "22 F1 90", "1003");
        Assert.True(code == 0, output + error);
        Assert.Contains("routing activated (tester 0x0E80, entity 0x1000)", output);
        Assert.Contains($"\"{DemoEcu.Vin}\"", output);
        Assert.Contains("← 50 03 00 32 01 F4", output);

        (code, output, _) = await Run("doip", Host, "--target", "1001", "--timeout", "5s", "22 12 34");
        Assert.Equal(1, code);
        Assert.Contains("negative: requestOutOfRange", output);

        // Without a target, the entity itself answers; without requests, it only connects.
        (code, output, _) = await Run("doip", Host, "--timeout", "5s", "22 F1 97");
        Assert.Equal(0, code);
        Assert.Contains("\"Demo DoIP gateway\"", output);
        Assert.Equal(0, (await Run("doip", Host)).Code);
    }

    [Fact]
    public async Task DoipReportsWhatCannotBeDone()
    {
        (int code, _, string error) = await Run("doip", $"127.0.0.1:{FreePort()}");
        Assert.Equal(3, code);
        Assert.Contains("Could not connect", error);
        (code, _, error) = await Run("doip", Host, "--tester", "1234");
        Assert.Equal(2, code);
        Assert.Contains("0E00 to 0FFF", error);
        (code, _, error) = await Run("doip", Host, "22 F1 9");
        Assert.Equal(2, code);
        Assert.Contains("odd number", error);
    }

    [Fact]
    public async Task TheGatewayCommandRunsTheDemoOrARealBus()
    {
        (int code, string output, string error) = await Run("doip-gateway", "--port", "0", "--duration", "300ms");
        Assert.True(code == 0, output + error);
        Assert.Contains("DoIP gateway 0x1000 on 127.0.0.1:", output);
        Assert.Contains("0x1001  Engine ECU: CAN 7E0 → 7E8", output);
        Assert.Contains("0x1002  Body controller: CAN 6F1 → 640, extended addressing", output);

        (code, output, error) = await Run("doip-gateway", "--device", "virtual:1", "--route", "1001=7E0:7E8", "--route", "1010=18DA10F1:18DAF110", "--vin", "TESTVIN0000000001", "--port", "0", "--duration", "300ms");
        Assert.True(code == 0, output + error);
        Assert.Contains("VIN TESTVIN0000000001", output);
        Assert.Contains("0x1010  ECU 0x1010: CAN 18DA10F1 → 18DAF110", output);

        Assert.Equal(2, (await Run("doip-gateway", "--route", "1001=7E0:7E8")).Code);
        Assert.Equal(2, (await Run("doip-gateway", "--device", "virtual:1")).Code);
        Assert.Contains("LOGICAL=REQUEST:RESPONSE", (await Run("doip-gateway", "--device", "virtual:1", "--route", "1001=7E0")).Error);
    }

    [Fact]
    public async Task ATestSequenceRunsOverDoIpWithoutABus()
    {
        string script = Path.Combine(_dir, "doip.csx");
        File.WriteAllText(script, $$"""
            var engine = await OpenDoIpAsync("{{Host}}", 0x1001);
            engine.ResponseTimeout = TimeSpan.FromSeconds(5);
            await Test("VIN", async () => CheckEqual("{{DemoEcu.Vin}}", Encoding.ASCII.GetString(await engine.ReadDataAsync(0xF190)), "VIN"));
            await Test("unlock", async () =>
            {
                await engine.StartSessionAsync(3);
                Check(await engine.UnlockAsync(1, SeedKey("demo")), "unlocked");
            });
            var doip = (engine.Transport as DoIpChannel)!.Connection;
            var body = doip.OpenUds(0x1002);
            body.ResponseTimeout = TimeSpan.FromSeconds(5);
            await Test("body record", async () => CheckEqual(120, (await body.ReadDataAsync(0x0301)).Length, "length"));
            """);
        (int code, string output, string error) = await Run("test", script);
        Assert.True(code == 0, output + error);
        Assert.Contains("PASSED: 3 passed, 0 failed, 0 errors", output);
    }
}

public class DiagnosticsDoIpViewModelTests
{
    [Fact]
    public async Task TheDiagnosticsTabRunsUdsOverTheDemoGateway()
    {
        await using var dispatcher = new CanToolBox.Core.FrameDispatcher();
        var vm = new CanToolBox.App.Diagnostics.DiagnosticsViewModel(() => null, dispatcher, _ => { }, new DbcEditorFileChoiceTests.NoDialogs());
        try
        {
            // No bus and no DoIP: nothing to run on.
            Assert.False(vm.ReadDidCommand.CanExecute(null));
            await vm.ToggleDemoGatewayCommand.ExecuteAsync(null);
            Assert.True(vm.IsDemoGatewayRunning);
            Assert.True(vm.UseDoIp);
            Assert.Equal("1001", vm.DoIpTargetText);
            Assert.True(vm.ConnectDoIpCommand.CanExecute(null));

            await vm.ConnectDoIpCommand.ExecuteAsync(null);
            Assert.True(vm.IsDoIpConnected, string.Join("\n", vm.Results.Select(r => r.Item + ": " + r.Value)));
            Assert.StartsWith("Connected to 127.0.0.1", vm.DoIpStatus);
            Assert.True(vm.ReadDidCommand.CanExecute(null));
            Assert.False(vm.ReadVinCommand.CanExecute(null)); // OBD-II still needs the bus

            vm.DidText = "F190";
            await vm.ReadDidCommand.ExecuteAsync(null);
            Assert.Contains(vm.Results, r => r.Value.Contains(DemoEcu.Vin, StringComparison.Ordinal));
            vm.Refresh();
            Assert.Contains(vm.LogLines, l => l.Text.Contains("DoIP routing activated", StringComparison.Ordinal));

            await vm.DisconnectDoIpCommand.ExecuteAsync(null);
            Assert.False(vm.IsDoIpConnected);
            Assert.False(vm.ReadDidCommand.CanExecute(null));
            await vm.ToggleDemoGatewayCommand.ExecuteAsync(null);
            Assert.False(vm.IsDemoGatewayRunning);
        }
        finally
        {
            vm.Shutdown();
        }
    }
}