using System.Threading.Channels;

namespace CanToolBox.Integration;

/// <summary>Frames or values pushed to one subscriber, oldest dropped first when the subscriber falls behind.</summary>
public interface IToolBoxSubscription<T> : IAsyncDisposable
{
    ChannelReader<T> Reader { get; }

    /// <summary>Items dropped because the subscriber read too slowly.</summary>
    long Dropped { get; }
}

/// <summary>
/// Everything other programs may do with the tool box: the HTTP API, the MCP server and the socketcand server all
/// call this, and so get the same behaviour and the same permission checks. The headless host serves
/// <c>cantoolbox serve</c> and <c>cantoolbox mcp</c>; the app has its own host over its view models.
/// </summary>
/// <remarks>
/// Every method may throw <see cref="ToolBoxException"/>; its <see cref="ToolBoxException.Kind"/> says why. Methods
/// that act check <see cref="Permission"/> first. Channels are numbered from 1 as in the app.
/// </remarks>
public interface IToolBoxHost : IAsyncDisposable
{
    ToolBoxPermission Permission { get; }

    /// <summary>Raised for every call that acted (opened, sent, recorded, wrote), from any thread.</summary>
    event EventHandler<ActivityDto>? Activity;

    Task<ToolBoxStatusDto> GetStatusAsync(CancellationToken cancellationToken = default);

    // ---- Devices and channels ----

    Task<DeviceListDto> ListDevicesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChannelDto>> ListChannelsAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens a device as the next free channel. Control; and the device must be allowed.</summary>
    Task<ChannelDto> OpenChannelAsync(OpenChannelRequest request, CancellationToken cancellationToken = default);

    /// <summary>Control.</summary>
    Task CloseChannelAsync(int channel, CancellationToken cancellationToken = default);

    // ---- Frames ----

    /// <summary>Sends frames written as in the send box (<c>123#1122</c>). Transmit.</summary>
    /// <returns>How many were sent.</returns>
    Task<int> SendFramesAsync(int channel, IReadOnlyList<string> frames, CancellationToken cancellationToken = default);

    /// <summary>The trace from sequence number <paramref name="since"/> on, at most <paramref name="limit"/> frames that pass <paramref name="filter"/>.</summary>
    Task<TracePageDto> GetFramesAsync(long since = 0, string? filter = null, int limit = 1000, CancellationToken cancellationToken = default);

    /// <summary>Live frames that pass <paramref name="filter"/> (the app's filter syntax).</summary>
    Task<IToolBoxSubscription<FrameDto>> SubscribeFramesAsync(string? filter = null, int capacity = 10_000, CancellationToken cancellationToken = default);

    /// <summary>The per-ID view.</summary>
    Task<IReadOnlyList<MessageStatsDto>> GetMessageStatsAsync(int? channel = null, CancellationToken cancellationToken = default);

    // ---- Databases and signals ----

    Task<IReadOnlyList<DatabaseDto>> ListDatabasesAsync(CancellationToken cancellationToken = default);

    /// <summary>Loads a DBC, LDF, ARXML, KCD or SYM file, or <c>j1939</c> for the built-in list. Control.</summary>
    Task<DatabaseDto> LoadDatabaseAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Control.</summary>
    Task UnloadDatabasesAsync(CancellationToken cancellationToken = default);

    /// <summary>Messages whose name contains <paramref name="search"/> (all when null).</summary>
    Task<IReadOnlyList<MessageInfoDto>> ListMessagesAsync(string? search = null, CancellationToken cancellationToken = default);

    /// <summary>Decodes a frame written as in the send box.</summary>
    Task<DecodedFrameDto> DecodeAsync(string frame, int channel = 1, CancellationToken cancellationToken = default);

    /// <summary>The newest value of each signal seen; <paramref name="names"/> as <c>Message.Signal</c> or <c>Signal</c> limits them.</summary>
    Task<IReadOnlyList<SignalValueDto>> GetSignalsAsync(IReadOnlyList<string>? names = null, int? channel = null, CancellationToken cancellationToken = default);

    /// <summary>Every new value of the named signals (all signals when null).</summary>
    Task<IToolBoxSubscription<SignalValueDto>> SubscribeSignalsAsync(IReadOnlyList<string>? names = null, int capacity = 10_000, CancellationToken cancellationToken = default);

    /// <summary>
    /// Encodes a message from signal values (numbers or value-table texts; signals not given take their start values)
    /// and sends it. Transmit.
    /// </summary>
    Task<FrameDto> SendMessageAsync(int channel, string message, IReadOnlyDictionary<string, string> signals, CancellationToken cancellationToken = default);

    // ---- Recording ----

    /// <summary>Control. Only one recording runs at a time.</summary>
    Task<RecordingDto> StartRecordingAsync(RecordingRequest request, CancellationToken cancellationToken = default);

    /// <summary>Control. Returns the finished recording, or null when none ran.</summary>
    Task<RecordingDto?> StopRecordingAsync(CancellationToken cancellationToken = default);

    Task<RecordingDto?> GetRecordingAsync(CancellationToken cancellationToken = default);

    // ---- Health ----

    Task<HealthDto> GetHealthAsync(int channel, CancellationToken cancellationToken = default);

    // ---- Diagnostics ----

    /// <summary>The data identifiers, trouble codes and routines the loaded diagnostic file names.</summary>
    Task<DiagnosticNamesDto> GetDiagnosticNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>One UDS request and its answer. Transmit. A negative answer is a result, not an exception.</summary>
    Task<UdsResultDto> UdsRequestAsync(UdsRequest request, CancellationToken cancellationToken = default);

    /// <summary>An OBD-II mode 01 PID from every ECU that answers. Transmit.</summary>
    Task<IReadOnlyList<ObdValueDto>> ReadObdAsync(int channel, byte pid, CancellationToken cancellationToken = default);

    // ---- XCP and CCP ----

    /// <summary>Connects with an A2L file. Transmit.</summary>
    Task<XcpSessionDto> OpenXcpAsync(XcpOpenRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<XcpSessionDto>> ListXcpAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads a measurement or characteristic. Transmit (it talks to the ECU).</summary>
    Task<XcpValueDto> ReadXcpAsync(int session, string name, CancellationToken cancellationToken = default);

    /// <summary>Writes a characteristic: numbers, or one text for ASCII and value tables. Control.</summary>
    Task<XcpValueDto> WriteXcpAsync(int session, string name, IReadOnlyList<string> values, CancellationToken cancellationToken = default);

    /// <summary>Transmit.</summary>
    Task CloseXcpAsync(int session, CancellationToken cancellationToken = default);

    // ---- Scripts ----

    /// <summary>Starts a script. Control.</summary>
    Task<ScriptDto> RunScriptAsync(ScriptRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScriptDto>> ListScriptsAsync(CancellationToken cancellationToken = default);

    Task<ScriptDto> GetScriptAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>Control.</summary>
    Task<ScriptDto> StopScriptAsync(int id, CancellationToken cancellationToken = default);
}
