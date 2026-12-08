using System.Diagnostics;
using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;

namespace CanToolBox.Cli;

/// <summary>Commands that open a bus: devices, record, replay.</summary>
internal static class BusCommands
{
    public static async Task<int> DevicesAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        foreach (IBusAdapter adapter in c.Adapters)
        {
            if (!adapter.IsAvailable)
            {
                c.Out.WriteLine($"{adapter.DisplayName}: not available ({adapter.UnavailableReason})");
                continue;
            }

            IReadOnlyList<DeviceInfo> devices;
            try
            {
                devices = await adapter.EnumerateAsync(c.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                c.Out.WriteLine($"{adapter.DisplayName}: cannot list devices ({ex.Message})");
                continue;
            }

            if (adapter is LogPlaybackAdapter)
            {
                c.Out.WriteLine($"{adapter.DisplayName}: give a log file as the device, such as --device trace.blf");
                continue;
            }

            if (devices.Count == 0)
            {
                c.Out.WriteLine($"{adapter.DisplayName}: no devices"
                    + (adapter.Id == "network" ? "; give socketcand://host/can0 or cannelloni://host as the device" : string.Empty));
                continue;
            }

            c.Out.WriteLine($"{adapter.DisplayName}:");
            int width = devices.Max(d => Devices.Spec(d).Length);
            foreach (DeviceInfo d in devices) c.Out.WriteLine($"  {Devices.Spec(d).PadRight(width)}  {d.DisplayName}{Abilities(d.Capabilities)}");
        }

        return Cli.Ok;
    }

    public static async Task<int> RecordAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        string path = c.Args.Required("output");
        TimeSpan? duration = c.Args.Duration("duration");
        DbcSet dbc = c.LoadDbc();
        RecordingOptions options = Recording(c.Args, dbc);
        CheckWritable(path);

        IBusChannel channel = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
        await using var dispatcher = new FrameDispatcher();
        LogRecorder recorder;
        try
        {
            recorder = LogRecorder.Start(path, options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            await channel.DisposeAsync();
            throw new CliException($"Cannot record to {path}: {ex.Message}");
        }

        string how = options.Describe();
        c.Out.WriteLine($"Recording {channel.Device.DisplayName} to {path}{(how.Length > 0 ? $" ({how})" : string.Empty)}; Ctrl+C stops.");
        dispatcher.AddSink(recorder);
        dispatcher.Attach(channel);
        var clock = Stopwatch.StartNew();
        string ended = "Stopped";
        try
        {
            while (true)
            {
                if (recorder.Error is not null) break;
                if (recorder.State == RecorderState.Stopped)
                {
                    ended = "Stopped by the trigger";
                    break;
                }

                if (duration is { } d && clock.Elapsed >= d)
                {
                    ended = "Time is up";
                    break;
                }

                await Task.Delay(100, c.Token);
            }
        }
        catch (OperationCanceledException) when (c.Token.IsCancellationRequested)
        {
            // Ctrl+C: finish the file.
        }
        finally
        {
            await dispatcher.DetachAsync(channel);
            await channel.DisposeAsync();
            await recorder.DisposeAsync();
        }

        if (recorder.Error is { } err)
        {
            c.Error.WriteLine($"Recording failed: {err.Message}");
            return Cli.Error;
        }

        IReadOnlyList<string> files = recorder.Files;
        string where = files.Count switch
        {
            0 => "no file (the start trigger never fired)",
            1 => files[0],
            _ => $"{files.Count} files, {Path.GetFileName(files[0])} to {Path.GetFileName(files[^1])}",
        };
        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{ended}. Saved {recorder.Written:N0} frames to {where}")
            + (recorder.Skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {recorder.Skipped:N0} the format cannot hold") : string.Empty)
            + (recorder.Dropped > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {recorder.Dropped:N0} lost because the disk could not keep up") : string.Empty)
            + ".");
        return Cli.Ok;
    }

    public static async Task<int> ReplayAsync(CliContext c)
    {
        string file = c.Args.Value(0, "log to replay");
        c.Args.NoMoreValuesThan(1);
        if (!File.Exists(file)) throw new CliException($"The log {file} does not exist.");
        FormatOf(file);
        FrameFilter filter = Filter(c.Args.Get("filter"), "filter");
        double speed = c.Args.Number("speed", 0, 1000) ?? 1;
        bool loop = c.Args.Has("loop");
        TimeSpan? duration = c.Args.Duration("duration");

        IBusChannel channel = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
        if (channel.Config.ListenOnly)
        {
            await channel.DisposeAsync();
            throw new UsageException("A listen-only bus cannot send.");
        }

        // Received frames are read and dropped, so the channel's queue does not fill.
        await using var dispatcher = new FrameDispatcher();
        dispatcher.Attach(channel);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(c.Token);
        if (duration is { } d) cts.CancelAfter(d);
        BusConfig config = channel.Config;
        bool lin = channel.Device.Capabilities.IsLin;
        long skipped = 0;
        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Replaying {file} onto {channel.Device.DisplayName} at {(speed <= 0 ? "full speed" : $"{speed:0.##}×")}{(loop ? ", looping" : string.Empty)}; Ctrl+C stops."));
        long emitted;
        string ended = "Done";
        try
        {
            emitted = await FrameReplayer.RunAsync(
                () => LogFormats.ReadFrames(file),
                async (frame, ct) =>
                {
                    if (!FrameReplayer.CanSendOn(config, lin, frame))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }

                    await channel.SendAsync(frame with { Channel = config.Channel, Direction = FrameDirection.Tx }, ct);
                },
                new ReplayOptions { Speed = speed, Loop = loop, Filter = filter },
                cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            emitted = -1;
            ended = c.Token.IsCancellationRequested ? "Stopped" : "Time is up";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            throw new CliException($"Replay failed: {ex.Message}");
        }
        finally
        {
            await dispatcher.DetachAsync(channel);
            await channel.DisposeAsync();
        }

        string sent = emitted >= 0 ? string.Create(CultureInfo.InvariantCulture, $"{emitted - skipped:N0} frames sent") : "replay ended";
        c.Out.WriteLine($"{ended}: {sent}"
            + (skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {skipped:N0} skipped (error frames, or FD/XL/LIN frames this bus is not set up for)") : string.Empty)
            + ".");
        return Cli.Ok;
    }

    /// <summary>The recording options, checked as the app's Recording tab checks them.</summary>
    internal static RecordingOptions Recording(CliArgs args, DbcSet dbc)
    {
        FrameFilter filter = Filter(args.Get("filter"), "filter");
        FrameTrigger? start = Trigger(args.Get("start"), "start", dbc);
        FrameTrigger? stop = Trigger(args.Get("stop"), "stop", dbc);
        double pre = args.Number("pre", 0, 3600) ?? 0;
        double post = args.Number("post", 0, 3600) ?? 0;
        double? mb = args.Number("split-mb", RecordingOptions.MinSplitMegabytes, 1_000_000);
        double? minutes = args.Number("split-min", RecordingOptions.MinSplitSeconds / 60.0, 7 * 24 * 60);
        bool rearm = args.Has("rearm");
        if (pre > 0 && start is null) throw new UsageException("--pre needs --start.");
        if (post > 0 && stop is null) throw new UsageException("--post needs --stop.");
        if (rearm && (start is null || stop is null)) throw new UsageException("--rearm needs --start and --stop.");
        return new RecordingOptions
        {
            Filter = filter,
            Start = start,
            Stop = stop,
            PreTrigger = TimeSpan.FromSeconds(pre),
            PostTrigger = TimeSpan.FromSeconds(post),
            Rearm = rearm,
            SplitBytes = mb is double m ? (long)(m * 1_048_576) : null,
            SplitAfter = minutes is double t ? TimeSpan.FromMinutes(t) : null,
        };
    }

    internal static FrameFilter Filter(string? text, string option)
    {
        if (string.IsNullOrWhiteSpace(text)) return FrameFilter.All;
        return FrameFilter.TryParse(text, out FrameFilter? filter, out string? error) ? filter! : throw new UsageException($"--{option}: {error}");
    }

    internal static LogFormat FormatOf(string path)
    {
        try
        {
            return LogFormats.ForPath(path);
        }
        catch (NotSupportedException ex)
        {
            throw new UsageException($"{path}: {ex.Message}");
        }
    }

    /// <summary>Fails early, before the bus is opened, when the folder is missing or the format unknown.</summary>
    internal static void CheckWritable(string path)
    {
        FormatOf(path);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null && !Directory.Exists(dir)) throw new CliException($"The folder {dir} does not exist.");
    }

    private static FrameTrigger? Trigger(string? text, string option, DbcSet dbc)
    {
        if (text is null) return null;
        return FrameTrigger.TryParse(text, dbc, out FrameTrigger? trigger, out string? error)
            ? trigger
            : throw new UsageException($"--{option}: {error}{(dbc.IsEmpty && error?.Contains("DBC", StringComparison.Ordinal) == true ? " Give one with --dbc." : string.Empty)}");
    }

    private static string Abilities(AdapterCapabilities caps)
    {
        var parts = new List<string>();
        if (caps.IsLin) parts.Add("LIN");
        if (caps.SupportsFd) parts.Add("FD");
        if (caps.SupportsXl) parts.Add("XL");
        if (caps.ListenOnly) parts.Add("listen-only");
        return parts.Count == 0 ? string.Empty : $"  [{string.Join(", ", parts)}]";
    }
}
