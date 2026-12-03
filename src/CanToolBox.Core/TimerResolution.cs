using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CanToolBox.Core;

/// <summary>
/// Precise waiting on Windows. Threads normally wake only every 15.6 ms; while one of these is held
/// the system timer runs at 1 ms, and the last stretch before a deadline is spun.
/// </summary>
public sealed class TimerResolution : IDisposable
{
    private readonly bool _raised;

    private TimerResolution(bool raised) => _raised = raised;

    public static TimerResolution Raise() =>
        new(OperatingSystem.IsWindows() && TimeBeginPeriod(1) == 0);

    /// <summary>
    /// Waits until <paramref name="clock"/> reaches <paramref name="dueSeconds"/>, or <paramref name="wake"/>
    /// is signalled. Returns false when woken early.
    /// </summary>
    /// <remarks>
    /// On Windows 10 1803 and later the sleep uses a high-resolution waitable timer, which wakes within
    /// about half a millisecond even when the system timer runs at its default 15.6 ms (busy machine,
    /// no visible window). Elsewhere it falls back to an ordinary timed wait.
    /// </remarks>
    public static bool WaitUntil(Stopwatch clock, double dueSeconds, WaitHandle wake)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(wake);
        while (true)
        {
            double remaining = dueSeconds - clock.Elapsed.TotalSeconds;
            if (remaining <= 0) return true;
            if (remaining > 0.0015)
            {
                // Sleep most of the way, in slices so a wake-up is noticed; spin the rest.
                double sleep = Math.Min(remaining - 0.001, 0.1);
                if (HighResolutionTimer.ForThisThread() is { } timer)
                {
                    timer.Start(sleep);
                    if (WaitHandle.WaitAny([wake, timer]) == 0) return false;
                }
                else if (wake.WaitOne(TimeSpan.FromSeconds(sleep)))
                {
                    return false;
                }
            }
            else
            {
                Thread.SpinWait(50);
            }
        }
    }

    public void Dispose()
    {
        if (_raised) TimeEndPeriod(1);
    }

#pragma warning disable SYSLIB1054 // LibraryImport would need unsafe code in Core for a few trivial calls
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);
#pragma warning restore SYSLIB1054

    /// <summary>A per-thread high-resolution waitable timer (CREATE_WAITABLE_TIMER_HIGH_RESOLUTION).</summary>
    private sealed class HighResolutionTimer : WaitHandle
    {
        private const uint CreateWaitableTimerHighResolution = 0x2;
        private const uint TimerAllAccess = 0x1F0003;

        [ThreadStatic]
        private static HighResolutionTimer? _current;

        [ThreadStatic]
        private static bool _unavailable;

        private HighResolutionTimer(IntPtr handle) => SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, ownsHandle: true);

        /// <summary>This thread's timer, or null where high-resolution timers do not exist.</summary>
        public static HighResolutionTimer? ForThisThread()
        {
            if (_current is not null || _unavailable) return _current;
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
            {
                _unavailable = true;
                return null;
            }

            IntPtr handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (handle == IntPtr.Zero)
            {
                _unavailable = true;
                return null;
            }

            _current = new HighResolutionTimer(handle);
            return _current;
        }

        public void Start(double seconds)
        {
            long dueTime = -(long)(seconds * 10_000_000); // negative: relative, in 100 ns units
            SetWaitableTimer(SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle timer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
    }
}
