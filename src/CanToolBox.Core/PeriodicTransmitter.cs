using System.Diagnostics;

namespace CanToolBox.Core;

/// <summary>One message that <see cref="PeriodicTransmitter"/> sends on a cycle.</summary>
public sealed class PeriodicJob
{
    private CanFrame _frame;
    private long _sent;
    private long _failures;

    internal PeriodicJob(CanFrame frame, TimeSpan period, int burst, long? triggers)
    {
        _frame = frame;
        Period = period;
        Burst = burst;
        Triggers = triggers;
    }

    /// <summary>The frame sent; it can be changed while the job runs and the next cycle sends the new one.</summary>
    public CanFrame Frame
    {
        get => Volatile.Read(ref _frame);
        set => Volatile.Write(ref _frame, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public TimeSpan Period { get; }

    /// <summary>Frames sent back to back each cycle.</summary>
    public int Burst { get; }

    /// <summary>How many cycles to run; null runs until stopped.</summary>
    public long? Triggers { get; }

    /// <summary>Frames sent so far.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Frames the channel refused.</summary>
    public long Failures => Interlocked.Read(ref _failures);

    public Exception? LastError { get; private set; }

    /// <summary>False once the job was stopped or ran all its cycles.</summary>
    public bool IsRunning { get; internal set; } = true;

    internal double NextDueSeconds { get; set; }

    internal long CyclesDone { get; set; }

    internal void Count(Exception? error)
    {
        if (error is null)
        {
            Interlocked.Increment(ref _sent);
            return;
        }

        Interlocked.Increment(ref _failures);
        LastError = error;
    }
}

/// <summary>
/// Sends frames on fixed cycles, each job on its own period, from one dedicated timing thread.
/// A job that falls behind (a slow adapter, a busy PC) skips the missed cycles instead of sending them in a rush.
/// </summary>
public sealed class PeriodicTransmitter : IDisposable
{
    private readonly Func<CanFrame, CancellationToken, ValueTask> _send;
    private readonly List<PeriodicJob> _jobs = [];
    private readonly AutoResetEvent _changed = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Thread _thread;

    public PeriodicTransmitter(Func<CanFrame, CancellationToken, ValueTask> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _thread = new Thread(Run) { IsBackground = true, Name = "Periodic transmit", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public IReadOnlyList<PeriodicJob> Jobs
    {
        get
        {
            lock (_jobs) return _jobs.ToList();
        }
    }

    /// <summary>Starts sending <paramref name="frame"/> every <paramref name="period"/>; the first one goes now.</summary>
    /// <param name="burst">Frames sent back to back each cycle.</param>
    /// <param name="triggers">Cycles to run before the job ends by itself; null runs until stopped.</param>
    public PeriodicJob Start(CanFrame frame, TimeSpan period, int burst = 1, long? triggers = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (period < TimeSpan.FromMilliseconds(0.1))
        {
            throw new ArgumentOutOfRangeException(nameof(period), period, "The period must be at least 0.1 ms.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(burst, 1);
        if (triggers is <= 0) throw new ArgumentOutOfRangeException(nameof(triggers), triggers, "Run at least one cycle.");
        ObjectDisposedException.ThrowIf(_cts.IsCancellationRequested, this);

        var job = new PeriodicJob(frame, period, burst, triggers) { NextDueSeconds = _clock.Elapsed.TotalSeconds };
        lock (_jobs) _jobs.Add(job);
        _changed.Set();
        return job;
    }

    public void Stop(PeriodicJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        lock (_jobs) _jobs.Remove(job);
        job.IsRunning = false;
        _changed.Set();
    }

    public void StopAll()
    {
        lock (_jobs)
        {
            foreach (PeriodicJob job in _jobs) job.IsRunning = false;
            _jobs.Clear();
        }

        _changed.Set();
    }

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        StopAll();
        _cts.Cancel();
        _changed.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
        _cts.Dispose();
        _changed.Dispose();
    }

    private void Run()
    {
        using var resolution = TimerResolution.Raise();
        var due = new List<PeriodicJob>();
        CancellationToken ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            double next;
            lock (_jobs) next = _jobs.Count == 0 ? double.MaxValue : _jobs.Min(j => j.NextDueSeconds);

            if (next == double.MaxValue)
            {
                _changed.WaitOne();
                continue;
            }

            if (!TimerResolution.WaitUntil(_clock, next, _changed)) continue; // the job list changed

            double now = _clock.Elapsed.TotalSeconds;
            due.Clear();
            lock (_jobs) due.AddRange(_jobs.Where(j => j.NextDueSeconds <= now));

            foreach (PeriodicJob job in due)
            {
                if (ct.IsCancellationRequested) return;
                SendCycle(job, ct);
                job.CyclesDone++;
                double period = job.Period.TotalSeconds;
                job.NextDueSeconds += period;
                if (job.NextDueSeconds < now) job.NextDueSeconds = now + period; // fell behind: skip, do not catch up
                if (job.Triggers is long t && job.CyclesDone >= t)
                {
                    lock (_jobs) _jobs.Remove(job);
                    job.IsRunning = false;
                }
            }
        }
    }

    private void SendCycle(PeriodicJob job, CancellationToken ct)
    {
        for (int i = 0; i < job.Burst; i++)
        {
            try
            {
                ValueTask pending = _send(job.Frame, ct);
                if (!pending.IsCompletedSuccessfully) pending.AsTask().GetAwaiter().GetResult();
                job.Count(null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                job.Count(ex);
                return; // the rest of this burst would fail the same way
            }
        }
    }
}

/// <summary>One step of a transmit sequence.</summary>
/// <param name="DelayAfter">Pause after this step before the next one (and before the sequence starts over).</param>
/// <param name="Burst">Copies sent back to back.</param>
public sealed record SequenceStep(CanFrame Frame, TimeSpan DelayAfter, int Burst = 1);

public static class TransmitSequence
{
    /// <summary>Sends the steps in order with their delays, <paramref name="repeat"/> times (0 = until cancelled).</summary>
    /// <returns>Frames sent.</returns>
    public static Task<long> RunAsync(
        IReadOnlyList<SequenceStep> steps,
        int repeat,
        Func<CanFrame, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentOutOfRangeException.ThrowIfNegative(repeat);
        if (steps.Count == 0) throw new ArgumentException("The sequence has no steps.", nameof(steps));
        if (repeat == 0 && steps.All(s => s.DelayAfter <= TimeSpan.Zero))
        {
            throw new ArgumentException("A sequence that repeats forever needs at least one delay, or it would flood the bus.", nameof(steps));
        }

        return FrameReplayer.RunAsync(() => Timeline(steps, repeat), send, new ReplayOptions(), cancellationToken);
    }

    /// <summary>The frames of the sequence with timestamps for their send times, starting at zero.</summary>
    public static IEnumerable<CanFrame> Timeline(IReadOnlyList<SequenceStep> steps, int repeat)
    {
        ArgumentNullException.ThrowIfNull(steps);
        long t = 0;
        for (int r = 0; repeat == 0 || r < repeat; r++)
        {
            foreach (SequenceStep step in steps)
            {
                for (int b = 0; b < Math.Max(1, step.Burst); b++)
                {
                    yield return step.Frame with { TimestampNs = t };
                }

                t += step.DelayAfter.Ticks * 100;
            }
        }
    }
}
