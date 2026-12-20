using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Integration;

/// <summary>What a client of the integration API may do. Each level includes the ones before it.</summary>
public enum ToolBoxPermission
{
    /// <summary>Read only: status, devices, frames, signals, databases, health.</summary>
    Observe,

    /// <summary>Also send frames and diagnostic requests on channels that are already open.</summary>
    Transmit,

    /// <summary>Also open and close channels, load databases, record, run scripts and write calibration.</summary>
    Control,
}

/// <summary>Why an operation failed, so each interface can answer in its own terms (HTTP status, MCP error).</summary>
public enum ToolBoxErrorKind
{
    /// <summary>A mistake in the request: bad text, a value out of range (HTTP 400).</summary>
    BadRequest,

    /// <summary>The permission level is too low, or the device is not allowed (HTTP 403).</summary>
    Forbidden,

    /// <summary>No such channel, signal, session or script (HTTP 404).</summary>
    NotFound,

    /// <summary>Not possible in the current state: the bus is not open, a recording is already running (HTTP 409).</summary>
    Conflict,

    /// <summary>Too many frames or requests a second (HTTP 429).</summary>
    TooManyRequests,

    /// <summary>An ECU or device did not answer in time (HTTP 504).</summary>
    Timeout,

    /// <summary>The device, file or ECU refused (HTTP 502 or 500).</summary>
    Failed,
}

/// <summary>An operation of the integration API that could not be done; the message is meant for the client's user.</summary>
public sealed class ToolBoxException(ToolBoxErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public ToolBoxErrorKind Kind { get; } = kind;
}

/// <summary>A device an adapter found.</summary>
/// <param name="Spec">The text that opens it: <c>adapter:id</c>.</param>
public sealed record DeviceDto(string Spec, string Adapter, string Name, bool Fd, bool Xl, bool Lin, bool ListenOnly, bool Allowed);

/// <summary>An adapter that cannot be used, and why.</summary>
public sealed record UnavailableAdapterDto(string Adapter, string Reason);

public sealed record DeviceListDto(IReadOnlyList<DeviceDto> Devices, IReadOnlyList<UnavailableAdapterDto> Unavailable);

/// <summary>What to open.</summary>
/// <param name="Device"><c>adapter:id</c>, part of a device's name, a socketcand/cannelloni URL or a log file.</param>
/// <param name="Bitrate">Nominal bitrate; 500 000 by default (19 200 on LIN).</param>
public sealed record OpenChannelRequest(
    string Device,
    int? Bitrate = null,
    bool Fd = false,
    int? DataBitrate = null,
    bool ListenOnly = false,
    double? PlaybackSpeed = null);

/// <summary>An open channel.</summary>
/// <param name="Load">Bus load over the last whole second, 0–1, when known.</param>
public sealed record ChannelDto(int Channel, string Device, string Name, int Bitrate, bool Fd, int? DataBitrate, bool ListenOnly, bool Lin, string State, int? Tec, int? Rec, double? Load);

/// <summary>A loaded signal database.</summary>
public sealed record DatabaseDto(string File, string Format, int Messages, int Signals, bool J1939, IReadOnlyList<string> Warnings);

/// <summary>The recording in progress or the last one.</summary>
public sealed record RecordingDto(bool Running, string Path, string State, long Written, long Skipped, long Dropped, IReadOnlyList<string> Files, string? Error);

public sealed record ToolBoxStatusDto(
    string Version,
    string Permission,
    IReadOnlyList<ChannelDto> Channels,
    IReadOnlyList<DatabaseDto> Databases,
    long TraceFrames,
    RecordingDto? Recording,
    int Scripts,
    int XcpSessions);

/// <summary>
/// A frame as the API shows it. <see cref="Text"/> is the send box form (<c>123#1122</c>, <c>18FEF100#…</c>,
/// <c>123##1AABB</c>), which is also what sending takes.
/// </summary>
/// <param name="Seq">Its place in the trace; give the next one as <c>since</c> to read on.</param>
/// <param name="T">Seconds since the host started its clock.</param>
/// <param name="Dir">rx, tx or echo.</param>
/// <param name="Fmt">classic, fd, xl or lin.</param>
/// <param name="Name">The message's name in the loaded databases, if any.</param>
public sealed record FrameDto(
    long Seq,
    double T,
    long TNs,
    int Ch,
    string Dir,
    string Id,
    bool Ext,
    string Fmt,
    bool Brs,
    bool Esi,
    bool Rtr,
    bool Err,
    int Dlc,
    string Data,
    string Text,
    string? Name)
{
    public static FrameDto From(CanFrame f, long seq, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(f);
        return new FrameDto(
            seq,
            f.TimestampNs / 1e9,
            f.TimestampNs,
            f.Channel,
            f.Direction switch { FrameDirection.Tx => "tx", FrameDirection.TxEcho => "echo", _ => "rx" },
            f.IdText,
            f.IsExtended,
            f.Format switch { FrameFormat.Fd => "fd", FrameFormat.Xl => "xl", FrameFormat.Lin => "lin", _ => "classic" },
            f.BitRateSwitch,
            f.ErrorStateIndicator,
            f.IsRemote,
            f.IsError,
            f.Dlc,
            Convert.ToHexString(f.Data.Span),
            CandumpText.Format(f),
            name);
    }
}

/// <summary>Frames read from the trace.</summary>
/// <param name="Next">The sequence number to read from next time.</param>
/// <param name="Lost">Frames that left the trace before they were read.</param>
public sealed record TracePageDto(IReadOnlyList<FrameDto> Frames, long Next, long Lost);

/// <summary>One identifier in the per-ID view.</summary>
public sealed record MessageStatsDto(int Ch, string Id, bool Ext, string? Name, long Count, double? CycleMs, double? MinCycleMs, double? MaxCycleMs, FrameDto Last);

/// <summary>A decoded signal value.</summary>
/// <param name="Text">The value as the database formats it, with the value-table text when there is one.</param>
public sealed record SignalValueDto(int Ch, string Message, string Signal, double Value, string Text, string Unit, double T, long TNs);

/// <summary>A frame decoded with the loaded databases.</summary>
public sealed record DecodedFrameDto(FrameDto Frame, string? Message, IReadOnlyList<SignalValueDto> Signals);

/// <summary>A signal in a database.</summary>
public sealed record SignalInfoDto(string Name, int StartBit, int Length, bool BigEndian, bool Signed, double Factor, double Offset, double Minimum, double Maximum, string Unit, string Comment, IReadOnlyDictionary<long, string> Values);

/// <summary>A message in a database, with its signals.</summary>
public sealed record MessageInfoDto(string Name, string Id, bool Ext, int Size, bool Fd, bool J1939, string? Sender, double? CycleMs, string Comment, string File, IReadOnlyList<SignalInfoDto> Signals);

/// <summary>Start a recording: the Recording tab's settings.</summary>
/// <param name="Path">The log to write; its extension picks the format.</param>
/// <param name="Channel">Only this channel; all of them when null.</param>
public sealed record RecordingRequest(
    string Path,
    string? Filter = null,
    string? Start = null,
    string? Stop = null,
    double PreSeconds = 0,
    double PostSeconds = 0,
    bool Rearm = false,
    double? SplitMegabytes = null,
    double? SplitMinutes = null,
    int? Channel = null);

/// <summary>A UDS request over ISO-TP on a channel.</summary>
/// <param name="Request">Hex bytes, such as <c>22 F1 90</c>.</param>
public sealed record UdsRequest(int Channel, string Request, uint TxId = 0x7E0, uint RxId = 0x7E8, bool Extended = false, bool Fd = false, int TimeoutMs = 2000);

/// <param name="Response">Hex bytes of the positive answer, or null.</param>
/// <param name="Error">The negative answer or the transport problem, or null.</param>
/// <param name="Decoded">What the answer says by the loaded diagnostic names: one DID's values, or the trouble codes.</param>
public sealed record UdsResultDto(string Request, string? Response, bool Positive, string? Error, byte? NegativeCode, double Ms, IReadOnlyList<DiagnosticValueDto> Decoded);

/// <summary>A decoded value: <c>0100 Engine speed</c>, <c>812.5 rpm</c>.</summary>
public sealed record DiagnosticValueDto(string Name, string Text, double? Value, string Unit);

/// <summary>A data identifier in the loaded diagnostic file, with the names and units of its values.</summary>
public sealed record DiagnosticDidDto(string Did, string Name, IReadOnlyList<string> Fields);

/// <summary>A trouble code or routine and its text.</summary>
public sealed record DiagnosticCodeDto(string Code, string Text);

/// <summary>What the loaded diagnostic file (<c>.diag</c>) names.</summary>
public sealed record DiagnosticNamesDto(string Ecu, IReadOnlyList<DiagnosticDidDto> Dids, IReadOnlyList<DiagnosticCodeDto> Dtcs, IReadOnlyList<DiagnosticCodeDto> Routines);

/// <summary>An OBD-II PID's value from one ECU.</summary>
public sealed record ObdValueDto(string Ecu, string Pid, string Name, string Text, double? Value);

/// <summary>An XCP or CCP connection made with an A2L file.</summary>
public sealed record XcpOpenRequest(int Channel, string A2l, bool Ccp = false, uint? CommandId = null, uint? ResponseId = null, ushort? Station = null, int TimeoutMs = 500);

public sealed record XcpSessionDto(int Id, int Channel, string Protocol, string A2l, string Description, IReadOnlyList<string> Measurements, IReadOnlyList<string> Characteristics);

/// <summary>A measurement or characteristic's value.</summary>
public sealed record XcpValueDto(string Name, IReadOnlyList<double> Values, string Text, string Unit);

/// <summary>Run a script: code, or a .csx file.</summary>
/// <param name="Channel">The channel the script's bus is; null for none.</param>
public sealed record ScriptRequest(string? Code = null, string? Path = null, int? Channel = null, string? Name = null);

/// <summary>A script that runs or ran.</summary>
/// <param name="State">compiling, running, finished, stopped or failed.</param>
/// <param name="Output">Its output lines (the newest, at most 1000): prints as they are, notes after "· ", errors after "! ".</param>
public sealed record ScriptDto(int Id, string Name, string State, IReadOnlyList<string> Output, int Passed, int Failed);

/// <summary>A channel's bus health.</summary>
public sealed record HealthDto(int Channel, long Frames, long ErrorFrames, double ErrorRate, IReadOnlyDictionary<string, long> ByType, string State, string WorstState, int? Tec, int? Rec, double? PeakLoad, double? AverageLoad, int BusOffCount, string Summary);

/// <summary>Something a client did that acted on a bus or the host, for the activity log.</summary>
public sealed record ActivityDto(DateTimeOffset Time, string Client, string Operation, string Detail, bool Ok);

internal static class Hex
{
    public static string Id(uint id, bool extended) => id.ToString(extended ? "X8" : "X3", CultureInfo.InvariantCulture);
}
