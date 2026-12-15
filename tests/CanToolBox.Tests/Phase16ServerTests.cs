using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Integration;
using CanToolBox.Integration.Server;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CanToolBox.Tests;

/// <summary>Phase 16 steps 2, 4 and 5: the HTTP and WebSocket API, MCP over HTTP and streams, and the socketcand server.</summary>
[Collection(BusyTests.Name)]
public sealed class IntegrationServerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Bench : IAsyncDisposable
    {
        private Bench(HeadlessHost host, ToolBoxServer server, string token)
        {
            Host = host;
            Server = server;
            Token = token;
            Http = new HttpClient { BaseAddress = server.Address, Timeout = Patience };
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        public HeadlessHost Host { get; }

        public ToolBoxServer Server { get; }

        public string Token { get; }

        public HttpClient Http { get; }

        public static async Task<Bench> StartAsync(ToolBoxPermission permission = ToolBoxPermission.Transmit, bool socketcand = false, bool open = true)
        {
            var host = new HeadlessHost(new HeadlessHostOptions { Permission = permission, TraceCapacity = 100_000 }, DeviceCatalog.CreateAll(new VirtualBusNetwork()));
            if (open) await host.OpenAsOwnerAsync(new OpenChannelRequest("virtual:demo"));
            host.Databases.Add(CanToolBox.Dbc.DatabaseFile.Load(DatabaseImportTests.Sample("demo.dbc")));
            string token = ApiToken.Create();
            ToolBoxServer server = await ToolBoxServer.StartAsync(host, new ToolBoxServerOptions { Port = 0, Token = token, SocketcandPort = socketcand ? 0 : null });
            return new Bench(host, server, token);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Server.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    private static async Task<T> WaitFor<T>(Func<Task<T>> get, Func<T, bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            T value = await get();
            if (done(value) || clock.Elapsed > Patience) return value;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task AnswersOnlyThisPcWithTheToken()
    {
        await using Bench b = await Bench.StartAsync();
        Assert.Equal("127.0.0.1", b.Server.Address.Host);

        using var anonymous = new HttpClient { BaseAddress = b.Server.Address };
        ApiInfo? info = await anonymous.GetFromJsonAsync<ApiInfo>("api/v1");
        Assert.Equal("/mcp", info!.Mcp);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("openapi/v1.json")).StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "api/v1/status");
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiToken.Create());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(wrong)).StatusCode);

        // A page from another site, and a name that is not this PC (DNS rebinding).
        using var origin = new HttpRequestMessage(HttpMethod.Get, "api/v1/status");
        origin.Headers.Add("Origin", "https://example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Http.SendAsync(origin)).StatusCode);
        using var local = new HttpRequestMessage(HttpMethod.Get, "api/v1/status");
        local.Headers.Add("Origin", "http://localhost:3000");
        Assert.Equal(HttpStatusCode.OK, (await b.Http.SendAsync(local)).StatusCode);
        using var rebound = new HttpRequestMessage(HttpMethod.Get, "api/v1/status");
        rebound.Headers.Host = "attacker.example";
        HttpResponseMessage refused = await b.Http.SendAsync(rebound);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType!.MediaType);

        string openApi = await b.Http.GetStringAsync("openapi/v1.json");
        Assert.Contains("/api/v1/channels/{channel}/frames", openApi, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadsSendsAndAnswersWithProblems()
    {
        await using Bench b = await Bench.StartAsync();
        ToolBoxStatusDto? status = await b.Http.GetFromJsonAsync<ToolBoxStatusDto>("api/v1/status", Json);
        Assert.Equal("Transmit", status!.Permission);
        Assert.Single(status.Channels);

        TracePageDto page = await WaitFor(async () => (await b.Http.GetFromJsonAsync<TracePageDto>("api/v1/frames?filter=0C0&limit=3", Json))!, p => p.Frames.Count == 3);
        Assert.All(page.Frames, f => Assert.Equal("EngineData", f.Name));

        HttpResponseMessage sent = await b.Http.PostAsJsonAsync("api/v1/channels/1/frames", new { frames = new[] { "123#11", "124#22" } });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains("\"sent\":2", await sent.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        FrameDto? message = await (await b.Http.PostAsJsonAsync("api/v1/channels/1/messages/Status", new { signals = new Dictionary<string, string> { ["State"] = "Running" } })).Content.ReadFromJsonAsync<FrameDto>(Json);
        Assert.Equal("Status", message!.Name);

        IReadOnlyList<SignalValueDto> rpm = await WaitFor(async () => (await b.Http.GetFromJsonAsync<List<SignalValueDto>>("api/v1/signals?names=EngineData.EngineSpeed", Json))!, v => v.Count > 0);
        Assert.Equal("rpm", rpm[0].Unit);

        UdsResultDto? vin = await (await b.Http.PostAsJsonAsync("api/v1/uds", new { channel = 1, request = "22F190" })).Content.ReadFromJsonAsync<UdsResultDto>(Json);
        Assert.True(vin!.Positive);

        HttpResponseMessage obd = await b.Http.PostAsync("api/v1/channels/1/obd/0C", null);
        Assert.Contains("\"pid\":\"0C\"", await obd.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Errors as problem details, with the status the kind of error says.
        await AssertProblem(b.Http.PostAsJsonAsync("api/v1/channels", new { device = "virtual:1" }), HttpStatusCode.Forbidden, "Control");
        await AssertProblem(b.Http.PostAsJsonAsync("api/v1/channels/1/frames", new { frame = "nonsense" }), HttpStatusCode.BadRequest, "nonsense");
        await AssertProblem(b.Http.PostAsJsonAsync("api/v1/channels/7/frames", new { frame = "123#11" }), HttpStatusCode.NotFound, "Channel 7");
        await AssertProblem(b.Http.PostAsJsonAsync("api/v1/uds", new { channel = 1, request = "11 01" }), HttpStatusCode.Forbidden, "ECUReset");
        await AssertProblem(b.Http.PostAsJsonAsync("api/v1/uds", new { channel = 1, request = "22F190", txId = 0x700, rxId = 0x708, timeoutMs = 100 }), HttpStatusCode.GatewayTimeout, "No answer");
        await AssertProblem(b.Http.PostAsync("api/v1/channels/1/frames", new StringContent("{\"frame\":", Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, null);
        await AssertProblem(b.Http.PostAsync("api/v1/channels/1/obd/zz", null), HttpStatusCode.BadRequest, "PID");
    }

    private static async Task AssertProblem(Task<HttpResponseMessage> call, HttpStatusCode status, string? detail)
    {
        HttpResponseMessage r = await call;
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert.Equal((int)status, doc.RootElement.GetProperty("status").GetInt32());
        if (detail is not null) Assert.Contains(detail, doc.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamsFramesAndSignalsOverWebSockets()
    {
        await using Bench b = await Bench.StartAsync();
        using var cts = new CancellationTokenSource(Patience);

        using var refused = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<WebSocketException>(() => refused.ConnectAsync(new Uri($"ws://127.0.0.1:{b.Server.Port}/api/v1/stream/frames"), cts.Token));

        using var frames = new ClientWebSocket();
        await frames.ConnectAsync(new Uri($"ws://127.0.0.1:{b.Server.Port}/api/v1/stream/frames?filter=0C0&access_token={b.Token}"), cts.Token);
        JsonElement batch = await NextBatch(frames, cts.Token);
        Assert.Equal("frames", batch.GetProperty("type").GetString());
        JsonElement first = batch.GetProperty("items")[0];
        Assert.Equal("0C0", first.GetProperty("id").GetString());
        Assert.Equal("EngineData", first.GetProperty("name").GetString());
        Assert.Equal(0, batch.GetProperty("dropped").GetInt64());
        Assert.Equal(1, b.Server.Clients);

        using var signals = new ClientWebSocket();
        signals.Options.SetRequestHeader("Authorization", "Bearer " + b.Token);
        await signals.ConnectAsync(new Uri($"ws://127.0.0.1:{b.Server.Port}/api/v1/stream/signals?names=CoolantTemp"), cts.Token);
        JsonElement values = await NextBatch(signals, cts.Token);
        Assert.All(values.GetProperty("items").EnumerateArray(), v => Assert.Equal("CoolantTemp", v.GetProperty("signal").GetString()));

        await frames.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await signals.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await WaitFor(() => Task.FromResult(b.Server.Clients), n => n == 0);
        Assert.Equal(0, b.Server.Clients);
    }

    private static async Task<JsonElement> NextBatch(ClientWebSocket socket, CancellationToken ct)
    {
        while (true)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[16384];
            WebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(chunk, ct);
                buffer.Write(chunk, 0, r.Count);
            }
            while (!r.EndOfMessage);

            using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
            if (doc.RootElement.GetProperty("items").GetArrayLength() > 0) return doc.RootElement.Clone();
        }
    }

    [Fact]
    public async Task McpOverHttpListsMarkedToolsAndRefusesWhatThePermissionDoesNotAllow()
    {
        await using Bench b = await Bench.StartAsync(ToolBoxPermission.Observe);
        using var noToken = new HttpClient();
        HttpResponseMessage refused = await noToken.PostAsync(new Uri(b.Server.Address, "mcp"), new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        await using McpClient client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(b.Server.Address, "mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + b.Token },
        }));
        IList<McpClientTool> tools = await client.ListToolsAsync();
        Assert.True(tools.Count >= 20);
        Assert.True(tools.Single(t => t.Name == "get_status").ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.False(tools.Single(t => t.Name == "send_frames").ProtocolTool.Annotations?.ReadOnlyHint ?? false);
        Assert.True(tools.Single(t => t.Name == "send_frames").ProtocolTool.Annotations?.DestructiveHint);

        string status = Text(await client.CallToolAsync("get_status"));
        Assert.Contains("virtual:demo", status, StringComparison.Ordinal);
        Assert.Contains("permission Observe", status, StringComparison.Ordinal);

        CallToolResult send = await client.CallToolAsync("send_frames", new Dictionary<string, object?> { ["channel"] = 1, ["frames"] = new[] { "123#11" } });
        Assert.True(send.IsError);
        Assert.Contains("Transmit", Text(send), StringComparison.Ordinal);

        string j1939 = Text(await client.CallToolAsync("j1939_lookup", new Dictionary<string, object?> { ["canId"] = "18FEEE00", ["fmi"] = 2 }));
        Assert.Contains("65262", j1939, StringComparison.Ordinal);
        Assert.Contains("FMI 2", j1939, StringComparison.Ordinal);

        ReadResourceResult message = await client.ReadResourceAsync("canbus://messages/EngineData");
        Assert.Contains("EngineSpeed", Assert.IsType<TextResourceContents>(message.Contents[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpOverStreamsDrivesTheBus()
    {
        await using var host = new HeadlessHost(new HeadlessHostOptions { Permission = ToolBoxPermission.Control }, DeviceCatalog.CreateAll(new VirtualBusNetwork()));
        var toServer = new Pipe();
        var fromServer = new Pipe();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task server = McpStdio.RunAsync(host, toServer.Reader.AsStream(), fromServer.Writer.AsStream(), cts.Token);
        try
        {
            await using McpClient client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()), cancellationToken: cts.Token);
            Assert.Contains("ch1", Text(await client.CallToolAsync("open_channel", new Dictionary<string, object?> { ["device"] = "virtual:demo" }, cancellationToken: cts.Token)), StringComparison.Ordinal);
            Assert.Contains("Loaded", Text(await client.CallToolAsync("load_database", new Dictionary<string, object?> { ["path"] = DatabaseImportTests.Sample("demo.dbc") }, cancellationToken: cts.Token)), StringComparison.Ordinal);
            Assert.Contains("Sent 1", Text(await client.CallToolAsync("send_frames", new Dictionary<string, object?> { ["channel"] = 1, ["frames"] = new[] { "321#AB" } }, cancellationToken: cts.Token)), StringComparison.Ordinal);

            string recent = await WaitFor(async () => Text(await client.CallToolAsync("get_recent_frames", new Dictionary<string, object?> { ["filter"] = "321", ["limit"] = 5 }, cancellationToken: cts.Token)), t => t.Contains("321#AB", StringComparison.Ordinal));
            Assert.Contains("321#AB", recent, StringComparison.Ordinal);
            string stats = await WaitFor(async () => Text(await client.CallToolAsync("get_message_stats", cancellationToken: cts.Token)), t => t.Contains("EngineData", StringComparison.Ordinal));
            Assert.Contains("EngineData", stats, StringComparison.Ordinal);
            string values = await WaitFor(async () => Text(await client.CallToolAsync("get_signal_values", new Dictionary<string, object?> { ["names"] = new[] { "EngineSpeed" } }, cancellationToken: cts.Token)), t => t.Contains("rpm", StringComparison.Ordinal));
            Assert.Contains("EngineData.EngineSpeed", values, StringComparison.Ordinal);

            string vin = Text(await client.CallToolAsync("uds_request", new Dictionary<string, object?> { ["channel"] = 1, ["request"] = "22 F1 90" }, cancellationToken: cts.Token));
            Assert.Contains("CTBDEMO0123456789", vin, StringComparison.Ordinal);

            string xcp = Text(await client.CallToolAsync("xcp_connect", new Dictionary<string, object?> { ["channel"] = 1, ["a2l"] = DatabaseImportTests.Sample("demo-xcp.a2l") }, cancellationToken: cts.Token));
            Assert.Contains("IdleSpeedTarget", xcp, StringComparison.Ordinal);
            Assert.Contains("now 950", Text(await client.CallToolAsync("xcp_write", new Dictionary<string, object?> { ["session"] = 1, ["name"] = "IdleSpeedTarget", ["values"] = new[] { "950" } }, cancellationToken: cts.Token)), StringComparison.Ordinal);

            string script = Text(await client.CallToolAsync("run_script", new Dictionary<string, object?> { ["code"] = "Print(\"from MCP\");", ["waitSeconds"] = 30 }, cancellationToken: cts.Token));
            Assert.Contains("finished", script, StringComparison.Ordinal);
            Assert.Contains("from MCP", script, StringComparison.Ordinal);
        }
        finally
        {
            await toServer.Writer.CompleteAsync();
            await cts.CancelAsync();
            await server;
        }
    }

    [Fact]
    public async Task SummarizesALog()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "short.asc");
            await using (var host = new HeadlessHost(new HeadlessHostOptions { Permission = ToolBoxPermission.Control }, DeviceCatalog.CreateAll(new VirtualBusNetwork())))
            {
                await host.OpenChannelAsync(new OpenChannelRequest("virtual:demo"));
                await host.StartRecordingAsync(new RecordingRequest(path));
                await Task.Delay(500);
                await host.StopRecordingAsync();
            }

            var known = new List<MessageInfoDto> { new("EngineData", "0C0", false, 8, false, false, null, 10, string.Empty, "demo.dbc", []) };
            string summary = LogSummary.Summarize(path, known, CancellationToken.None);
            Assert.Contains("short.asc:", summary, StringComparison.Ordinal);
            Assert.Contains("0C0", summary, StringComparison.Ordinal);
            Assert.Contains("EngineData", summary, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ServesChannelsAsSocketcandBuses()
    {
        await using Bench b = await Bench.StartAsync(socketcand: true);
        int port = b.Server.SocketcandPort!.Value;

        // Our own socketcand client, through a second host, is the far end.
        await using var far = new HeadlessHost(new HeadlessHostOptions { Permission = ToolBoxPermission.Control, AllowedDevices = ["*"] }, DeviceCatalog.CreateAll(new VirtualBusNetwork()));
        ChannelDto remote = await far.OpenChannelAsync(new OpenChannelRequest($"socketcand://127.0.0.1:{port}/can0"));
        Assert.Equal(1, remote.Channel);
        TracePageDto seen = await WaitFor(() => far.GetFramesAsync(0, "0C0", 5), p => p.Frames.Count == 5);
        Assert.Equal(5, seen.Frames.Count);
        Assert.Equal(1, b.Server.Clients);

        await far.SendFramesAsync(1, ["1ABCDEF0#0102"]);
        TracePageDto arrived = await WaitFor(() => b.Host.GetFramesAsync(0, "1ABCDEF0", 5), p => p.Frames.Count > 0);
        Assert.Equal("0102", arrived.Frames[0].Data);
        Assert.True(arrived.Frames[0].Ext);

        // Its own frame is not sent back to it.
        await Task.Delay(300);
        Assert.DoesNotContain((await far.GetFramesAsync(0, "1ABCDEF0", 10)).Frames, f => f.Dir == "rx");

        Assert.Equal(1, SocketcandServer.ChannelOf("can0"));
        Assert.Equal(3, SocketcandServer.ChannelOf("ch3"));
        Assert.Null(SocketcandServer.ChannelOf("vcan"));
        Assert.Equal("123#1122", SocketcandServer.SendText(["send", "123", "2", "11", "22"]));
        Assert.Equal("00000123#", SocketcandServer.SendText(["send", "00000123", "0"]));
        Assert.Null(SocketcandServer.SendText(["send", "123", "3", "11"]));
    }

    [Fact]
    public async Task SocketcandRefusesUnknownBusesAndBcmMode()
    {
        await using Bench b = await Bench.StartAsync(socketcand: true);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, b.Server.SocketcandPort!.Value);
        using var reader = new StreamReader(tcp.GetStream(), Encoding.ASCII);
        Stream s = tcp.GetStream();

        async Task<string> Next()
        {
            var sb = new StringBuilder();
            using var cts = new CancellationTokenSource(Patience);
            var one = new char[1];
            while (true)
            {
                if (await reader.ReadAsync(one, cts.Token) == 0) return sb.ToString();
                sb.Append(one[0]);
                if (one[0] == '>') return sb.ToString();
            }
        }

        Assert.Equal("< hi >", await Next());
        await s.WriteAsync(Encoding.ASCII.GetBytes("< open can5 >"));
        Assert.StartsWith("< error could not open bus can5", await Next(), StringComparison.Ordinal);
        await s.WriteAsync(Encoding.ASCII.GetBytes("< open can0 >"));
        Assert.Equal("< ok >", await Next());
        await s.WriteAsync(Encoding.ASCII.GetBytes("< add 1 0 123 2 11 22 >"));
        Assert.Equal("< error only rawmode is supported >", await Next());
        await s.WriteAsync(Encoding.ASCII.GetBytes("< echo >"));
        Assert.Equal("< echo >", await Next());
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [Fact]
    public async Task ServeRunsFromTheCommandLine()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-serve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string tokenFile = Path.Combine(dir, "sub dir", "token");
            (int code, string output, string error) = await RunCli("serve", "--device", "virtual:demo", "--dbc", DatabaseImportTests.Sample("demo.dbc"),
                "--port", "0", "--token-file", tokenFile, "--socketcand-port", "0", "--duration", "300ms");
            Assert.True(code == 0, error);
            Assert.Contains("api/v1 (permission Transmit)", output, StringComparison.Ordinal);
            Assert.Contains("MCP: http://127.0.0.1:", output, StringComparison.Ordinal);
            Assert.Contains("socketcand: 127.0.0.1:", output, StringComparison.Ordinal);
            Assert.Contains("Stopped.", output, StringComparison.Ordinal);
            string token = File.ReadAllText(tokenFile).Trim();
            Assert.Equal(43, token.Length);

            // The token is kept: a second run uses the same one.
            (code, output, _) = await RunCli("serve", "--port", "0", "--token-file", tokenFile, "--no-mcp", "--duration", "100ms");
            Assert.Equal(0, code);
            Assert.DoesNotContain("MCP:", output, StringComparison.Ordinal);
            Assert.Equal(token, File.ReadAllText(tokenFile).Trim());

            (code, _, error) = await RunCli("serve", "--permission", "admin", "--token-file", tokenFile, "--duration", "100ms");
            Assert.Equal(2, code);
            Assert.Contains("admin", error, StringComparison.Ordinal);
            (code, _, error) = await RunCli("serve", "--device", "virtual:nope", "--port", "0", "--token-file", tokenFile, "--duration", "100ms");
            Assert.Equal(3, code);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<(int Code, string Out, string Error)> RunCli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = await CanToolBox.Cli.Cli.RunAsync(args, TextWriter.Synchronized(output), TextWriter.Synchronized(error), CancellationToken.None, new VirtualBusNetwork());
        return (code, output.ToString(), error.ToString());
    }
}
