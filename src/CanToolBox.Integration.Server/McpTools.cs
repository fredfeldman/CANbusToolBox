using System.ComponentModel;
using System.Globalization;
using System.Text;
using CanToolBox.Core;
using CanToolBox.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CanToolBox.Integration.Server;

/// <summary>
/// The tool box as MCP tools: short, readable text answers over <see cref="IToolBoxHost"/>. Tools that only look are
/// marked read-only; tools that send on a bus or change something are not, so clients ask the user first.
/// </summary>
[McpServerToolType]
public sealed class McpTools(IToolBoxHost host)
{
    public const string Instructions =
        "CANbus Tool Box: CAN, CAN FD and LIN buses through the user's adapters. Start with get_status. "
        + "Frames are written as in Linux cansend: 123#1122 (11-bit), 18FEF100#11 (29-bit), 123##1AABB (CAN FD). "
        + "Filters use the app's syntax: 7DF, 100-1FF, !123, fd, err, ch1. "
        + "Only devices the user allowed can be opened, and the user's permission level limits what may be sent.";

    private const int MaxLines = 500;

    // ------------------------------------------------------------ read-only

    [McpServerTool(Name = "get_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The tool box's state: version, permission level, open channels with bitrate, state and load, loaded databases, recording.")]
    public Task<string> GetStatus(CancellationToken ct) => Run(async () =>
    {
        ToolBoxStatusDto s = await host.GetStatusAsync(ct).ConfigureAwait(false);
        var b = new StringBuilder();
        b.AppendLine(Inv($"CANbus Tool Box {s.Version}; permission {s.Permission}; {s.TraceFrames:N0} frames seen."));
        b.AppendLine(s.Channels.Count == 0 ? "No channel is open." : "Channels:");
        foreach (ChannelDto c in s.Channels) b.AppendLine("  " + Describe(c));
        b.AppendLine(s.Databases.Count == 0 ? "No database is loaded." : "Databases:");
        foreach (DatabaseDto d in s.Databases) b.AppendLine(Inv($"  {d.File} ({d.Format}): {d.Messages} messages, {d.Signals} signals{(d.J1939 ? ", J1939" : string.Empty)}"));
        if (s.Recording is { } r) b.AppendLine(Inv($"Recording: {(r.Running ? "running" : "stopped")}, {r.Path}, {r.Written:N0} frames."));
        if (s.Scripts > 0 || s.XcpSessions > 0) b.AppendLine(Inv($"{s.Scripts} script(s) running, {s.XcpSessions} XCP session(s)."));
        return b.ToString();
    });

    [McpServerTool(Name = "list_devices", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The CAN and LIN devices the adapters find, and whether a client may open each.")]
    public Task<string> ListDevices(CancellationToken ct) => Run(async () =>
    {
        DeviceListDto list = await host.ListDevicesAsync(ct).ConfigureAwait(false);
        var b = new StringBuilder();
        foreach (DeviceDto d in list.Devices)
        {
            string abilities = string.Join(", ", new[] { d.Fd ? "FD" : null, d.Xl ? "XL" : null, d.Lin ? "LIN" : null, d.ListenOnly ? "listen-only" : null }.Where(x => x is not null));
            b.AppendLine($"{d.Spec}  {d.Name}{(abilities.Length > 0 ? $" ({abilities})" : string.Empty)}{(d.Allowed ? string.Empty : "  [not allowed]")}");
        }

        foreach (UnavailableAdapterDto u in list.Unavailable) b.AppendLine($"{u.Adapter}: {u.Reason}");
        return b.Length == 0 ? "No devices found." : b.ToString();
    });

    [McpServerTool(Name = "get_recent_frames", ReadOnly = true, OpenWorld = false)]
    [Description("Frames from the trace, oldest first. Without 'since' it gives the newest ones. Each line: seq, time (s), channel, direction, frame, message name.")]
    public Task<string> GetRecentFrames(
        [Description("Only frames that pass this filter, such as 7DF or 100-1FF or !123 or err")] string? filter = null,
        [Description("How many, at most 500")] int limit = 100,
        [Description("Read from this sequence number on, as 'next' said last time")] long? since = null,
        CancellationToken ct = default) => Run(async () =>
    {
        limit = Math.Clamp(limit, 1, MaxLines);
        TracePageDto page;
        if (since is { } from)
        {
            page = await host.GetFramesAsync(from, filter, limit, ct).ConfigureAwait(false);
        }
        else
        {
            // The newest: look back a window and keep the end.
            ToolBoxStatusDto s = await host.GetStatusAsync(ct).ConfigureAwait(false);
            long start = Math.Max(0, s.TraceFrames - (string.IsNullOrWhiteSpace(filter) ? limit : 50_000));
            var frames = new List<FrameDto>();
            long next = start;
            while (true)
            {
                TracePageDto p = await host.GetFramesAsync(next, filter, 10_000, ct).ConfigureAwait(false);
                frames.AddRange(p.Frames);
                if (frames.Count > limit) frames.RemoveRange(0, frames.Count - limit);
                if (p.Next == next) break;
                next = p.Next;
            }

            page = new TracePageDto(frames, next, 0);
        }

        var b = new StringBuilder();
        foreach (FrameDto f in page.Frames) b.AppendLine(Inv($"{f.Seq} {f.T:0.000000} ch{f.Ch} {f.Dir,-4} {f.Text}{(f.Name is null ? string.Empty : "  " + f.Name)}"));
        b.AppendLine(page.Frames.Count == 0 ? "No frames." : Inv($"next: {page.Next}"));
        if (page.Lost > 0) b.AppendLine(Inv($"{page.Lost:N0} frames left the trace before they were read."));
        return b.ToString();
    });

    [McpServerTool(Name = "get_message_stats", ReadOnly = true, OpenWorld = false)]
    [Description("The per-ID view: each identifier seen with its count, cycle time and last payload.")]
    public Task<string> GetMessageStats([Description("Only this channel")] int? channel = null, CancellationToken ct = default) => Run(async () =>
    {
        IReadOnlyList<MessageStatsDto> stats = await host.GetMessageStatsAsync(channel, ct).ConfigureAwait(false);
        var b = new StringBuilder();
        foreach (MessageStatsDto m in stats.Take(MaxLines))
        {
            b.AppendLine(Inv($"ch{m.Ch} {m.Last.Dir,-4} {m.Id,-8} {m.Count,8:N0}x  {(m.CycleMs is { } c ? $"{c:0.#} ms" : "-"),-9} {m.Last.Data}{(m.Name is null ? string.Empty : "  " + m.Name)}"));
        }

        if (stats.Count > MaxLines) b.AppendLine(Inv($"… and {stats.Count - MaxLines} more."));
        return stats.Count == 0 ? "No frames seen yet." : b.ToString();
    });

    [McpServerTool(Name = "list_messages", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Messages in the loaded databases, with their IDs and signal names.")]
    public Task<string> ListMessages([Description("Part of the name, or the hex ID")] string? search = null, CancellationToken ct = default) => Run(async () =>
    {
        IReadOnlyList<MessageInfoDto> list = await host.ListMessagesAsync(search, ct).ConfigureAwait(false);
        var b = new StringBuilder();
        foreach (MessageInfoDto m in list.Take(MaxLines))
        {
            b.AppendLine(Inv($"{m.Id,-8} {m.Name} ({m.Size} bytes{(m.CycleMs is { } c ? $", every {c:0.#} ms" : string.Empty)}): {string.Join(", ", m.Signals.Select(s => s.Name))}"));
        }

        if (list.Count > MaxLines) b.AppendLine(Inv($"… and {list.Count - MaxLines} more; search to narrow it."));
        return list.Count == 0 ? "No such message; is a database loaded?" : b.ToString();
    });

    [McpServerTool(Name = "describe_message", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One message's signals: position, scaling, range, unit and value tables.")]
    public Task<string> DescribeMessage([Description("The message's name")] string name, CancellationToken ct = default) => Run(async () =>
    {
        MessageInfoDto m = (await host.ListMessagesAsync(name, ct).ConfigureAwait(false)).FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The databases have no message {name}.");
        return McpResources.Describe(m);
    });

    [McpServerTool(Name = "get_signal_values", ReadOnly = true, OpenWorld = false)]
    [Description("The newest decoded value of each signal seen on the bus.")]
    public Task<string> GetSignalValues(
        [Description("Signals as Message.Signal or Signal; all when empty")] string[]? names = null,
        [Description("Only this channel")] int? channel = null,
        CancellationToken ct = default) => Run(async () =>
    {
        IReadOnlyList<SignalValueDto> values = await host.GetSignalsAsync(names, channel, ct).ConfigureAwait(false);
        var b = new StringBuilder();
        foreach (SignalValueDto v in values.Take(MaxLines)) b.AppendLine(Inv($"ch{v.Ch} {v.Message}.{v.Signal} = {v.Text}{(v.Unit.Length > 0 && !v.Text.Contains(v.Unit, StringComparison.Ordinal) ? " " + v.Unit : string.Empty)}  (t {v.T:0.000})"));
        if (values.Count > MaxLines) b.AppendLine(Inv($"… and {values.Count - MaxLines} more; name the signals to narrow it."));
        return values.Count == 0 ? "No values yet: is a database loaded and the message on the bus?" : b.ToString();
    });

    [McpServerTool(Name = "decode_frame", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Decodes a frame written as in cansend (123#1122) with the loaded databases.")]
    public Task<string> DecodeFrame(string frame, int channel = 1, CancellationToken ct = default) => Run(async () =>
    {
        DecodedFrameDto d = await host.DecodeAsync(frame, channel, ct).ConfigureAwait(false);
        if (d.Message is null) return $"{d.Frame.Text}: no message in the loaded databases has ID {d.Frame.Id}.";
        var b = new StringBuilder($"{d.Frame.Text} is {d.Message}:\n");
        foreach (SignalValueDto v in d.Signals) b.AppendLine($"  {v.Signal} = {v.Text}");
        return b.ToString();
    });

    [McpServerTool(Name = "j1939_lookup", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Names of J1939 parameter groups (PGN), suspect parameters (SPN) and failure modes (FMI). Give any of them; a 29-bit CAN ID gives its PGN, source and priority.")]
    public Task<string> J1939Lookup(uint? pgn = null, uint? spn = null, byte? fmi = null, [Description("A 29-bit identifier in hex")] string? canId = null) => Run(() =>
    {
        var b = new StringBuilder();
        if (canId is not null)
        {
            if (!uint.TryParse(canId.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? canId[2..] : canId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id))
            {
                throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"'{canId}' is not a hex CAN ID.");
            }

            uint p = J1939Id.Pgn(id);
            b.AppendLine(Inv($"ID {id:X8}: PGN {p} ({J1939Catalog.PgnText(p)}), source {id & 0xFF:X2}, priority {J1939Id.Priority(id)}"));
        }

        if (pgn is { } g)
        {
            b.AppendLine(J1939Catalog.PgnText(g));
            if (J1939Catalog.FindPgn(g) is { } info)
            {
                foreach (J1939Spn s in info.Spns) b.AppendLine(Inv($"  SPN {s.Spn} {s.Name}: bit {s.StartBit}, {s.Length} bits, ×{s.Resolution} {(s.Offset != 0 ? $"{s.Offset:+0.###;-0.###} " : string.Empty)}{s.Unit}"));
            }
        }

        if (spn is { } n) b.AppendLine(J1939Catalog.SpnText(n));
        if (fmi is { } f) b.AppendLine(Inv($"FMI {f}: {J1939Catalog.FmiName(f)}"));
        return Task.FromResult(b.Length == 0 ? "Give a pgn, spn, fmi or canId." : b.ToString());
    });

    [McpServerTool(Name = "bus_health", ReadOnly = true, OpenWorld = false)]
    [Description("A channel's bus health: error frames by type, error counters, bus-off, load.")]
    public Task<string> BusHealth(int channel = 1, CancellationToken ct = default) => Run(async () => (await host.GetHealthAsync(channel, ct).ConfigureAwait(false)).Summary);

    [McpServerTool(Name = "summarize_log", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads a log file (ASC, BLF, TRC, CSV, MF4 …) and summarizes it: length, identifiers with counts and cycle times, error frames, message names from the loaded databases. Reads only.")]
    public Task<string> SummarizeLog([Description("Full path of the log file")] string path, CancellationToken ct = default) => Run(async () =>
    {
        if (!File.Exists(path)) throw new ToolBoxException(ToolBoxErrorKind.NotFound, $"The file {path} does not exist.");
        IReadOnlyList<MessageInfoDto> known = await host.ListMessagesAsync(null, ct).ConfigureAwait(false);
        return await Task.Run(() => LogSummary.Summarize(path, known, ct), ct).ConfigureAwait(false);
    });

    // ------------------------------------------------------------ acting

    [McpServerTool(Name = "open_channel", Destructive = false, OpenWorld = true)]
    [Description("Opens a device as the next free channel. Needs the Control permission, and the device must be allowed. Device as list_devices shows it, such as virtual:demo or pcan:usb1.")]
    public Task<string> OpenChannel(string device, int? bitrate = null, bool fd = false, int? dataBitrate = null, bool listenOnly = false, CancellationToken ct = default) => Run(async () =>
        "Opened " + Describe(await host.OpenChannelAsync(new OpenChannelRequest(device, bitrate, fd, dataBitrate, listenOnly), ct).ConfigureAwait(false)));

    [McpServerTool(Name = "close_channel", Destructive = true, OpenWorld = true)]
    [Description("Closes a channel. Needs Control.")]
    public Task<string> CloseChannel(int channel, CancellationToken ct = default) => Run(async () =>
    {
        await host.CloseChannelAsync(channel, ct).ConfigureAwait(false);
        return Inv($"Closed channel {channel}.");
    });

    [McpServerTool(Name = "send_frames", Destructive = true, OpenWorld = true)]
    [Description("Sends frames on a channel, written as in cansend: 123#1122, 18FEF100#11, 123##1AABB. Real ECUs act on what they receive. Needs Transmit.")]
    public Task<string> SendFrames(int channel, string[] frames, CancellationToken ct = default) => Run(async () =>
        Inv($"Sent {await host.SendFramesAsync(channel, frames, ct).ConfigureAwait(false)} frame(s) on channel {channel}."));

    [McpServerTool(Name = "send_message", Destructive = true, OpenWorld = true)]
    [Description("Encodes a database message from signal values (numbers or value-table texts; others take their start values) and sends it. Needs Transmit.")]
    public Task<string> SendMessage(int channel, string message, Dictionary<string, string>? signals = null, CancellationToken ct = default) => Run(async () =>
    {
        FrameDto f = await host.SendMessageAsync(channel, message, signals ?? [], ct).ConfigureAwait(false);
        return $"Sent {f.Name} as {f.Text} on channel {channel}.";
    });

    [McpServerTool(Name = "load_database", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Loads a DBC, LDF, ARXML, KCD or SYM file to decode with, or 'j1939' for the built-in J1939 groups. Needs Control.")]
    public Task<string> LoadDatabase(string path, CancellationToken ct = default) => Run(async () =>
    {
        DatabaseDto d = await host.LoadDatabaseAsync(path, ct).ConfigureAwait(false);
        return Inv($"Loaded {d.File}: {d.Messages} messages, {d.Signals} signals.") + (d.Warnings.Count > 0 ? $" {d.Warnings.Count} warning(s): {string.Join("; ", d.Warnings.Take(5))}" : string.Empty);
    });

    [McpServerTool(Name = "uds_request", Destructive = true, OpenWorld = true)]
    [Description("Sends one UDS request over ISO-TP and returns the answer, such as 22 F1 90 to read the VIN. Reading needs Transmit; session, security and routine services need Control; ECU reset, DTC clearing, writes and flashing are refused.")]
    public Task<string> UdsRequest(
        int channel,
        [Description("Hex bytes, such as 22 F1 90")] string request,
        [Description("Request ID in hex, default 7E0")] string txId = "7E0",
        [Description("Response ID in hex, default 7E8")] string rxId = "7E8",
        int timeoutMs = 2000,
        CancellationToken ct = default) => Run(async () =>
    {
        uint tx = HexId(txId), rx = HexId(rxId);
        UdsResultDto r = await host.UdsRequestAsync(new Integration.UdsRequest(channel, request, tx, rx, tx > 0x7FF || rx > 0x7FF, TimeoutMs: timeoutMs), ct).ConfigureAwait(false);
        if (!r.Positive) return $"{r.Request} → {r.Error}";
        return Inv($"{r.Request} → {r.Response} ({r.Ms:0} ms){(r.Decoded.Count == 0 ? Ascii(r.Response) : string.Empty)}") + string.Concat(r.Decoded.Select(v => $"\n  {v.Name} = {v.Text}"));
    });

    [McpServerTool(Name = "list_diagnostic_names", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The ECU's data identifiers (DIDs), trouble codes and routines that the loaded .diag file names. Read a DID with uds_request 22 and its four digits.")]
    public Task<string> ListDiagnosticNames([Description("Part of the name, or the code")] string? search = null, CancellationToken ct = default) => Run(async () =>
    {
        DiagnosticNamesDto names = await host.GetDiagnosticNamesAsync(ct).ConfigureAwait(false);
        List<string> lines =
        [
            .. names.Dids.Select(d => $"DID {d.Did} {d.Name}{(d.Fields.Count > 0 ? $": {string.Join(", ", d.Fields)}" : string.Empty)}"),
            .. names.Dtcs.Select(d => $"DTC {d.Code} {d.Text}"),
            .. names.Routines.Select(r => $"Routine {r.Code} {r.Text}"),
        ];
        if (lines.Count == 0) return "No diagnostic names are loaded (a .diag file: the app's Diagnostics tab, or --names on the command line).";
        if (!string.IsNullOrWhiteSpace(search)) lines = [.. lines.Where(l => l.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))];
        if (lines.Count == 0) return $"Nothing named like '{search}'.";
        string more = lines.Count > MaxLines ? Inv($"\n… and {lines.Count - MaxLines} more; search to narrow it.") : string.Empty;
        return (names.Ecu.Length > 0 ? names.Ecu + "\n" : string.Empty) + string.Join("\n", lines.Take(MaxLines)) + more;
    });

    [McpServerTool(Name = "obd_read", Destructive = false, OpenWorld = true)]
    [Description("Reads an OBD-II mode 01 PID from every ECU that answers, such as 0C for engine speed or 05 for coolant temperature. Needs Transmit.")]
    public Task<string> ObdRead(int channel, [Description("The PID in hex")] string pid, CancellationToken ct = default) => Run(async () =>
    {
        IReadOnlyList<ObdValueDto> values = await host.ReadObdAsync(channel, (byte)HexId(pid), ct).ConfigureAwait(false);
        return string.Join("\n", values.Select(v => $"ECU {v.Ecu}: {v.Name} = {v.Text}"));
    });

    [McpServerTool(Name = "start_recording", Destructive = false, OpenWorld = false)]
    [Description("Records the bus to a log file; its extension picks the format (.asc, .blf, .trc, .csv, .mf4). Needs Control.")]
    public Task<string> StartRecording(string path, [Description("Only frames that pass this filter")] string? filter = null, int? channel = null, CancellationToken ct = default) => Run(async () =>
    {
        RecordingDto r = await host.StartRecordingAsync(new RecordingRequest(path, Filter: filter, Channel: channel), ct).ConfigureAwait(false);
        return $"Recording to {r.Path}.";
    });

    [McpServerTool(Name = "stop_recording", Destructive = false, OpenWorld = false)]
    [Description("Stops the recording. Needs Control.")]
    public Task<string> StopRecording(CancellationToken ct = default) => Run(async () =>
    {
        RecordingDto? r = await host.StopRecordingAsync(ct).ConfigureAwait(false);
        return r is null ? "Nothing was recording." : Inv($"Stopped: {r.Written:N0} frames in {string.Join(", ", r.Files)}.");
    });

    [McpServerTool(Name = "run_script", Destructive = true, OpenWorld = true)]
    [Description("Runs a C# script of the tool box's script API (Send, OnMessage, Every, Delay, Print, OpenUds …) and returns its output after up to waitSeconds; it keeps running after that. Needs Control.")]
    public Task<string> RunScript(string code, int? channel = null, [Description("How long to wait for output, 0–60 s")] int waitSeconds = 10, CancellationToken ct = default) => Run(async () =>
    {
        ScriptDto s = await host.RunScriptAsync(new ScriptRequest(Code: code, Channel: channel), ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(waitSeconds, 0, 60));
        while (s.State is "compiling" or "running" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            s = await host.GetScriptAsync(s.Id, ct).ConfigureAwait(false);
        }

        return Inv($"Script {s.Id}: {s.State}{(s.Passed + s.Failed > 0 ? $", tests {s.Passed} passed, {s.Failed} failed" : string.Empty)}.\n") + string.Join("\n", s.Output.TakeLast(200));
    });

    [McpServerTool(Name = "xcp_connect", Destructive = false, OpenWorld = true)]
    [Description("Connects to an ECU by XCP on CAN (or CCP) with its A2L file, and lists its measurements and characteristics. Needs Transmit.")]
    public Task<string> XcpConnect(int channel, [Description("Full path of the A2L file")] string a2l, bool ccp = false, CancellationToken ct = default) => Run(async () =>
    {
        XcpSessionDto s = await host.OpenXcpAsync(new XcpOpenRequest(channel, a2l, ccp), ct).ConfigureAwait(false);
        return Inv($"Session {s.Id}: {s.Description}\nMeasurements: {string.Join(", ", s.Measurements.Take(200))}\nCharacteristics: {string.Join(", ", s.Characteristics.Take(200))}");
    });

    [McpServerTool(Name = "xcp_read", Destructive = false, OpenWorld = true)]
    [Description("Reads a measurement or characteristic from the ECU by name. Needs Transmit.")]
    public Task<string> XcpRead(int session, string name, CancellationToken ct = default) => Run(async () =>
    {
        XcpValueDto v = await host.ReadXcpAsync(session, name, ct).ConfigureAwait(false);
        return $"{v.Name} = {v.Text}";
    });

    [McpServerTool(Name = "xcp_write", Destructive = true, OpenWorld = true)]
    [Description("Writes a characteristic in the ECU, within its A2L limits: numbers, or one text for an ASCII or value-table characteristic. Changes how the ECU behaves. Needs Control.")]
    public Task<string> XcpWrite(int session, string name, string[] values, CancellationToken ct = default) => Run(async () =>
    {
        XcpValueDto v = await host.WriteXcpAsync(session, name, values, ct).ConfigureAwait(false);
        return $"{v.Name} is now {v.Text}";
    });

    // ------------------------------------------------------------ helpers

    private static async Task<string> Run(Func<Task<string>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (ToolBoxException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private static string Describe(ChannelDto c) =>
        Inv($"ch{c.Channel}: {c.Name} ({c.Device}), {c.Bitrate / 1000.0:0.###} kbit/s{(c.Fd ? Inv($", FD {c.DataBitrate / 1000.0:0.###} kbit/s") : string.Empty)}{(c.ListenOnly ? ", listen-only" : string.Empty)}, {c.State}{(c.Load is { } l ? $", load {l:P0}" : string.Empty)}");

    private static uint HexId(string text)
    {
        string t = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)
            ? v
            : throw new ToolBoxException(ToolBoxErrorKind.BadRequest, $"'{text}' is not hex.");
    }

    /// <summary>A response's data bytes as text when they are printable, such as a VIN.</summary>
    private static string Ascii(string? hex)
    {
        if (hex is null) return string.Empty;
        byte[] bytes = Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));
        if (bytes.Length < 6) return string.Empty;
        ReadOnlySpan<byte> data = bytes.AsSpan(3);
        foreach (byte c in data)
        {
            if (c is < 0x20 or > 0x7E) return string.Empty;
        }

        return $" \"{Encoding.ASCII.GetString(data)}\"";
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Database messages as MCP resources: <c>canbus://messages/{name}</c>.</summary>
[McpServerResourceType]
public sealed class McpResources(IToolBoxHost host)
{
    [McpServerResource(UriTemplate = "canbus://messages/{name}", Name = "message", MimeType = "text/plain")]
    [Description("A message of the loaded databases with its signals.")]
    public async Task<string> Message(string name, CancellationToken ct)
    {
        MessageInfoDto m = (await host.ListMessagesAsync(name, ct).ConfigureAwait(false)).FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"The databases have no message {name}.");
        return Describe(m);
    }

    [McpServerResource(UriTemplate = "canbus://status", Name = "status", MimeType = "application/json")]
    [Description("The tool box's state as JSON.")]
    public async Task<string> Status(CancellationToken ct) =>
        System.Text.Json.JsonSerializer.Serialize(await host.GetStatusAsync(ct).ConfigureAwait(false), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    internal static string Describe(MessageInfoDto m)
    {
        var b = new StringBuilder();
        b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{m.Name}: ID {m.Id}{(m.Ext ? " (29-bit)" : string.Empty)}, {m.Size} bytes{(m.Fd ? ", CAN FD" : string.Empty)}{(m.J1939 ? ", J1939" : string.Empty)}{(m.Sender is null ? string.Empty : $", sent by {m.Sender}")}{(m.CycleMs is { } c ? $", every {c:0.#} ms" : string.Empty)}; from {m.File}"));
        if (m.Comment.Length > 0) b.AppendLine(m.Comment);
        foreach (SignalInfoDto s in m.Signals)
        {
            b.Append(string.Create(CultureInfo.InvariantCulture, $"  {s.Name}: bit {s.StartBit}, {s.Length} bits {(s.BigEndian ? "Motorola" : "Intel")}{(s.Signed ? " signed" : string.Empty)}, ×{s.Factor} {s.Offset:+0.###;-0.###;+0}, {s.Minimum}..{s.Maximum} {s.Unit}"));
            if (s.Values.Count > 0) b.Append("; " + string.Join(", ", s.Values.Take(20).Select(v => $"{v.Key}={v.Value}")));
            if (s.Comment.Length > 0) b.Append(" — " + s.Comment);
            b.AppendLine();
        }

        return b.ToString();
    }
}

/// <summary>A log file in a few lines, for <c>summarize_log</c>.</summary>
internal static class LogSummary
{
    public static string Summarize(string path, IReadOnlyList<MessageInfoDto> known, CancellationToken ct)
    {
        var names = new Dictionary<(string Id, bool Ext), string>();
        foreach (MessageInfoDto m in known) names.TryAdd((m.Id, m.Ext), m.Name);
        var ids = new Dictionary<(int Ch, string Id, bool Ext), (long Count, long FirstNs, long LastNs)>();
        long frames = 0, errors = 0, first = long.MaxValue, last = long.MinValue;
        foreach (CanFrame f in LogFormats.ReadFrames(path))
        {
            if ((frames & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            frames++;
            first = Math.Min(first, f.TimestampNs);
            last = Math.Max(last, f.TimestampNs);
            if (f.IsError)
            {
                errors++;
                continue;
            }

            var key = (f.Channel, f.IdText, f.IsExtended);
            ids[key] = ids.TryGetValue(key, out var e) ? (e.Count + 1, e.FirstNs, f.TimestampNs) : (1, f.TimestampNs, f.TimestampNs);
        }

        if (frames == 0) return $"{Path.GetFileName(path)} holds no frames.";
        double seconds = (last - first) / 1e9;
        var b = new StringBuilder();
        b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(path)}: {frames:N0} frames over {seconds:0.###} s, {ids.Count} identifiers, {errors:N0} error frames."));
        foreach (var (key, v) in ids.OrderBy(k => k.Key.Ch).ThenBy(k => k.Key.Ext).ThenBy(k => k.Key.Id, StringComparer.Ordinal).Take(300))
        {
            string cycle = v.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $"{(v.LastNs - v.FirstNs) / 1e6 / (v.Count - 1):0.#} ms") : "-";
            string name = names.TryGetValue((key.Id, key.Ext), out string? n) ? "  " + n : string.Empty;
            b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  ch{key.Ch} {key.Id,-8} {v.Count,8:N0}x  {cycle}{name}"));
        }

        if (ids.Count > 300) b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  … and {ids.Count - 300} more identifiers."));
        return b.ToString();
    }
}
