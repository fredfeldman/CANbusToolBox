using System.Diagnostics;
using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Logging;

namespace CanToolBox.Cli;

/// <summary>Bus diagnostics: detect-bitrate and health.</summary>
internal static class HealthCommands
{
    public static async Task<int> DetectBitrateAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        string spec = c.Args.Required("device");
        var options = new BitrateDetectOptions
        {
            Bitrates = Rates(c.Args.Get("rates")),
            ListenTime = c.Args.Duration("listen") ?? TimeSpan.FromSeconds(1),
            StopAtFirstMatch = !c.Args.Has("all"),
            FdEnabled = c.Args.Has("fd"),
            DataBitrate = c.Args.Bitrate("data-bitrate") ?? 2_000_000,
        };
        if (options.ListenTime <= TimeSpan.Zero) throw new UsageException("--listen must be longer than 0.");

        (IBusAdapter adapter, DeviceInfo device, Dictionary<string, string> adapterOptions) = await Devices.FindAsync(spec, c.Args, c.Adapters, c.Token);
        if (adapter is LogPlaybackAdapter) throw new CliException("A log file has no bitrate to detect; open a device.");
        if (adapter.Id == "network") throw new CliException("Over the network the bitrate is whatever the Linux interface is set to; detect it on that machine.");
        if (BitrateDetector.WhyNot(device) is { } why) throw new CliException(why);
        if (options.FdEnabled && !device.Capabilities.SupportsFd) throw new CliException($"{device.DisplayName} cannot do CAN FD.");

        IReadOnlyList<int> rates = BitrateDetector.RatesFor(device, options);
        c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Listening on {device.DisplayName} at up to {rates.Count} rates, {options.ListenTime.TotalSeconds:0.###} s each, listen-only."));
        BitrateDetectResult result = await BitrateDetector.DetectAsync(adapter, device, options with { AdapterOptions = adapterOptions },
            new SyncProgress<BitrateProbe>(p => c.Out.WriteLine("  " + p)), c.Token);
        c.Out.WriteLine(result.Message);
        if (result.Bitrate is int found) c.Out.WriteLine($"Use: --bitrate {Short(found)}");
        return result.Bitrate is null ? Cli.Failed : Cli.Ok;
    }

    public static async Task<int> HealthAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(1);
        string? log = c.Args.Values.Count > 0 ? c.Args.Values[0] : null;
        if (log is not null && c.Args.Has("device")) throw new UsageException("Give a log file or --device, not both.");
        if (log is null && !c.Args.Has("device")) throw new UsageException("Give a log file to analyse, or --device to watch a bus.");
        if (log is not null && c.Args.Has("duration")) throw new UsageException("--duration is for watching a bus with --device.");
        string? csv = c.Args.Get("csv");
        if (csv is not null) BusCommands.CheckWritable(csv);
        int errorLines = (int)(c.Args.Number("errors", 0, 100_000) ?? 0);

        var monitor = new BusHealthMonitor(historySeconds: 24 * 3600, recentErrors: Math.Max(errorLines, 1));
        long timeBase;
        if (log is not null)
        {
            timeBase = Analyse(c, log, monitor);
        }
        else
        {
            timeBase = await WatchAsync(c, monitor);
        }

        IReadOnlyList<ChannelHealth> reports = monitor.Channels.Select(monitor.Report).OfType<ChannelHealth>().ToList();
        if (reports.Count == 0) c.Out.WriteLine("No frames.");
        foreach (ChannelHealth h in reports) c.Out.WriteLine(HealthReport.Summary(h));

        if (errorLines > 0)
        {
            IReadOnlyList<ErrorEvent> recent = monitor.RecentErrors();
            if (recent.Count > 0) c.Out.WriteLine($"Last {recent.Count} error frames:");
            foreach (ErrorEvent e in recent)
            {
                string what = e.Info is { } info ? info.ToString() : $"LIN {e.Frame.Id:X2} {e.Frame.LinErrorKind}";
                c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {(e.Frame.TimestampNs - timeBase) / 1e9,12:0.000000}  ch{e.Frame.Channel}  {what}"));
            }
        }

        if (csv is not null)
        {
            try
            {
                using var writer = new StreamWriter(csv);
                HealthReport.WriteHistoryCsv(writer, reports, timeBase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CliException($"Cannot write {csv}: {ex.Message}");
            }

            c.Out.WriteLine($"History written to {csv}");
        }

        bool bad = reports.Any(h => h.ErrorFrames + h.LinErrors > 0 || h.BusOffCount > 0 || BusHealthMonitor.Severity(h.WorstState) >= BusHealthMonitor.Severity(BusState.ErrorPassive));
        return c.Args.Has("fail-on-errors") && bad ? Cli.Failed : Cli.Ok;
    }

    /// <summary>Feeds a log into the monitor; returns the time base (the first frame's time).</summary>
    private static long Analyse(CliContext c, string log, BusHealthMonitor monitor)
    {
        BusCommands.FormatOf(log);
        int nominal = c.Args.Bitrate("bitrate") ?? 500_000;
        int data = c.Args.Bitrate("data-bitrate") ?? 2_000_000;
        long? first = null;
        var known = new HashSet<int>();
        try
        {
            foreach (CanFrame frame in LogFormats.ReadFrames(log))
            {
                c.Token.ThrowIfCancellationRequested();
                first ??= frame.TimestampNs;
                if (known.Add(frame.Channel)) monitor.SetBitrates(frame.Channel, frame.IsLin ? 19_200 : nominal, data);
                monitor.OnFrame(frame);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or NotSupportedException)
        {
            throw new CliException($"Cannot read {log}: {ex.Message}");
        }

        monitor.Finish();
        return first ?? 0;
    }

    /// <summary>Watches the bus until --duration or Ctrl+C, printing a line every few seconds; returns the time base.</summary>
    private static async Task<long> WatchAsync(CliContext c, BusHealthMonitor monitor)
    {
        TimeSpan? duration = c.Args.Duration("duration");
        IBusChannel channel = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
        long timeBase = HostClock.NowNs;
        int number = channel.Config.Channel;
        monitor.SetBitrates(number, channel.Config.NominalBitrate, channel.Config.FdEnabled ? channel.Config.DataBitrate : channel.Config.NominalBitrate);
        monitor.UpdateStatus(number, channel.Status);
        void OnStatus(object? sender, BusStatus status) => monitor.UpdateStatus(number, status);
        channel.StatusChanged += OnStatus;

        await using var dispatcher = new FrameDispatcher();
        dispatcher.AddSink(monitor);
        dispatcher.Attach(channel);
        c.Out.WriteLine($"Watching {channel.Device.DisplayName}, {channel.Config.NominalBitrate / 1000.0:0.###} kbit/s; Ctrl+C stops.");
        var clock = Stopwatch.StartNew();
        long printed = 0;
        try
        {
            while (duration is not { } d || clock.Elapsed < d)
            {
                await Task.Delay(200, c.Token);
                monitor.Tick(HostClock.NowNs);
                if (monitor.Report(number) is { } h && h.CompletedSeconds >= printed + 5)
                {
                    printed = h.CompletedSeconds;
                    HealthSample last = h.History[^1];
                    string counters = last.TransmitErrorCounter is int tec
                        ? string.Create(CultureInfo.InvariantCulture, $"  TEC {tec} REC {last.ReceiveErrorCounter}")
                        : string.Empty;
                    c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {h.CompletedSeconds,5} s  load {last.Load ?? 0,6:P1}  {last.Frames,6:N0} frames/s  {last.Errors,5:N0} errors/s  {h.State}{counters}"));
                }
            }
        }
        catch (OperationCanceledException) when (c.Token.IsCancellationRequested)
        {
            // Ctrl+C: report what was seen.
        }
        finally
        {
            channel.StatusChanged -= OnStatus;
            await dispatcher.DetachAsync(channel);
            monitor.UpdateStatus(number, channel.Status);
            await channel.DisposeAsync();
            monitor.Finish();
        }

        return timeBase;
    }

    private static List<int>? Rates(string? text)
    {
        if (text is null) return null;
        var rates = new List<int>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!CliValues.TryParseBitrate(part, out int rate)) throw new UsageException($"--rates: '{part}' is not a bitrate, such as 500k or 1M.");
            if (!rates.Contains(rate)) rates.Add(rate);
        }

        if (rates.Count == 0) throw new UsageException("--rates needs at least one bitrate.");
        return rates;
    }

    private static string Short(int bitrate) => bitrate >= 1_000_000 && bitrate % 1_000_000 == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1_000_000}M")
        : string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1000.0:0.###}k");

    /// <summary>Reports on the caller's thread, unlike <see cref="Progress{T}"/>, so lines come out in order.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
