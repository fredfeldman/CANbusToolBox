using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using CanToolBox.App.Trace;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Scripting;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Scripts;

/// <summary>One script in the library list.</summary>
public sealed partial class ScriptItem(string name) : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = name;

    /// <summary>"running", "finished", "failed" …; empty when it has not run.</summary>
    [ObservableProperty]
    public partial string StateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    internal ScriptRunner? Runner { get; set; }
}

/// <summary>One line of the script console.</summary>
public sealed record ConsoleLine(string Time, string Script, string Text, ScriptOutputKind Kind)
{
    public bool IsError => Kind == ScriptOutputKind.Error;

    /// <summary>The script line an error points at, if it names one.</summary>
    public int? Line
    {
        get
        {
            Match m = Regex.Match(Text, @"line (\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
    }
}

/// <summary>The Scripts tab: the script library, the editor, running scripts and the console.</summary>
public sealed partial class ScriptsViewModel : ObservableObject, IScriptHost
{
    private const int MaxConsoleLines = 5_000;

    /// <summary>Output lines waiting for the screen; past this, a chatty script's further lines are dropped and counted.</summary>
    public const int MaxPendingLines = 20_000;

    private const int MaxLinesPerTick = 2_000;
    private const string ConsoleName = "console";

    private readonly Func<IBusChannel?> _channel;
    private readonly FrameDispatcher _dispatcher;
    private readonly Action<string> _report;
    private readonly ConcurrentQueue<ScriptOutput> _pending = new();
    private int _pendingCount;
    private int _droppedLines;
    private readonly List<string> _history = [];
    private ScriptLibrary? _library;
    private ScriptRunner? _console;
    private string _savedText = string.Empty;
    private bool _loading;
    private int _historyIndex;

    public ScriptsViewModel(Func<IBusChannel?> channel, DbcSet dbc, FrameDispatcher dispatcher, Action<string> report)
    {
        _channel = channel;
        Dbc = dbc;
        _dispatcher = dispatcher;
        _report = report;
    }

    /// <summary>Raised when the editor should show a line, such as after double-clicking an error.</summary>
    public event EventHandler<int>? GoToLineRequested;

    public IBusChannel? Channel => _channel();

    public DbcSet Dbc { get; }

    public ObservableCollection<ScriptItem> Scripts { get; } = [];

    public RangeObservableCollection<ConsoleLine> ConsoleLines { get; } = [];

    /// <summary>Output lines not yet moved onto the screen.</summary>
    public int PendingLines => Volatile.Read(ref _pendingCount);

    public string LibraryFolder => _library?.Folder ?? string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand), nameof(RunCommand), nameof(StopCommand), nameof(CheckCommand), nameof(RenameCommand))]
    public partial ScriptItem? SelectedScript { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    public partial string EditorText { get; set; } = string.Empty;

    public bool IsDirty => SelectedScript is not null && EditorText != _savedText;

    /// <summary>The name box above the editor; Rename gives the script this name.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    public partial string NameText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConsoleInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RunningText { get; set; } = string.Empty;

    /// <summary>Opens the library folder, adding the examples the first time; then warms up the compiler.</summary>
    public void Initialize(string? folder = null)
    {
        IReadOnlyList<string> names;
        try
        {
            var library = new ScriptLibrary(folder ?? ScriptLibrary.DefaultFolder);
            library.AddExamplesOnce();
            names = library.List();
            _library = library;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Write(new ScriptOutput(string.Empty, ScriptOutputKind.Error, $"Cannot open the script folder: {ex.Message}", DateTime.Now));
            return;
        }

        foreach (string name in names) Scripts.Add(new ScriptItem(name));
        OnPropertyChanged(nameof(LibraryFolder));
        SelectedScript = Scripts.FirstOrDefault();
        _ = ScriptRunner.WarmUpAsync();
    }

    /// <summary>Queues a console line; called from any thread. Past <see cref="MaxPendingLines"/> waiting, lines are dropped and counted.</summary>
    public void Write(ScriptOutput output)
    {
        if (Interlocked.Increment(ref _pendingCount) > MaxPendingLines)
        {
            Interlocked.Decrement(ref _pendingCount);
            Interlocked.Increment(ref _droppedLines);
            return;
        }

        _pending.Enqueue(output);
    }

    /// <summary>Forgets output that has not reached the screen yet, such as after Stop on a script that printed in a loop.</summary>
    private void DropBacklog()
    {
        int dropped = 0;
        while (_pending.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pendingCount);
            dropped++;
        }

        dropped += Interlocked.Exchange(ref _droppedLines, 0);
        if (dropped > 0) Write(new ScriptOutput(string.Empty, ScriptOutputKind.Info, $"… {dropped:N0} lines of output not shown", DateTime.Now));
    }

    /// <summary>Moves console output and script states onto the screen; call from the UI timer.</summary>
    public void Refresh()
    {
        var lines = new List<ConsoleLine>();
        while (lines.Count < MaxLinesPerTick && _pending.TryDequeue(out ScriptOutput? o)) // a chatty script must not freeze the window
        {
            Interlocked.Decrement(ref _pendingCount);
            lines.Add(new ConsoleLine(o.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), o.Script, o.Text, o.Kind));
        }

        int dropped = Interlocked.Exchange(ref _droppedLines, 0);
        if (dropped > 0)
        {
            lines.Add(new ConsoleLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), string.Empty,
                $"… {dropped:N0} lines dropped: output came faster than the console can show it", ScriptOutputKind.Error));
        }

        int added = lines.Count;
        ConsoleLines.AppendTrimmed(lines, MaxConsoleLines, MaxConsoleLines - (MaxConsoleLines / 10));

        foreach (ScriptItem item in Scripts)
        {
            if (item.Runner is not { } runner) continue;
            item.IsRunning = runner.IsRunning;
            item.StateText = runner.State switch
            {
                ScriptRunState.Compiling => "compiling",
                ScriptRunState.Running => runner.DroppedFrames > 0 ? $"running, {runner.DroppedFrames:N0} frames dropped" : "running",
                ScriptRunState.Finished => "finished",
                ScriptRunState.Stopped => "stopped",
                ScriptRunState.Failed => "failed",
                _ => string.Empty,
            };
        }

        int running = Scripts.Count(s => s.IsRunning);
        RunningText = running == 0 ? string.Empty : $"{running} script(s) running";
        StopCommand.NotifyCanExecuteChanged();
        RunCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
        if (added > 0) LinesAdded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised after console lines were added, so the view can scroll to the end.</summary>
    public event EventHandler? LinesAdded;

    partial void OnSelectedScriptChanged(ScriptItem? oldValue, ScriptItem? newValue)
    {
        if (oldValue is not null && _library is not null && EditorText != _savedText) SaveTo(oldValue.Name);
        _loading = true;
        try
        {
            _savedText = newValue is null || _library is null ? string.Empty : SafeLoad(newValue.Name);
            EditorText = _savedText;
            NameText = newValue?.Name ?? string.Empty;
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(IsDirty));
    }

    partial void OnEditorTextChanged(string value)
    {
        if (!_loading) SaveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void New()
    {
        if (_library is null) return;
        string name;
        try
        {
            name = _library.FreeName();
            _library.Save(name, "// Print, Send, OnFrame, OnMessage, Every, After, await Delay, Signal, Message, Stop\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _report($"Cannot create a script: {ex.Message}");
            return;
        }

        var item = new ScriptItem(name);
        Insert(item);
        SelectedScript = item;
    }

    private bool HasSelection() => SelectedScript is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Save()
    {
        if (SelectedScript is { } item) SaveTo(item.Name);
    }

    [RelayCommand(CanExecute = nameof(CanRename))]
    private void Rename()
    {
        if (_library is null || SelectedScript is not { } item) return;
        string newName = NameText.Trim();
        try
        {
            if (_library.Exists(newName)) throw new IOException($"There is already a script called {newName}.");
            SaveTo(item.Name);
            _library.Rename(item.Name, newName);
            item.Name = newName;
            Scripts.Remove(item);
            Insert(item);
            SelectedScript = item;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            _report($"Cannot rename: {ex.Message}");
        }
    }

    private bool CanRename() => SelectedScript is { } s && NameText.Trim().Length > 0 && NameText.Trim() != s.Name;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        if (_library is null || SelectedScript is not { } item) return;
        item.Runner?.Stop();
        try
        {
            // Into the recycle bin rather than gone for good.
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(_library.PathOf(item.Name),
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            _report($"Cannot delete {item.Name}: {ex.Message}");
            return;
        }

        int index = Scripts.IndexOf(item);
        _savedText = EditorText; // nothing to save for a deleted script
        Scripts.Remove(item);
        SelectedScript = Scripts.Count == 0 ? null : Scripts[Math.Min(index, Scripts.Count - 1)];
        _report($"{item.Name} moved to the recycle bin");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CheckAsync()
    {
        if (SelectedScript is not { } item) return;
        string code = EditorText;
        IReadOnlyList<string> errors = await Task.Run(() => ScriptRunner.Check(code, item.Name + ScriptLibrary.Extension));
        if (errors.Count == 0) Write(new ScriptOutput(item.Name, ScriptOutputKind.Info, "No errors", DateTime.Now));
        foreach (string e in errors) Write(new ScriptOutput(item.Name, ScriptOutputKind.Error, e, DateTime.Now));
    }

    private bool CanRun() => SelectedScript is { IsRunning: false };

    // Not an async command: the button must not stay busy for as long as the script's code runs
    // (a script that never awaits would otherwise leave Run disabled until the app restarts).
    [RelayCommand(CanExecute = nameof(CanRun))]
    private void Run()
    {
        if (SelectedScript is not { } item) return;
        SaveTo(item.Name);
        _ = ObserveStartAsync(item, EditorText);
    }

    private async Task ObserveStartAsync(ScriptItem item, string code)
    {
        try
        {
            await StartAsync(item, code);
        }
        catch (Exception ex)
        {
            Write(new ScriptOutput(item.Name + ScriptLibrary.Extension, ScriptOutputKind.Error, $"Could not start: {ex.Message}", DateTime.Now));
        }
    }

    private bool CanStop() => SelectedScript is { IsRunning: true };

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        DropBacklog();
        SelectedScript?.Runner?.Stop();
    }

    private bool AnyRunning() => Scripts.Any(s => s.IsRunning);

    [RelayCommand(CanExecute = nameof(AnyRunning))]
    private void StopAll()
    {
        DropBacklog();
        foreach (ScriptItem s in Scripts) s.Runner?.Stop();
    }

    [RelayCommand]
    private void ClearConsole() => ConsoleLines.Clear();

    [RelayCommand]
    private void ResetConsole()
    {
        DropBacklog();
        if (_console is { } old)
        {
            _dispatcher.RemoveSink(old);
            old.Dispose();
            _console = null;
        }

        Write(new ScriptOutput(ConsoleName, ScriptOutputKind.Info, "Console reset: variables and handlers are gone", DateTime.Now));
    }

    /// <summary>Runs what is typed in the console line, keeping variables between entries.</summary>
    [RelayCommand]
    private async Task EvaluateAsync()
    {
        string code = ConsoleInput.Trim();
        if (code.Length == 0) return;
        ConsoleInput = string.Empty;
        _history.Remove(code);
        _history.Add(code);
        _historyIndex = _history.Count;
        Write(new ScriptOutput(ConsoleName, ScriptOutputKind.Info, "> " + code, DateTime.Now));
        if (_console is null)
        {
            _console = new ScriptRunner(ConsoleName, this, interactive: true);
            _dispatcher.AddSink(_console);
        }

        await _console.EvaluateAsync(code);
    }

    /// <summary>Earlier (-1) or later (+1) console entries, for the arrow keys.</summary>
    public void BrowseHistory(int step)
    {
        if (_history.Count == 0) return;
        _historyIndex = Math.Clamp(_historyIndex + step, 0, _history.Count);
        ConsoleInput = _historyIndex == _history.Count ? string.Empty : _history[_historyIndex];
    }

    public void GoToLine(ConsoleLine line)
    {
        if (line.Line is not int n) return;
        ScriptItem? script = Scripts.FirstOrDefault(s => s.Name == line.Script);
        if (script is not null && script != SelectedScript) SelectedScript = script;
        if (script is not null) GoToLineRequested?.Invoke(this, n);
    }

    /// <summary>Starts a script by name with its saved text; used by tests and automation.</summary>
    public async Task<bool> StartAsync(ScriptItem item, string code)
    {
        if (item.Runner is { IsRunning: true }) return false;
        var runner = new ScriptRunner(item.Name + ScriptLibrary.Extension, this);
        item.Runner?.Dispose();
        item.Runner = runner;
        runner.StateChanged += (_, _) =>
        {
            if (!runner.IsRunning) _dispatcher.RemoveSink(runner);
        };
        _dispatcher.AddSink(runner);
        item.IsRunning = true;
        item.StateText = "compiling";
        RunCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        return await runner.StartAsync(code);
    }

    public void Shutdown()
    {
        if (SelectedScript is { } item && IsDirty) SaveTo(item.Name);
        foreach (ScriptItem s in Scripts)
        {
            if (s.Runner is { } r)
            {
                _dispatcher.RemoveSink(r);
                r.Dispose();
            }
        }

        if (_console is { } c)
        {
            _dispatcher.RemoveSink(c);
            c.Dispose();
        }
    }

    private void SaveTo(string name)
    {
        if (_library is null) return;
        try
        {
            _library.Save(name, EditorText);
            _savedText = EditorText;
            OnPropertyChanged(nameof(IsDirty));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _report($"Cannot save {name}: {ex.Message}");
        }
    }

    private string SafeLoad(string name)
    {
        try
        {
            return _library!.Load(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _report($"Cannot read {name}: {ex.Message}");
            return string.Empty;
        }
    }

    private void Insert(ScriptItem item)
    {
        int at = 0;
        while (at < Scripts.Count && string.Compare(Scripts[at].Name, item.Name, StringComparison.OrdinalIgnoreCase) < 0) at++;
        Scripts.Insert(at, item);
    }
}
