using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>
/// Plays a log file back as if it were a live bus: its frames arrive on the channel with their
/// original spacing (scaled by the speed) and original channel numbers, stamped with the current time.
/// </summary>
/// <remarks>
/// Options in <see cref="BusConfig.AdapterOptions"/>: <c>file</c> (required), <c>speed</c> (1 = real time,
/// 0 = as fast as possible) and <c>loop</c> (true/false). Frames sent on the channel are echoed back.
/// </remarks>
public sealed class LogPlaybackAdapter : IBusAdapter
{
    public const string AdapterId = "playback";
    public const string FileOption = "file";
    public const string SpeedOption = "speed";
    public const string LoopOption = "loop";

    public static DeviceInfo Device { get; } = new(AdapterId, "file", "Log file playback…", new AdapterCapabilities
    {
        SupportsFd = true,
        SupportsXl = true,
        ListenOnly = true,
    });

    public string Id => AdapterId;

    public string DisplayName => "Log playback";

    public bool IsAvailable => true;

    public string? UnavailableReason => null;

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<DeviceInfo>>([Device]);

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.AdapterOptions.TryGetValue(FileOption, out string? path) || string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Log playback needs a file.", nameof(config));
        }

        LogFormats.ForPath(path); // fails early on an unknown extension
        if (!File.Exists(path)) throw new FileNotFoundException("The log file does not exist.", path);

        double speed = config.AdapterOptions.TryGetValue(SpeedOption, out string? s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 1.0;
        bool loop = config.AdapterOptions.TryGetValue(LoopOption, out string? l) && bool.TryParse(l, out bool b) && b;

        return ValueTask.FromResult<IBusChannel>(new LogPlaybackChannel(device, config, path, new ReplayOptions { Speed = speed, Loop = loop }));
    }
}

public sealed class LogPlaybackChannel : BusChannelBase
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task<long> _replay;

    public LogPlaybackChannel(DeviceInfo device, BusConfig config, string path, ReplayOptions options)
        : base(device, config)
    {
        Path = path;
        UpdateStatus(s => s with { State = BusState.ErrorActive });
        _replay = FrameReplayer.RunAsync(
            () => LogFormats.ReadFrames(path),
            (frame, _) =>
            {
                Publish(frame with { TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
                return ValueTask.CompletedTask;
            },
            options,
            _cts.Token);
        _replay.ContinueWith(
            t =>
            {
                Finished = true;
                if (t.IsFaulted) PlaybackError = t.Exception?.GetBaseException();
                UpdateStatus(s => s with { State = BusState.Stopped, AdapterErrors = s.AdapterErrors + (t.IsFaulted ? 1 : 0) });
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public string Path { get; }

    /// <summary>True once the whole file has been played (and not looping) or playback failed.</summary>
    public bool Finished { get; private set; }

    public Exception? PlaybackError { get; private set; }

    protected override bool StampChannel => false;

    protected override ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        if (Config.ReceiveOwnMessages)
        {
            Publish(frame with { Channel = Config.Channel, Direction = FrameDirection.TxEcho, TimestampNs = HostClock.NowNs });
        }

        return ValueTask.CompletedTask;
    }

    protected override async ValueTask CloseCoreAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _replay.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (_replay.IsFaulted)
        {
            // Already reported through PlaybackError; closing must not fail because playback did.
        }

        _cts.Dispose();
    }
}
