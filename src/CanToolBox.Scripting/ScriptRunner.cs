using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using RoslynScriptState = Microsoft.CodeAnalysis.Scripting.ScriptState<object>;

namespace CanToolBox.Scripting;

public enum ScriptOutputKind
{
    Print,
    Info,
    Error,
    Result,
}

/// <summary>One line for the script console.</summary>
public sealed record ScriptOutput(string Script, ScriptOutputKind Kind, string Text, DateTime Time);

/// <summary>What the app gives a running script.</summary>
public interface IScriptHost
{
    /// <summary>The connected bus, or null.</summary>
    IBusChannel? Channel { get; }

    DbcSet Dbc { get; }

    /// <summary>Called from any thread.</summary>
    void Write(ScriptOutput output);
}

public enum ScriptRunState
{
    NotStarted,
    Compiling,
    Running,
    Finished,
    Stopped,
    Failed,
}

/// <summary>
/// Compiles and runs one C# script. The script's top-level code runs first; it can register frame
/// handlers and timers, or loop with <c>await Delay(...)</c>. The script ends when it calls Stop, when
/// it is stopped, when it throws, or when its code has finished and it has no handlers or timers left.
/// </summary>
public sealed partial class ScriptRunner : IFrameSink, IDisposable
{
    /// <summary>Frames waiting for the script's handlers; past this, frames are dropped and counted.</summary>
    public const int MaxQueuedFrames = 10_000;

    private const int MaxQueuedSends = 10_000;
    private const int MaxReportedSendErrors = 5;

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<DbcMessage, CanFrame> _latest = new();

    // Bulk traffic from Send(); protocol clients (ISO-TP flow control, UDS, OBD) use _urgentSends, which goes first.
    private readonly Channel<(CanFrame Frame, TaskCompletionSource? Done)> _sends =
        Channel.CreateBounded<(CanFrame, TaskCompletionSource?)>(new BoundedChannelOptions(MaxQueuedSends));
    private readonly Channel<(CanFrame Frame, TaskCompletionSource? Done)> _urgentSends =
        Channel.CreateUnbounded<(CanFrame, TaskCompletionSource?)>();
    private readonly bool _interactive;
    private volatile Handler[] _handlers = [];
    private readonly object _handlerLock = new();
    private readonly List<TestResult> _tests = [];
    private volatile IFrameSink[] _sinks = [];
    private readonly List<IDisposable> _owned = [];
    private readonly HashSet<TaskCompletionSource> _waiting = [];
    private volatile ScriptRunState _state;
    private RoslynScriptState? _replState;
    private ScriptAssemblyContext? _assemblies;
    private bool _clientsClosed;
    private bool _bodyDone;
    private bool _started;
    private int _queuedFrames;
    private long _droppedFrames;
    private int _sendErrors;
    private bool _warnedNotConnected;
    private bool _warnedSendQueueFull;

    /// <param name="interactive">A console session: <see cref="EvaluateAsync"/> runs one piece of code after another, and it never ends on its own.</param>
    public ScriptRunner(string name, IScriptHost host, bool interactive = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        Name = name;
        Host = host;
        _interactive = interactive;
        Loop = new ScriptLoop(name, OnLoopError, OnLoopIdle);
        Api = new ScriptApi(this);
    }

    public event EventHandler? StateChanged;

    public string Name { get; }

    public IScriptHost Host { get; }

    public ScriptRunState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsRunning => _state is ScriptRunState.Compiling or ScriptRunState.Running;

    /// <summary>Frames the script's handlers could not keep up with.</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    internal ScriptLoop Loop { get; }

    /// <summary>The script's code was loaded into its own collectible context (unloaded on Dispose).</summary>
    internal bool IsCollectible => _assemblies is not null;

    internal ScriptApi Api { get; }

    internal CancellationToken Stopping => _cts.Token;

    /// <summary>Compiles once in the background, so the first real script starts quickly.</summary>
    public static Task WarmUpAsync() => Task.Run(() => CSharpScript.Create("1 + 1", Options("warm-up"), typeof(ScriptApi)).Compile());

    /// <summary>Compile errors, as "line 3, column 5: CS0103: …"; empty when the script compiles.</summary>
    public static IReadOnlyList<string> Check(string code, string name)
    {
        Script<object> script = CSharpScript.Create(code, Options(name), typeof(ScriptApi));
        return Errors(script.Compile());
    }

    /// <summary>
    /// Compiles and starts the script. Returns once its top-level code has run up to its first <c>await</c>
    /// (so its handlers are in place), or false, with the errors written to the console, when it does not compile.
    /// </summary>
    public async Task<bool> StartAsync(string code)
    {
        if (_started) throw new InvalidOperationException("A script runner runs one script once.");
        _started = true;
        State = ScriptRunState.Compiling;
        Script<object> script;
        ImmutableArray<Diagnostic> diagnostics;
        ScriptAssemblyContext? assemblies = null;
        try
        {
            (script, diagnostics, assemblies) = await Task.Run(() =>
            {
                Script<object> s = CSharpScript.Create(code, Options(Name), typeof(ScriptApi));
                ImmutableArray<Diagnostic> d = s.Compile(_cts.Token);
                return (s, d, Errors(d).Count == 0 ? ScriptAssemblyContext.TryLoad(s, Name, _cts.Token) : null);
            });
        }
        catch (OperationCanceledException)
        {
            assemblies?.Unload();
            State = ScriptRunState.Stopped;
            return false;
        }

        IReadOnlyList<string> errors = Errors(diagnostics);
        if (errors.Count > 0 || _cts.IsCancellationRequested)
        {
            assemblies?.Unload();
            foreach (string e in errors) Write(ScriptOutputKind.Error, e);
            State = _cts.IsCancellationRequested ? ScriptRunState.Stopped : ScriptRunState.Failed;
            return false;
        }

        // Loaded into a collectible context, the script's code is unloaded once the runner is disposed;
        // Roslyn's own loader (the fallback) keeps every compiled script until the app closes.
        _assemblies = assemblies;
        Func<Task<object>> start;
        if (assemblies is not null)
        {
            start = () => assemblies.Run(Api);
        }
        else
        {
            ScriptRunner<object> run = script.CreateDelegate(_cts.Token);
            start = () => run(Api, _cts.Token);
        }

        // Completed once the code reaches its first await, or when the script ends or is stopped before that
        // (a script that never awaits must not leave the caller waiting).
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiting) _waiting.Add(begun);
        StartLoop();
        Write(ScriptOutputKind.Info, "Started");
        Loop.Post(
            async _ =>
            {
                try
                {
                    Task<object> body = start();
                    begun.TrySetResult();
                    await body;
                    _bodyDone = true;
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    OnLoopError(ex);
                }
                finally
                {
                    begun.TrySetResult();
                }
            },
            null);
        if (!IsRunning) begun.TrySetResult(); // stopped while starting
        await begun.Task;
        lock (_waiting) _waiting.Remove(begun);
        return true;
    }

    /// <summary>Runs code in the console session, keeping variables from earlier entries, and writes the result.</summary>
    public Task EvaluateAsync(string code)
    {
        if (!_interactive) throw new InvalidOperationException("Only a console session evaluates code.");
        if (!_started)
        {
            _started = true;
            StartLoop();
        }

        // Also completed when the session is reset, so code that never returns does not keep the caller waiting.
        if (!IsRunning) return Task.CompletedTask; // reset
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiting) _waiting.Add(done);
        _ = done.Task.ContinueWith(_ => { lock (_waiting) _waiting.Remove(done); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Loop.Post(
            async _ =>
            {
                try
                {
                    _replState = _replState is null
                        ? await CSharpScript.RunAsync(code, Options(Name), Api, typeof(ScriptApi), _cts.Token)
                        : await _replState.ContinueWithAsync(code, Options(Name), _cts.Token);
                    if (_replState.ReturnValue is { } value) Write(ScriptOutputKind.Result, Format(value));
                }
                catch (CompilationErrorException ex)
                {
                    foreach (string e in Errors(ex.Diagnostics)) Write(ScriptOutputKind.Error, e);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Write(ScriptOutputKind.Error, Describe(ex));
                }
                finally
                {
                    done.TrySetResult();
                }
            },
            null);
        return done.Task;
    }

    /// <summary>Stops the script; frames it queued but that were not sent yet are dropped.</summary>
    public void Stop() => End(ScriptRunState.Stopped, "Stopped", flushSends: false);

    public void Dispose()
    {
        End(ScriptRunState.Stopped, null, flushSends: false);
        _cts.Cancel();
        Loop.Dispose();
        _assemblies?.Unload();
        _assemblies = null;
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!IsRunning) return;
        // ISO-TP and OBD clients (they keep their own threads) hear only the bus they send on.
        if (Host.Channel?.FrameChannel() is not int only || frame.Channel == only)
        {
            foreach (IFrameSink sink in _sinks) sink.OnFrame(frame);
        }
        if (Host.Dbc.Find(frame) is { } message) _latest[message] = frame;
        if (_handlers.Length == 0 || frame.Direction != FrameDirection.Rx) return;
        if (Interlocked.Increment(ref _queuedFrames) > MaxQueuedFrames)
        {
            Interlocked.Decrement(ref _queuedFrames);
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        Loop.Post(
            _ =>
            {
                Interlocked.Decrement(ref _queuedFrames);
                Dispatch(frame);
            },
            null);
    }

    /// <summary>The script's own Stop(): what it queued still goes out.</summary>
    internal void StopFromScript() => End(ScriptRunState.Stopped, "Stopped by the script", flushSends: true);

    internal void Write(ScriptOutputKind kind, string text) => Host.Write(new ScriptOutput(Name, kind, text, DateTime.Now));

    internal Handler AddHandler(uint? id, DbcMessage? message, Action<CanFrame> action)
    {
        var handler = new Handler(id, message, action);
        lock (_handlerLock) _handlers = [.. _handlers, handler];
        return handler;
    }

    /// <summary>Takes back a handler, such as the one a WaitForFrame set up once its frame came.</summary>
    internal void RemoveHandler(Handler handler)
    {
        lock (_handlerLock) _handlers = [.. _handlers.Where(h => !ReferenceEquals(h, handler))];
    }

    /// <summary>The tests the script ran so far, in order.</summary>
    public IReadOnlyList<TestResult> TestResults
    {
        get
        {
            lock (_tests) return [.. _tests];
        }
    }

    internal void AddTestResult(TestResult result)
    {
        lock (_tests) _tests.Add(result);
    }

    internal void Enqueue(CanFrame frame)
    {
        if (_sends.Writer.TryWrite((frame, null))) return;
        if (!_warnedSendQueueFull)
        {
            _warnedSendQueueFull = true;
            Write(ScriptOutputKind.Error, $"More than {MaxQueuedSends:N0} frames are waiting to be sent; further frames are dropped.");
        }
    }

    /// <summary>A protocol client the script opened: it gets every frame and is disposed when the script ends.</summary>
    /// <remarks>Throws, after disposing <paramref name="client"/>, when the script has already ended.</remarks>
    internal T Attach<T>(T client)
        where T : IFrameSink, IDisposable
    {
        lock (_owned)
        {
            if (!_clientsClosed && IsRunning)
            {
                _owned.Add(client);
                _sinks = [.. _sinks, client];
                return client;
            }
        }

        client.Dispose();
        throw new InvalidOperationException("The script has ended; it cannot open a connection any more.");
    }

    /// <summary>Something the script opened that takes no frames (a DoIP connection): disposed when the script ends.</summary>
    /// <remarks>Throws, after disposing <paramref name="owned"/>, when the script has already ended.</remarks>
    internal T Own<T>(T owned)
        where T : IDisposable
    {
        lock (_owned)
        {
            if (!_clientsClosed && IsRunning)
            {
                _owned.Add(owned);
                return owned;
            }
        }

        owned.Dispose();
        throw new InvalidOperationException("The script has ended; it cannot open a connection any more.");
    }

    /// <summary>
    /// Sends for protocol clients, finishing once the adapter took the frame. These go ahead of frames queued
    /// with Send(), so ISO-TP flow control and UDS requests are not held up behind bulk traffic.
    /// </summary>
    internal ValueTask SendForClientAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_urgentSends.Writer.TryWrite((frame, done))) done.TrySetException(new InvalidOperationException("The script has ended."));
        return new ValueTask(done.Task);
    }

    internal Task SendNowAsync(CanFrame frame)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_sends.Writer.TryWrite((frame, done))) done.TrySetException(new InvalidOperationException("The send queue is full."));
        return done.Task;
    }

    internal double? LatestSignal(string name)
    {
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        string? messageName = dot > 0 ? name[..dot] : null;
        string signalName = dot > 0 ? name[(dot + 1)..] : name;
        foreach ((DbcMessage m, CanFrame f) in _latest)
        {
            if (messageName is not null && m.Name != messageName) continue;
            if (m.FindSignal(signalName) is { } s && s.TryGetRaw(f.Data.Span, out ulong raw) && s.IsActive(f.Data.Span))
            {
                return s.ToPhysical(raw);
            }
        }

        return null;
    }

    private static ScriptOptions Options(string name) =>
        ScriptOptions.Default
            .AddReferences(typeof(Enumerable).Assembly, typeof(List<>).Assembly, typeof(CanFrame).Assembly, typeof(DbcMessage).Assembly, typeof(UdsClient).Assembly, typeof(ScriptApi).Assembly)
            .AddImports("System", "System.Linq", "System.Collections.Generic", "System.Threading", "System.Threading.Tasks", "System.Text",
                "System.Buffers.Binary", "CanToolBox.Core", "CanToolBox.Dbc", "CanToolBox.Diagnostics", "CanToolBox.Scripting")
            .WithLanguageVersion(LanguageVersion.Latest)
            .WithFilePath(name)
            .WithFileEncoding(Encoding.UTF8)
            .WithEmitDebugInformation(true);

    private static IReadOnlyList<string> Errors(ImmutableArray<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d =>
        {
            FileLinePositionSpan span = d.Location.GetLineSpan();
            return $"line {span.StartLinePosition.Line + 1}, column {span.StartLinePosition.Character + 1}: {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
        }).ToList();

    private static string Format(object value) => value switch
    {
        string s => $"\"{s}\"",
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Take(50)) + "]",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private void StartLoop()
    {
        _ = Task.Run(SendLoopAsync);
        if (_state is ScriptRunState.NotStarted or ScriptRunState.Compiling) State = ScriptRunState.Running; // not when stopped meanwhile
        Loop.Start();
    }

    private void Dispatch(CanFrame frame)
    {
        DbcMessage? message = null;
        bool looked = false;
        foreach (Handler h in _handlers)
        {
            if (!IsRunning) return;
            if (h.Message is not null)
            {
                if (!looked)
                {
                    message = Host.Dbc.Find(frame);
                    looked = true;
                }

                if (h.Message != message) continue;
            }
            else if (h.Id is uint id && (frame.IsError || frame.Id != id))
            {
                continue;
            }

            h.Action(frame);
        }
    }

    private async Task SendLoopAsync()
    {
        ChannelReader<(CanFrame, TaskCompletionSource?)> urgent = _urgentSends.Reader;
        ChannelReader<(CanFrame, TaskCompletionSource?)> bulk = _sends.Reader;

        // One outstanding wait per queue, kept across turns, so waits on a quiet queue do not pile up.
        Task<bool>? urgentWait = null;
        Task<bool>? bulkWait = null;
        bool urgentOpen = true;
        bool bulkOpen = true;
        while (true)
        {
            if (urgent.TryRead(out (CanFrame, TaskCompletionSource?) item) || bulk.TryRead(out item))
            {
                await SendOneAsync(item.Item1, item.Item2).ConfigureAwait(false);
                continue;
            }

            if (!urgentOpen && !bulkOpen) return;
            if (urgentOpen) urgentWait ??= urgent.WaitToReadAsync().AsTask();
            if (bulkOpen) bulkWait ??= bulk.WaitToReadAsync().AsTask();
            await Task.WhenAny(new[] { urgentWait, bulkWait }.OfType<Task<bool>>()).ConfigureAwait(false);
            if (urgentWait is { IsCompleted: true })
            {
                urgentOpen = urgentWait.Result;
                urgentWait = null;
            }

            if (bulkWait is { IsCompleted: true })
            {
                bulkOpen = bulkWait.Result;
                bulkWait = null;
            }
        }
    }

    private async Task SendOneAsync(CanFrame frame, TaskCompletionSource? done)
    {
        if (_cts.IsCancellationRequested)
        {
            done?.TrySetCanceled();
            return;
        }

        if (Host.Channel is not { } channel)
        {
            if (!_warnedNotConnected)
            {
                _warnedNotConnected = true;
                Write(ScriptOutputKind.Error, "Not connected: frames are dropped until a bus is connected.");
            }

            done?.TrySetException(new InvalidOperationException("Not connected."));
            return;
        }

        try
        {
            await channel.SendAsync(frame, _cts.Token).ConfigureAwait(false);
            _warnedNotConnected = false;
            done?.TrySetResult();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            done?.TrySetCanceled();
        }
        catch (Exception ex)
        {
            if (++_sendErrors <= MaxReportedSendErrors)
            {
                Write(ScriptOutputKind.Error, $"Send failed: {ex.Message}" + (_sendErrors == MaxReportedSendErrors ? " (further send errors are not shown)" : string.Empty));
            }

            done?.TrySetException(ex);
        }
    }

    private void DisposeClients()
    {
        IDisposable[] owned;
        lock (_owned)
        {
            // Under the lock, so a client the script opens at this moment is either in the list or refused.
            _clientsClosed = true;
            _sinks = [];
            owned = [.. _owned];
            _owned.Clear();
        }

        foreach (IDisposable d in owned)
        {
            try
            {
                d.Dispose();
            }
            catch (Exception ex)
            {
                Write(ScriptOutputKind.Error, $"Closing {d.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void OnLoopError(Exception ex)
    {
        if (_interactive)
        {
            Write(ScriptOutputKind.Error, Describe(ex));
            return;
        }

        End(ScriptRunState.Failed, Describe(ex), flushSends: false);
    }

    private bool OnLoopIdle()
    {
        if (_interactive || !_bodyDone || _handlers.Length > 0 || !Loop.HasNoWork || !IsRunning) return false;
        End(ScriptRunState.Finished, "Finished", flushSends: true);
        return true;
    }

    private void End(ScriptRunState state, string? message, bool flushSends)
    {
        if (!IsRunning) return;

        // The message goes out before the state changes: whoever waits for IsRunning to turn false then reads it.
        if (message is not null) Write(state == ScriptRunState.Failed ? ScriptOutputKind.Error : ScriptOutputKind.Info, message);
        State = state;

        // A script that finished or stopped itself still gets the frames it queued; one stopped from outside or failed does not.
        if (!flushSends) _cts.Cancel();
        _sends.Writer.TryComplete();
        _urgentSends.Writer.TryComplete();
        Loop.RequestStop();
        DisposeClients();

        // Whoever waits for the script to start or for console code to finish stops waiting now, even when
        // the script's thread is stuck in a loop that never awaits.
        TaskCompletionSource[] waiting;
        lock (_waiting) waiting = [.. _waiting];
        foreach (TaskCompletionSource w in waiting) w.TrySetResult();

        if (!Loop.IsOnLoopThread)
        {
            _ = Task.Run(() =>
            {
                if (!Loop.Join(TimeSpan.FromSeconds(1)))
                {
                    Write(ScriptOutputKind.Error, "The script's thread is still busy and does not return (a loop without await?). It keeps running until it returns or the app closes.");
                }
            });
        }
    }

    /// <summary>The exception and, when the stack shows it, the script line it came from.</summary>
    private string Describe(Exception ex)
    {
        Exception e = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
        Match where = Regex.Match(e.StackTrace ?? string.Empty, Regex.Escape(Name) + @":line (\d+)");
        return $"{e.GetType().Name}: {e.Message}" + (where.Success ? $" (line {where.Groups[1].Value})" : string.Empty);
    }

    internal sealed record Handler(uint? Id, DbcMessage? Message, Action<CanFrame> Action);
}
