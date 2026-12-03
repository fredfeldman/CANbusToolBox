using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CanToolBox.Core;

/// <summary>
/// Precise waiting on Windows. Threads normally wake only every 15.6 ms; while one of these is held
/// the system timer runs at 1 ms, and the last stretch before a deadline is spun.
/// </summary>
internal sealed class TimerResolution : IDisposable
{
    private readonly bool _raised;

    private TimerResolution(bool raised) => _raised = raised;

    public static TimerResolution Raise() =>
        new(OperatingSystem.IsWindows() && TimeBeginPeriod(1) == 0);

    /// <summary>
    /// Waits until <paramref name="clock"/> reaches <paramref name="dueSeconds"/>, or <paramref name="wake"/>
    /// is signalled. Returns false when woken early.
    /// </summary>
    public static bool WaitUntil(Stopwatch clock, double dueSeconds, WaitHandle wake)
    {
        while (true)
        {
            double remaining = dueSeconds - clock.Elapsed.TotalSeconds;
            if (remaining <= 0) return true;
            if (remaining > 0.002)
            {
                // Sleep most of the way, in slices so a wake-up is noticed.
                if (wake.WaitOne(TimeSpan.FromSeconds(Math.Min(remaining - 0.0015, 0.1)))) return false;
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

#pragma warning disable SYSLIB1054 // LibraryImport would need unsafe code in Core for two trivial calls
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);
#pragma warning restore SYSLIB1054
}
