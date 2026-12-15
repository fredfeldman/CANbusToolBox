using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace CanToolBox.Integration.Server;

/// <summary>How the integration server listens.</summary>
public sealed record ToolBoxServerOptions
{
    public const int DefaultPort = 47800;

    /// <summary>The TCP port on 127.0.0.1 and [::1]; 0 picks a free one (127.0.0.1 only).</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>What clients send as <c>Authorization: Bearer …</c>.</summary>
    public required string Token { get; init; }

    /// <summary>Serve MCP (streamable HTTP) at <c>/mcp</c>.</summary>
    public bool Mcp { get; init; } = true;

    /// <summary>Also serve the open channels as socketcand buses on this TCP port (127.0.0.1); null for no.</summary>
    public int? SocketcandPort { get; init; }
}

/// <summary>
/// The integration server: the HTTP API (<c>/api/v1</c>), its WebSocket streams, the OpenAPI description
/// (<c>/openapi/v1.json</c>), MCP (<c>/mcp</c>) and, if asked, a socketcand server, all on this PC only and all
/// calling one <see cref="IToolBoxHost"/>.
/// </summary>
public sealed class ToolBoxServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly SocketcandServer? _socketcand;

    private readonly ClientCount _clients;

    private ToolBoxServer(WebApplication app, Uri address, SocketcandServer? socketcand, ClientCount clients)
    {
        _app = app;
        Address = address;
        _socketcand = socketcand;
        _clients = clients;
    }

    /// <summary>The base address, such as <c>http://127.0.0.1:47800/</c>.</summary>
    public Uri Address { get; }

    public int Port => Address.Port;

    /// <summary>The socketcand server's port, when it runs.</summary>
    public int? SocketcandPort => _socketcand?.Port;

    /// <summary>Clients connected to the WebSocket streams, MCP and socketcand now.</summary>
    public int Clients => _clients.Value + (_socketcand?.Clients ?? 0);

    public static async Task<ToolBoxServer> StartAsync(IToolBoxHost host, ToolBoxServerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Token.Length < 16) throw new ArgumentException("The token is too short.", nameof(options));

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "CanToolBox.Integration" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Loopback, options.Port);
            if (options.Port != 0) k.Listen(IPAddress.IPv6Loopback, options.Port);
        });
        builder.Services.AddSingleton(host);
        var clients = new ClientCount();
        builder.Services.AddSingleton(clients);
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true); // the guard answers with a problem
        builder.Services.AddOpenApi();
        if (options.Mcp)
        {
            builder.Services
                .AddMcpServer(o =>
                {
                    o.ServerInfo = new Implementation { Name = "CANbus Tool Box", Version = HeadlessHost.Version };
                    o.ServerInstructions = McpTools.Instructions;
                })
                .WithHttpTransport(t => t.Stateless = true)
                .WithTools<McpTools>()
                .WithResources<McpResources>();
        }

        WebApplication app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) }); // first, so the guard can tell a WebSocket request
        app.Use((context, next) => Guard(context, next, options.Token));
        ApiEndpoints.Map(app, options.Mcp);
        app.MapOpenApi("/openapi/{documentName}.json");
        if (options.Mcp) app.MapMcp("/mcp");

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        string bound = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First(a => a.Contains("127.0.0.1", StringComparison.Ordinal));
        var address = new Uri(bound.EndsWith('/') ? bound : bound + "/");

        SocketcandServer? socketcand = null;
        if (options.SocketcandPort is { } port)
        {
            try
            {
                socketcand = SocketcandServer.Start(host, port);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return new ToolBoxServer(app, address, socketcand, clients);
    }

    public async ValueTask DisposeAsync()
    {
        if (_socketcand is not null) await _socketcand.DisposeAsync().ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _app.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Streams that would not close in time are cut off.
        }

        await _app.DisposeAsync().ConfigureAwait(false);
    }


    /// <summary>
    /// Every request: only from this PC by name (against DNS rebinding), only from no web page but a local one, and
    /// with the token. <c>/api/v1</c> alone answers without it, to say what this is.
    /// </summary>
    private static async Task Guard(HttpContext context, RequestDelegate next, string token)
    {
        HttpRequest request = context.Request;
        if (!IsLoopbackName(request.Host.Host))
        {
            await Refuse(context, StatusCodes.Status403Forbidden, "Wrong host", "The integration server answers only to localhost, 127.0.0.1 and [::1].").ConfigureAwait(false);
            return;
        }

        string? origin = request.Headers.Origin;
        if (!string.IsNullOrEmpty(origin) && !(Uri.TryCreate(origin, UriKind.Absolute, out Uri? o) && IsLoopbackName(o.Host)))
        {
            await Refuse(context, StatusCodes.Status403Forbidden, "Wrong origin", "Web pages from other sites may not use the integration server.").ConfigureAwait(false);
            return;
        }

        if (request.Path.Equals("/api/v1", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        string? given = null;
        string? auth = request.Headers.Authorization;
        if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) given = auth["Bearer ".Length..].Trim();
        else if (context.WebSockets.IsWebSocketRequest) given = request.Query["access_token"];
        if (!ApiToken.Matches(given, token))
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await Refuse(context, StatusCodes.Status401Unauthorized, "No valid token", "Send Authorization: Bearer <token>. The token is in %APPDATA%\\CANbusToolBox\\api-token, or the file given to cantoolbox serve.").ConfigureAwait(false);
            return;
        }

        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (ToolBoxException ex) when (!context.Response.HasStarted)
        {
            await Refuse(context, StatusOf(ex.Kind), ex.Kind.ToString(), ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BadHttpRequestException or JsonException or FormatException && !context.Response.HasStarted)
        {
            await Refuse(context, StatusCodes.Status400BadRequest, "BadRequest", ex.InnerException is JsonException j ? j.Message : ex.Message).ConfigureAwait(false);
        }
    }

    internal static int StatusOf(ToolBoxErrorKind kind) => kind switch
    {
        ToolBoxErrorKind.BadRequest => StatusCodes.Status400BadRequest,
        ToolBoxErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        ToolBoxErrorKind.NotFound => StatusCodes.Status404NotFound,
        ToolBoxErrorKind.Conflict => StatusCodes.Status409Conflict,
        ToolBoxErrorKind.TooManyRequests => StatusCodes.Status429TooManyRequests,
        ToolBoxErrorKind.Timeout => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status502BadGateway,
    };

    private static bool IsLoopbackName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host is "127.0.0.1" or "[::1]" or "::1";

    /// <summary>An RFC 9457 problem: <c>{ "type", "title", "status", "detail" }</c>.</summary>
    private static Task Refuse(HttpContext context, int status, string title, string detail)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        return context.Response.WriteAsJsonAsync(new { type = "about:blank", title, status, detail }, (JsonSerializerOptions?)null, "application/problem+json");
    }

    /// <summary>Sends a subscription's items as JSON batches until the client goes or the server stops.</summary>
    internal static async Task StreamAsync<T>(HttpContext context, IToolBoxSubscription<T> subscription, string kind, ClientCount clients)
    {
        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        clients.Came();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Task listen = ListenForCloseAsync(socket, cts);
        var batch = new List<T>(500);
        try
        {
            while (!cts.IsCancellationRequested)
            {
                batch.Clear();
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(1));
                    try
                    {
                        if (await subscription.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false))
                        {
                            await Task.Delay(50, cts.Token).ConfigureAwait(false); // gather a batch
                            while (batch.Count < 500 && subscription.Reader.TryRead(out T? item)) batch.Add(item);
                        }
                        else
                        {
                            break; // the host closed
                        }
                    }
                    catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                    {
                        // A quiet second: send an empty batch, so the client knows the stream is alive.
                    }
                }

                byte[] message = JsonSerializer.SerializeToUtf8Bytes(new StreamBatch<T>(kind, subscription.Dropped, batch), json);
                await socket.SendAsync(message, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The client went away.
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            await subscription.DisposeAsync().ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", close.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
                {
                    // Already gone.
                }
            }

            try
            {
                await listen.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                // Already gone.
            }

            clients.Left();
        }
    }

    private static async Task ListenForCloseAsync(WebSocket socket, CancellationTokenSource cts)
    {
        byte[] buffer = new byte[1024];
        while (!cts.IsCancellationRequested)
        {
            WebSocketReceiveResult r = await socket.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) break;
        }

        await cts.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>How many stream clients one server has.</summary>
    internal sealed class ClientCount
    {
        private int _count;

        public int Value => Volatile.Read(ref _count);

        public void Came() => Interlocked.Increment(ref _count);

        public void Left() => Interlocked.Decrement(ref _count);
    }

    /// <summary>One WebSocket message: <c>{ "type": "frames", "dropped": 0, "items": [ … ] }</c>.</summary>
    internal sealed record StreamBatch<T>(string Type, long Dropped, IReadOnlyList<T> Items);
}
