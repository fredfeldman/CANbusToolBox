using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CanToolBox.Core;

public sealed record ReplayOptions
{
    /// <summary>1 = real time, 2 = twice as fast; 0 or less = as fast as possible.</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>Start again from the beginning when the frames run out.</summary>
    public bool Loop { get; init; }

    /// <summary>Only replay frames that pass this filter.</summary>
    public FrameFilter Filter { get; init; } = FrameFilter.All;
}

/// <summary>
/// Plays frames back with their original spacing, handing each one to a callback when it is due.
/// Used both to send a log onto a bus and to play a log as if it were a live bus.
/// </summary>
/// <remarks>
/// Windows normally wakes threads only every 15.6 ms. While a replay runs, the system timer is raised
/// to 1 ms and the last stretch before each frame is spun, so frames go out within about 0.1 ms of
/// their time. Frames due at the same moment go out back to back.
/// </remarks>
public static class FrameReplayer
{
    /// <summary>Replays <paramref name="frames"/> (in timestamp order) until done or cancelled.</summary>
    /// <param name="emit">Called for each frame when it is due; its timestamp is the original one.</param>
    /// <returns>How many frames were emitted.</returns>
    public static Task<long> RunAsync(
        Func<IEnumerable<CanFrame>> frames,
        Func<CanFrame, CancellationToken, ValueTask> emit,
        ReplayOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(emit);
        ArgumentNullException.ThrowIfNull(options);

        // A dedicated thread: the timing loop sleeps and spins, which must not tie up pool threads.
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(Run(frames, emit, options, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                tcs.SetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Frame replay",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
        return tcs.Task;
    }

    private static long Run(Func<IEnumerable<CanFrame>> frames, Func<CanFrame, CancellationToken, ValueTask> emit, ReplayOptions options, CancellationToken ct)
    {
        using var timerResolution = TimerResolution.Raise();
        long emitted = 0;
        do
        {
            long? firstNs = null;
            var clock = Stopwatch.StartNew();
            foreach (CanFrame frame in frames())
            {
                ct.ThrowIfCancellationRequested();
                if (!options.Filter.Matches(frame)) continue;

                firstNs ??= frame.TimestampNs;
                if (options.Speed > 0)
                {
                    double dueSeconds = (frame.TimestampNs - firstNs.Value) / 1e9 / options.Speed;
                    WaitUntil(clock, dueSeconds, ct);
                }

                ValueTask pending = emit(frame, ct);
                if (!pending.IsCompletedSuccessfully) pending.AsTask().GetAwaiter().GetResult();
                emitted++;
            }
        }
        while (options.Loop && !ct.IsCancellationRequested && emitted > 0);

        ct.ThrowIfCancellationRequested(); // a cancel during the last frame still counts as cancelled
        return emitted;
    }

    private static void WaitUntil(Stopwatch clock, double dueSeconds, CancellationToken ct)
    {
        while (true)
        {
            double remaining = dueSeconds - clock.Elapsed.TotalSeconds;
            if (remaining <= 0) return;
            ct.ThrowIfCancellationRequested();
            if (remaining > 0.002)
            {
                // Sleep most of the way, in slices so cancellation is noticed.
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(remaining - 0.0015, 0.1)));
            }
            else
            {
                Thread.SpinWait(50);
            }
        }
    }

    /// <summary>Asks Windows for 1 ms timer resolution while a replay runs.</summary>
    private sealed class TimerResolution : IDisposable
    {
        private readonly bool _raised;

        private TimerResolution(bool raised) => _raised = raised;

        public static TimerResolution Raise() =>
            new(OperatingSystem.IsWindows() && TimeBeginPeriod(1) == 0);

        public void Dispose()
        {
            if (_raised) TimeEndPeriod(1);
        }

#pragma warning disable SYSLIB1054 // LibraryImport would need unsafe code in Core for two trivial calls
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);
#pragma warning restore SYSLIB1054
    }
}
