using System.Collections.Concurrent;
using System.Diagnostics;
using CanToolBox.Core;

namespace CanToolBox.Scripting;

/// <summary>A timer of a running script. <see cref="Cancel"/> stops it.</summary>
public sealed class ScriptTimer
{
    internal ScriptTimer(double dueSeconds, double periodSeconds, Action action)
    {
        DueSeconds = dueSeconds;
        PeriodSeconds = periodSeconds;
        Action = action;
    }

    internal double DueSeconds { get; set; }

    internal double PeriodSeconds { get; }

    internal Action Action { get; }

    public bool IsCancelled { get; private set; }

    public void Cancel() => IsCancelled = true;
}

/// <summary>
/// The one thread a script runs on. Its body, its frame handlers, its timers and every <c>await</c>
/// continuation run here, one after another, so script code never needs locks.
/// </summary>
internal sealed class ScriptLoop : SynchronizationContext, IDisposable
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly List<ScriptTimer> _timers = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Thread _thread;
    private readonly Action<Exception> _onError;
    private readonly Func<bool> _onIdle;
    private volatile bool _stopping;
    private int _pendingOperations;

    /// <param name="onError">Called on the loop thread when a callback throws.</param>
    /// <param name="onIdle">Called on the loop thread when nothing is queued; return true to end the loop.</param>
    public ScriptLoop(string name, Action<Exception> onError, Func<bool> onIdle)
    {
        _onError = onError;
        _onIdle = onIdle;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Script {name}" };
    }

    /// <summary>Seconds since the loop was made.</summary>
    public double Now => _clock.Elapsed.TotalSeconds;

    public bool IsOnLoopThread => Thread.CurrentThread == _thread;

    /// <summary>Nothing queued, no timers and no async void work outstanding.</summary>
    public bool HasNoWork => _queue.IsEmpty && _timers.Count == 0 && Volatile.Read(ref _pendingOperations) == 0;

    public void Start() => _thread.Start();

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // The loop has ended; nothing runs what is posted any more.
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsOnLoopThread)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        Exception? error = null;
        Post(
            _ =>
            {
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            },
            null);
        done.Wait();
        if (error is not null) throw new InvalidOperationException(error.Message, error);
    }

    public override void OperationStarted() => Interlocked.Increment(ref _pendingOperations);

    public override void OperationCompleted() => Interlocked.Decrement(ref _pendingOperations);

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Adds a timer; call on the loop thread.</summary>
    public ScriptTimer AddTimer(double delaySeconds, double periodSeconds, Action action)
    {
        var timer = new ScriptTimer(Now + delaySeconds, periodSeconds, action);
        _timers.Add(timer);
        return timer;
    }

    public void RequestStop()
    {
        _stopping = true;
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already ended and disposed.
        }
    }

    /// <summary>Waits for the loop thread to end. False when it is still busy, such as a script stuck in a loop.</summary>
    public bool Join(TimeSpan timeout) => !_thread.IsAlive || _thread.Join(timeout);

    /// <summary>Asks the loop to end without waiting for it: a script stuck in a loop must not block the caller (the UI).</summary>
    public void Dispose()
    {
        RequestStop();
        if (Join(TimeSpan.Zero))
        {
            _wake.Dispose();
            return;
        }

        // The event is disposed once the thread has ended; a thread that never ends keeps it.
        _ = Task.Run(() =>
        {
            if (Join(TimeSpan.FromSeconds(30))) _wake.Dispose();
        });
    }

    private void Run()
    {
        SetSynchronizationContext(this);
        using TimerResolution resolution = TimerResolution.Raise();
        while (!_stopping)
        {
            while (!_stopping && _queue.TryDequeue(out (SendOrPostCallback Callback, object? State) item))
            {
                Invoke(() => item.Callback(item.State));
            }

            RunDueTimers();
            if (_stopping) break;
            if (_queue.IsEmpty && _onIdle())
            {
                break;
            }

            double next = double.MaxValue;
            foreach (ScriptTimer t in _timers) next = Math.Min(next, t.DueSeconds);
            if (next == double.MaxValue) _wake.WaitOne(200);
            else TimerResolution.WaitUntil(_clock, next, _wake);
        }
    }

    private void RunDueTimers()
    {
        _timers.RemoveAll(t => t.IsCancelled);
        if (_timers.Count == 0) return;
        double now = Now;

        // A copy: a timer's action may add or cancel timers.
        foreach (ScriptTimer t in _timers.Where(t => t.DueSeconds <= now).ToList())
        {
            if (_stopping) return;
            if (t.IsCancelled) continue;
            if (t.PeriodSeconds > 0)
            {
                t.DueSeconds += t.PeriodSeconds;

                // Fell behind (a slow handler, a busy machine): skip missed cycles rather than send a burst.
                if (t.DueSeconds < now) t.DueSeconds = now + t.PeriodSeconds;
            }
            else
            {
                t.Cancel();
            }

            Invoke(t.Action);
        }

        _timers.RemoveAll(t => t.IsCancelled);
    }

    private void Invoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _onError(ex);
        }
    }
}
