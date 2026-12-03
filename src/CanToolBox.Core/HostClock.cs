using System.Diagnostics;

namespace CanToolBox.Core;

/// <summary>
/// The single monotonic time base for the whole tool: nanoseconds since the process started.
/// Adapters with hardware timestamps convert them to this time base so frames from
/// different adapters can be merged in one trace.
/// </summary>
public static class HostClock
{
    private static readonly long Origin = Stopwatch.GetTimestamp();

    /// <summary>The wall-clock time at which <see cref="NowNs"/> was zero.</summary>
    public static DateTimeOffset OriginWallClock { get; } = DateTimeOffset.Now;

    public static long NowNs
    {
        get
        {
            long ticks = Stopwatch.GetTimestamp() - Origin;
            return (long)(ticks * (1_000_000_000.0 / Stopwatch.Frequency));
        }
    }
}
