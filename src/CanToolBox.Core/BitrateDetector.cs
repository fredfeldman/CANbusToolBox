using System.Globalization;

namespace CanToolBox.Core;

/// <summary>What listening at one bitrate found.</summary>
/// <param name="Bitrate">The nominal bitrate tried.</param>
/// <param name="Frames">Valid frames received.</param>
/// <param name="Errors">Error frames received, plus any rise of the receive error counter.</param>
/// <param name="Problem">Why the rate could not be tried, such as a device that cannot time it; null when it was.</param>
public sealed record BitrateProbe(int Bitrate, int Frames, int Errors, string? Problem = null)
{
    /// <summary>Frames arrived and errors were at most a tenth of them.</summary>
    public bool Matches => Problem is null && Frames > 0 && Errors * 10 <= Frames;

    public override string ToString()
    {
        string rate = BitrateDetector.Format(Bitrate);
        if (Problem is not null) return $"{rate}: skipped, {Problem}";
        return string.Create(CultureInfo.InvariantCulture, $"{rate}: {Frames:N0} frames, {Errors:N0} errors{(Matches ? " ✓" : string.Empty)}");
    }
}

/// <summary>The outcome of <see cref="BitrateDetector.DetectAsync"/>.</summary>
/// <param name="Bitrate">The bitrate found, or null.</param>
/// <param name="Probes">Every rate tried, in order.</param>
/// <param name="Message">One line for the user.</param>
public sealed record BitrateDetectResult(int? Bitrate, IReadOnlyList<BitrateProbe> Probes, string Message);

/// <summary>Options for <see cref="BitrateDetector.DetectAsync"/>.</summary>
public sealed record BitrateDetectOptions
{
    /// <summary>Rates to try, in this order; null tries <see cref="BitrateDetector.StandardBitrates"/> (or the device's fixed list).</summary>
    public IReadOnlyList<int>? Bitrates { get; init; }

    /// <summary>The longest time to listen at each rate.</summary>
    public TimeSpan ListenTime { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Error-free frames after which a rate counts as found without listening longer.</summary>
    public int EnoughFrames { get; init; } = 20;

    /// <summary>Stop at the first rate with <see cref="EnoughFrames"/> error-free frames; otherwise try every rate and take the best.</summary>
    public bool StopAtFirstMatch { get; init; } = true;

    /// <summary>The channel number stamped on frames while listening.</summary>
    public int Channel { get; init; } = 1;

    /// <summary>Listen with CAN FD on, so FD frames count as frames rather than errors.</summary>
    public bool FdEnabled { get; init; }

    public int DataBitrate { get; init; } = 2_000_000;

    public IReadOnlyDictionary<string, string> AdapterOptions { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Finds a CAN bus's nominal bitrate by opening the device listen-only at each standard rate in turn and
/// counting valid frames and errors. Listen-only matters: a node that acknowledges or sends error flags at
/// the wrong rate disturbs the bus, so devices without listen-only are refused.
/// </summary>
public static class BitrateDetector
{
    /// <summary>The usual CAN rates, most common first.</summary>
    public static readonly IReadOnlyList<int> StandardBitrates =
        [500_000, 250_000, 125_000, 1_000_000, 100_000, 83_333, 50_000, 800_000, 33_333, 20_000, 10_000];

    /// <summary>Why <paramref name="device"/> cannot be used, or null when it can.</summary>
    public static string? WhyNot(DeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Capabilities.IsLin) return "Bitrate detection is for CAN; a LIN bus's baud rate comes from its LDF or the master.";
        if (!device.Capabilities.ListenOnly)
            return $"{device.DisplayName} has no listen-only mode. Trying wrong bitrates without it would send error flags and disturb the bus.";
        return null;
    }

    /// <summary>The rates that will be tried on <paramref name="device"/>.</summary>
    public static IReadOnlyList<int> RatesFor(DeviceInfo device, BitrateDetectOptions options)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<int> rates = options.Bitrates ?? StandardBitrates;
        if (device.Capabilities.FixedNominalBitrates is { } fixedRates)
        {
            rates = options.Bitrates is null
                ? [.. StandardBitrates.Where(fixedRates.Contains), .. fixedRates.Where(r => !StandardBitrates.Contains(r))]
                : [.. rates.Where(fixedRates.Contains)];
        }

        return rates;
    }

    /// <summary>Tries each rate in turn; <paramref name="progress"/> hears about each one as it finishes.</summary>
    /// <exception cref="InvalidOperationException">The device has no listen-only mode, or is a LIN device.</exception>
    public static async Task<BitrateDetectResult> DetectAsync(IBusAdapter adapter, DeviceInfo device, BitrateDetectOptions? options = null,
        IProgress<BitrateProbe>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(device);
        options ??= new BitrateDetectOptions();
        if (WhyNot(device) is { } why) throw new InvalidOperationException(why);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ListenTime, TimeSpan.Zero);

        IReadOnlyList<int> rates = RatesFor(device, options);
        if (rates.Count == 0) return new BitrateDetectResult(null, [], $"{device.DisplayName} supports none of the rates asked for.");

        var probes = new List<BitrateProbe>();
        foreach (int rate in rates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BitrateProbe probe = await ProbeAsync(adapter, device, rate, options, cancellationToken).ConfigureAwait(false);
            probes.Add(probe);
            progress?.Report(probe);
            if (options.StopAtFirstMatch && probe.Matches && probe.Errors == 0 && probe.Frames >= options.EnoughFrames) break;
        }

        return Decide(probes);
    }

    /// <summary>Picks the best rate from the probes: most frames, errors weighing ten times as much.</summary>
    public static BitrateDetectResult Decide(IReadOnlyList<BitrateProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        BitrateProbe? best = probes.Where(p => p.Matches).OrderByDescending(p => p.Frames - (10L * p.Errors)).FirstOrDefault();
        if (best is not null)
        {
            string note = best.Errors > 0 ? string.Create(CultureInfo.InvariantCulture, $", with {best.Errors:N0} errors") : string.Empty;
            return new BitrateDetectResult(best.Bitrate, probes,
                string.Create(CultureInfo.InvariantCulture, $"The bus runs at {Format(best.Bitrate)} ({best.Frames:N0} frames{note})."));
        }

        List<BitrateProbe> tried = probes.Where(p => p.Problem is null).ToList();
        string message = tried.Count == 0
            ? "No rate could be tried: " + (probes.FirstOrDefault()?.Problem ?? "the device refused them all.")
            : tried.All(p => p.Frames == 0 && p.Errors == 0)
                ? "No traffic at any rate. Is the bus running, are CAN-H and CAN-L the right way round, and is something else on the bus acknowledging frames?"
                : "No rate gave clean frames. The bus may use a rate not tried, an unusual sample point, or have wiring or termination faults.";
        return new BitrateDetectResult(null, probes, message);
    }

    /// <summary>"500 kbit/s", "83.333 kbit/s", "1 Mbit/s".</summary>
    public static string Format(int bitrate) => bitrate >= 1_000_000 && bitrate % 1000 == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1e6:0.###} Mbit/s")
        : string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1e3:0.###} kbit/s");

    private static async Task<BitrateProbe> ProbeAsync(IBusAdapter adapter, DeviceInfo device, int rate, BitrateDetectOptions options, CancellationToken cancellationToken)
    {
        var config = new BusConfig
        {
            Channel = options.Channel,
            NominalBitrate = rate,
            ListenOnly = true,
            FdEnabled = options.FdEnabled && device.Capabilities.SupportsFd,
            DataBitrate = options.DataBitrate,
            ReceiveOwnMessages = false,
            AdapterOptions = options.AdapterOptions,
        };

        IBusChannel channel;
        try
        {
            channel = await adapter.OpenAsync(device, config, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BitrateProbe(rate, 0, 0, ex.Message);
        }

        await using (channel.ConfigureAwait(false))
        {
            int frames = 0, errors = 0;
            int? firstRec = channel.Status.ReceiveErrorCounter;
            using var listen = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            listen.CancelAfter(options.ListenTime);
            try
            {
                while (await channel.Received.WaitToReadAsync(listen.Token).ConfigureAwait(false))
                {
                    while (channel.Received.TryRead(out CanFrame? frame))
                    {
                        if (frame.IsError) errors++;
                        else if (frame.Direction == FrameDirection.Rx) frames++;
                    }

                    if (options.StopAtFirstMatch && errors == 0 && frames >= options.EnoughFrames) break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // the listen time is up
            }

            // Adapters that report errors only through the counters, not as error frames, still give the rate away.
            if (channel.Status.ReceiveErrorCounter is int rec && rec > (firstRec ?? 0) && errors == 0) errors = rec - (firstRec ?? 0);
            return new BitrateProbe(rate, frames, errors);
        }
    }
}
