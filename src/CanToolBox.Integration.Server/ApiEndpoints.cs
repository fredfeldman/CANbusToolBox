using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CanToolBox.Integration.Server;

/// <summary>Frames to send: one in <c>frame</c> or several in <c>frames</c>, written as in the send box.</summary>
public sealed record SendFramesBody(string? Frame = null, IReadOnlyList<string>? Frames = null);

/// <summary>Signal values by name: numbers or value-table texts.</summary>
public sealed record SendMessageBody(IReadOnlyDictionary<string, string>? Signals = null);

public sealed record LoadDatabaseBody(string Path);

public sealed record DecodeBody(string Frame, int Channel = 1);

/// <summary>Numbers, or one text for an ASCII characteristic or a value-table entry.</summary>
public sealed record WriteValuesBody(IReadOnlyList<string> Values);

/// <summary>What <c>GET /api/v1</c> says without a token.</summary>
public sealed record ApiInfo(string Name, string Version, string Api, string Auth, string OpenApi, string? Mcp);

/// <summary>The HTTP API, version 1. Every route calls <see cref="IToolBoxHost"/>; errors become problem details.</summary>
internal static class ApiEndpoints
{
    public static void Map(WebApplication app, bool mcp)
    {
        RouteGroupBuilder api = app.MapGroup("/api/v1").WithTags("CANbus Tool Box");

        api.MapGet(string.Empty, () => new ApiInfo("CANbus Tool Box", HeadlessHost.Version, "/api/v1", "Bearer token", "/openapi/v1.json", mcp ? "/mcp" : null))
            .WithSummary("What this server is; needs no token");

        api.MapGet("/status", (IToolBoxHost h, CancellationToken ct) => h.GetStatusAsync(ct))
            .WithSummary("Version, permission, open channels, databases, recording");

        api.MapGet("/devices", (IToolBoxHost h, CancellationToken ct) => h.ListDevicesAsync(ct))
            .WithSummary("The devices the adapters find, and which a client may open");

        api.MapGet("/channels", (IToolBoxHost h, CancellationToken ct) => h.ListChannelsAsync(ct))
            .WithSummary("The open channels");
        api.MapPost("/channels", (OpenChannelRequest body, IToolBoxHost h, CancellationToken ct) => h.OpenChannelAsync(body, ct))
            .WithSummary("Open a device as the next free channel (Control)");
        api.MapDelete("/channels/{channel:int}", async (int channel, IToolBoxHost h, CancellationToken ct) =>
        {
            await h.CloseChannelAsync(channel, ct).ConfigureAwait(false);
            return Results.NoContent();
        }).WithSummary("Close a channel (Control)");

        api.MapPost("/channels/{channel:int}/frames", async (int channel, SendFramesBody body, IToolBoxHost h, CancellationToken ct) =>
        {
            List<string> frames = [.. body.Frames ?? [], .. body.Frame is null ? [] : new[] { body.Frame }];
            return new { sent = await h.SendFramesAsync(channel, frames, ct).ConfigureAwait(false) };
        }).WithSummary("Send frames written as in the send box, such as 123#1122 (Transmit)");

        api.MapPost("/channels/{channel:int}/messages/{message}", (int channel, string message, SendMessageBody body, IToolBoxHost h, CancellationToken ct) =>
            h.SendMessageAsync(channel, message, body.Signals ?? new Dictionary<string, string>(), ct))
            .WithSummary("Encode a database message from signal values and send it (Transmit)");

        api.MapPost("/channels/{channel:int}/obd/{pid}", (int channel, string pid, IToolBoxHost h, CancellationToken ct) =>
            h.ReadObdAsync(channel, ParsePid(pid), ct))
            .WithSummary("Read an OBD-II mode 01 PID (hex) from every ECU that answers (Transmit)");

        api.MapGet("/frames", (long? since, string? filter, int? limit, IToolBoxHost h, CancellationToken ct) =>
            h.GetFramesAsync(since ?? 0, filter, limit ?? 1000, ct))
            .WithSummary("The trace from a sequence number on; pass next as since to read on");

        api.MapGet("/traffic", (int? channel, IToolBoxHost h, CancellationToken ct) => h.GetMessageStatsAsync(channel, ct))
            .WithSummary("The per-ID view: count, cycle times, last frame");

        api.MapGet("/databases", (IToolBoxHost h, CancellationToken ct) => h.ListDatabasesAsync(ct))
            .WithSummary("The loaded databases");
        api.MapPost("/databases", (LoadDatabaseBody body, IToolBoxHost h, CancellationToken ct) => h.LoadDatabaseAsync(body.Path, ct))
            .WithSummary("Load a DBC, LDF, ARXML, KCD or SYM file, or j1939 (Control)");
        api.MapDelete("/databases", async (IToolBoxHost h, CancellationToken ct) =>
        {
            await h.UnloadDatabasesAsync(ct).ConfigureAwait(false);
            return Results.NoContent();
        }).WithSummary("Unload every database (Control)");
        api.MapGet("/databases/messages", (string? search, IToolBoxHost h, CancellationToken ct) => h.ListMessagesAsync(search, ct))
            .WithSummary("Messages and their signals; search by part of the name or the ID");

        api.MapPost("/decode", (DecodeBody body, IToolBoxHost h, CancellationToken ct) => h.DecodeAsync(body.Frame, body.Channel, ct))
            .WithSummary("Decode a frame with the loaded databases");

        api.MapGet("/signals", (string? names, int? channel, IToolBoxHost h, CancellationToken ct) => h.GetSignalsAsync(Names(names), channel, ct))
            .WithSummary("The newest value of each signal; names as Message.Signal or Signal, comma-separated");

        api.MapGet("/recording", (IToolBoxHost h, CancellationToken ct) => h.GetRecordingAsync(ct))
            .WithSummary("The recording in progress or the last one");
        api.MapPost("/recording", (RecordingRequest body, IToolBoxHost h, CancellationToken ct) => h.StartRecordingAsync(body, ct))
            .WithSummary("Start recording to a log file (Control)");
        api.MapDelete("/recording", (IToolBoxHost h, CancellationToken ct) => h.StopRecordingAsync(ct))
            .WithSummary("Stop recording (Control)");

        api.MapGet("/health/{channel:int}", (int channel, IToolBoxHost h, CancellationToken ct) => h.GetHealthAsync(channel, ct))
            .WithSummary("Bus errors, error counters and load of a channel");

        api.MapPost("/uds", (UdsRequest body, IToolBoxHost h, CancellationToken ct) => h.UdsRequestAsync(body, ct))
            .WithSummary("One UDS request over ISO-TP (Transmit; session and security services need Control; reset, DTC clearing, writes and flashing are refused)");

        api.MapGet("/uds/names", (IToolBoxHost h, CancellationToken ct) => h.GetDiagnosticNamesAsync(ct))
            .WithSummary("The data identifiers, trouble codes and routines the loaded .diag file names");

        api.MapGet("/xcp", (IToolBoxHost h, CancellationToken ct) => h.ListXcpAsync(ct))
            .WithSummary("The XCP and CCP sessions");
        api.MapPost("/xcp", (XcpOpenRequest body, IToolBoxHost h, CancellationToken ct) => h.OpenXcpAsync(body, ct))
            .WithSummary("Connect by XCP or CCP with an A2L file (Transmit)");
        api.MapGet("/xcp/{session:int}/values/{name}", (int session, string name, IToolBoxHost h, CancellationToken ct) => h.ReadXcpAsync(session, name, ct))
            .WithSummary("Read a measurement or characteristic (Transmit)");
        api.MapPut("/xcp/{session:int}/values/{name}", (int session, string name, WriteValuesBody body, IToolBoxHost h, CancellationToken ct) =>
            h.WriteXcpAsync(session, name, body.Values ?? [], ct))
            .WithSummary("Write a characteristic, within its limits (Control)");
        api.MapDelete("/xcp/{session:int}", async (int session, IToolBoxHost h, CancellationToken ct) =>
        {
            await h.CloseXcpAsync(session, ct).ConfigureAwait(false);
            return Results.NoContent();
        }).WithSummary("Disconnect");

        api.MapGet("/scripts", (IToolBoxHost h, CancellationToken ct) => h.ListScriptsAsync(ct))
            .WithSummary("The scripts run since the server started");
        api.MapPost("/scripts", (ScriptRequest body, IToolBoxHost h, CancellationToken ct) => h.RunScriptAsync(body, ct))
            .WithSummary("Run a C# script: code, or a .csx file (Control)");
        api.MapGet("/scripts/{id:int}", (int id, IToolBoxHost h, CancellationToken ct) => h.GetScriptAsync(id, ct))
            .WithSummary("A script's state, output and test results");
        api.MapDelete("/scripts/{id:int}", (int id, IToolBoxHost h, CancellationToken ct) => h.StopScriptAsync(id, ct))
            .WithSummary("Stop a script (Control)");

        api.MapGet("/stream/frames", async (HttpContext context, string? filter, IToolBoxHost h) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest("Open this as a WebSocket.");
            IToolBoxSubscription<FrameDto> s = await h.SubscribeFramesAsync(filter, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            await ToolBoxServer.StreamAsync(context, s, "frames", context.RequestServices.GetRequiredService<ToolBoxServer.ClientCount>()).ConfigureAwait(false);
            return Results.Empty;
        }).WithSummary("WebSocket: live frames as { type, dropped, items } batches; filter in the app's syntax; access_token in the query or the header");

        api.MapGet("/stream/signals", async (HttpContext context, string? names, IToolBoxHost h) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest("Open this as a WebSocket.");
            IToolBoxSubscription<SignalValueDto> s = await h.SubscribeSignalsAsync(Names(names), cancellationToken: context.RequestAborted).ConfigureAwait(false);
            await ToolBoxServer.StreamAsync(context, s, "signals", context.RequestServices.GetRequiredService<ToolBoxServer.ClientCount>()).ConfigureAwait(false);
            return Results.Empty;
        }).WithSummary("WebSocket: every new value of the named signals (all when none are named)");
    }

    private static IReadOnlyList<string>? Names(string? names) =>
        string.IsNullOrWhiteSpace(names) ? null : names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static byte ParsePid(string text)
    {
        string t = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return byte.TryParse(t, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte pid)
            ? pid
            : throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"'{text}' is not a PID: give one hex byte, such as 0C.");
    }
}
