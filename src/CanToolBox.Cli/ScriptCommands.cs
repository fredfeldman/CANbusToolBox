using System.Diagnostics;
using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;
using CanToolBox.Scripting;

namespace CanToolBox.Cli;

/// <summary>Commands that run a C# script: run, and test (a script of Test blocks, with reports).</summary>
internal static class ScriptCommands
{
    /// <summary>How long a test sequence may take when no --timeout is given.</summary>
    public static readonly TimeSpan DefaultTestTimeout = TimeSpan.FromMinutes(10);

    public static async Task<int> RunAsync(CliContext c)
    {
        ScriptRun run = await RunScriptAsync(c, c.Args.Duration("timeout"));
        return run.Outcome switch
        {
            RunOutcome.Ended or RunOutcome.Interrupted => Cli.Ok,
            _ => Cli.Failed,
        };
    }

    public static async Task<int> TestAsync(CliContext c)
    {
        string? junit = c.Args.Get("junit");
        string? html = c.Args.Get("html");
        foreach (string? target in (string?[])[junit, html])
        {
            string? dir = target is null ? null : Path.GetDirectoryName(Path.GetFullPath(target));
            if (dir is not null && !Directory.Exists(dir)) throw new CliException($"The folder {dir} does not exist.");
        }

        ScriptRun run = await RunScriptAsync(c, c.Args.Duration("timeout") ?? DefaultTestTimeout);
        var report = new TestReport(Path.GetFileName(run.Script), run.Results, run.Started, run.Duration)
        {
            Note = run.Device,
            ScriptError = run.Outcome switch
            {
                RunOutcome.Ended => null,
                RunOutcome.DoesNotCompile => $"The script does not compile: {run.Error}",
                RunOutcome.TimedOut => string.Create(CultureInfo.InvariantCulture, $"Stopped after the time limit of {run.Limit?.TotalSeconds:0.###} s"),
                RunOutcome.Interrupted => "Stopped with Ctrl+C",
                _ => run.Error ?? "The script failed",
            },
        };

        try
        {
            if (junit is not null) report.SaveJUnit(junit);
            if (html is not null) report.SaveHtml(html);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Cannot write the report: {ex.Message}");
        }

        c.Out.WriteLine();
        c.Out.WriteLine($"{(report.AllPassed ? "PASSED" : "FAILED")}: {report.Summary()}{(report.Results.Count == 0 && report.ScriptError is null ? "; the script ran no Test(…)" : string.Empty)}");
        if (report.ScriptError is not null) c.Out.WriteLine(report.ScriptError);
        foreach (string? written in (string?[])[junit, html])
        {
            if (written is not null) c.Out.WriteLine($"Report: {written}");
        }

        return report.AllPassed ? Cli.Ok : Cli.Failed;
    }

    private static async Task<ScriptRun> RunScriptAsync(CliContext c, TimeSpan? limit)
    {
        string path = c.Args.Value(0, "script file");
        c.Args.NoMoreValuesThan(1);
        string code;
        try
        {
            code = await File.ReadAllTextAsync(path, c.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Cannot read {path}: {ex.Message}");
        }

        string? log = c.Args.Get("log");
        if (log is not null) BusCommands.CheckWritable(log);
        if (log is not null && !c.Args.Has("device")) throw new UsageException("--log records the bus: give --device too.");
        DbcSet dbc = c.LoadDbc();
        IBusChannel? channel = c.Args.Has("device") ? await Devices.OpenAsync(c.Args, c.Adapters, c.Token) : null;
        await using var dispatcher = new FrameDispatcher();
        LogRecorder? recorder = null;
        var host = new ConsoleHost(channel, dbc, c.Out, c.Error);
        string name = Path.GetFileName(path);
        using var runner = new ScriptRunner(name, host);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StateChanged += (_, _) =>
        {
            if (runner.State is ScriptRunState.Finished or ScriptRunState.Stopped or ScriptRunState.Failed) ended.TrySetResult();
        };

        DateTimeOffset started = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        RunOutcome outcome;
        try
        {
            if (channel is not null)
            {
                if (log is not null)
                {
                    try
                    {
                        recorder = LogRecorder.Start(log);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new CliException($"Cannot record to {log}: {ex.Message}");
                    }

                    dispatcher.AddSink(recorder);
                }

                dispatcher.AddSink(runner);
                dispatcher.Attach(channel);
                c.Out.WriteLine($"Running {name} on {channel.Device.DisplayName}{(log is null ? string.Empty : $", recording to {log}")}.");
            }

            if (!await runner.StartAsync(code))
            {
                outcome = runner.State == ScriptRunState.Stopped ? RunOutcome.Interrupted : RunOutcome.DoesNotCompile;
            }
            else
            {
                Task limitTask = limit is { } l ? Task.Delay(l, c.Token) : Task.Delay(Timeout.Infinite, c.Token);
                Task first = await Task.WhenAny(ended.Task, limitTask);
                if (first == ended.Task || ended.Task.IsCompleted)
                {
                    outcome = runner.State switch
                    {
                        ScriptRunState.Failed => RunOutcome.Failed,
                        _ => RunOutcome.Ended,
                    };
                }
                else
                {
                    outcome = c.Token.IsCancellationRequested ? RunOutcome.Interrupted : RunOutcome.TimedOut;
                    runner.Stop();
                    if (outcome == RunOutcome.TimedOut) c.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}: stopped after the time limit of {limit?.TotalSeconds:0.###} s."));
                }
            }
        }
        finally
        {
            if (channel is not null)
            {
                await dispatcher.DetachAsync(channel);
                await channel.DisposeAsync();
            }

            if (recorder is not null) await recorder.DisposeAsync();
        }

        return new ScriptRun(path, outcome, runner.TestResults, started, clock.Elapsed, limit, outcome == RunOutcome.DoesNotCompile ? host.FirstError : host.LastError, channel?.Device.DisplayName);
    }

    private enum RunOutcome
    {
        /// <summary>The script came to its end or stopped itself.</summary>
        Ended,
        Failed,
        DoesNotCompile,
        TimedOut,
        Interrupted,
    }

    private sealed record ScriptRun(string Script, RunOutcome Outcome, IReadOnlyList<TestResult> Results, DateTimeOffset Started, TimeSpan Duration, TimeSpan? Limit, string? Error, string? Device);

    /// <summary>Script output on the console: prints as they are, notes after "·", errors on the error stream.</summary>
    private sealed class ConsoleHost(IBusChannel? channel, DbcSet dbc, TextWriter output, TextWriter error) : IScriptHost
    {
        private string? _lastError;
        private string? _firstError;

        public IBusChannel? Channel { get; } = channel;

        public DbcSet Dbc { get; } = dbc;

        /// <summary>The first error written: for a script that does not compile, the first compile error.</summary>
        public string? FirstError => Volatile.Read(ref _firstError);

        /// <summary>The last error written: for a script that failed, why.</summary>
        public string? LastError => Volatile.Read(ref _lastError);

        public void Write(ScriptOutput o)
        {
            ArgumentNullException.ThrowIfNull(o);
            switch (o.Kind)
            {
                case ScriptOutputKind.Error:
                    Interlocked.CompareExchange(ref _firstError, o.Text, null);
                    Volatile.Write(ref _lastError, o.Text);
                    error.WriteLine($"! {o.Text}");
                    break;
                case ScriptOutputKind.Info:
                    output.WriteLine($"· {o.Text}");
                    break;
                default:
                    output.WriteLine(o.Text);
                    break;
            }
        }
    }
}
