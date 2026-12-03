using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CanToolBox.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Transmit;

/// <summary>One row of the transmit list.</summary>
public sealed partial class TransmitItem : ObservableObject
{
    [ObservableProperty]
    public partial bool Enabled { get; set; } = true;

    /// <summary>The frame in cansend syntax, such as 123#DEADBEEF.</summary>
    [ObservableProperty]
    public partial string FrameText { get; set; } = "123#00";

    /// <summary>Period when sending cyclically; pause after this row in a sequence. Milliseconds.</summary>
    [ObservableProperty]
    public partial double CycleMs { get; set; } = 100;

    /// <summary>Copies sent back to back each time.</summary>
    [ObservableProperty]
    public partial int Burst { get; set; } = 1;

    [ObservableProperty]
    public partial string Comment { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long Sent { get; set; }

    /// <summary>Parse or send problems, shown next to the row.</summary>
    [ObservableProperty]
    public partial string Problem { get; set; } = string.Empty;

    internal PeriodicJob? Job { get; set; }

    internal long SentBefore { get; set; }

    public bool TryGetFrame(out CanFrame frame)
    {
        if (CandumpText.TryParse(FrameText, out CanFrame? parsed, out string? error))
        {
            frame = parsed;
            return true;
        }

        frame = null!;
        Problem = error ?? "Invalid frame";
        return false;
    }

    partial void OnFrameTextChanged(string value)
    {
        Problem = string.Empty;
        if (Job is { IsRunning: true } job && CandumpText.TryParse(value, out CanFrame? frame, out _)) job.Frame = frame;
    }
}

/// <summary>
/// The transmit list: rows sent once, on their own cycles, or as a sequence in list order with each
/// row's time as the pause after it. The list is kept between sessions.
/// </summary>
public sealed partial class TransmitViewModel : ObservableObject
{
    private readonly Func<IBusChannel?> _channel;
    private readonly Action<string> _report;
    private readonly string _storePath;
    private PeriodicTransmitter? _periodic;
    private CancellationTokenSource? _sequence;

    public TransmitViewModel(Func<IBusChannel?> channel, Action<string> report, string? storePath = null)
    {
        _channel = channel;
        _report = report;
        _storePath = storePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "transmit.json");
        Load();
    }

    public ObservableCollection<TransmitItem> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(SendSelectedCommand), nameof(MoveUpCommand), nameof(MoveDownCommand))]
    public partial TransmitItem? SelectedItem { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendSelectedCommand), nameof(ToggleCyclicCommand), nameof(ToggleSequenceCommand))]
    public partial bool CanSend { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CyclicButtonText))]
    public partial bool IsCyclicRunning { get; set; }

    public string CyclicButtonText => IsCyclicRunning ? "■ Stop cyclic" : "▶ Start cyclic";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SequenceButtonText))]
    public partial bool IsSequenceRunning { get; set; }

    public string SequenceButtonText => IsSequenceRunning ? "■ Stop sequence" : "▶ Run sequence";

    /// <summary>How many times the sequence runs; 0 repeats until stopped.</summary>
    [ObservableProperty]
    public partial int SequenceRepeat { get; set; } = 1;

    /// <summary>Called when a channel opens or closes.</summary>
    public void OnChannelChanged()
    {
        IBusChannel? channel = _channel();
        StopAll();
        _periodic?.Dispose();
        _periodic = channel is null ? null : new PeriodicTransmitter(channel.SendAsync);
        CanSend = channel is not null && !channel.Config.ListenOnly;
    }

    /// <summary>Copies send counts from the running jobs into the rows; call it from the UI timer.</summary>
    public void Refresh()
    {
        foreach (TransmitItem item in Items)
        {
            if (item.Job is not { } job) continue;
            item.Sent = item.SentBefore + job.Sent;
            if (job.Failures > 0 && job.LastError is { } error) item.Problem = $"{job.Failures:N0} failed: {error.Message}";
            if (!job.IsRunning)
            {
                item.SentBefore = item.Sent;
                item.Job = null;
            }
        }

        if (IsCyclicRunning && Items.All(i => i.Job is null)) IsCyclicRunning = false;
    }

    [RelayCommand]
    private void Add()
    {
        var item = new TransmitItem();
        if (SelectedItem is { } template)
        {
            item.FrameText = template.FrameText;
            item.CycleMs = template.CycleMs;
            item.Burst = template.Burst;
        }

        Items.Insert(SelectedItem is null ? Items.Count : Items.IndexOf(SelectedItem) + 1, item);
        SelectedItem = item;
    }

    private bool HasSelection() => SelectedItem is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        TransmitItem item = SelectedItem!;
        if (item.Job is { } job) _periodic?.Stop(job);
        int index = Items.IndexOf(item);
        Items.Remove(item);
        SelectedItem = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MoveDown() => Move(1);

    private void Move(int by)
    {
        TransmitItem item = SelectedItem!;
        int from = Items.IndexOf(item);
        int to = Math.Clamp(from + by, 0, Items.Count - 1);
        if (to != from) Items.Move(from, to);
        SelectedItem = item;
    }

    private bool CanSendSelected() => CanSend && SelectedItem is not null;

    [RelayCommand(CanExecute = nameof(CanSendSelected))]
    private async Task SendSelectedAsync()
    {
        TransmitItem item = SelectedItem!;
        if (_channel() is not { } channel || !item.TryGetFrame(out CanFrame frame)) return;
        try
        {
            for (int i = 0; i < Math.Max(1, item.Burst); i++)
            {
                await channel.SendAsync(frame);
                item.SentBefore++;
                item.Sent = item.SentBefore + (item.Job?.Sent ?? 0);
            }
        }
        catch (Exception ex)
        {
            item.Problem = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private void ToggleCyclic()
    {
        if (IsCyclicRunning)
        {
            StopCyclic();
            return;
        }

        if (_periodic is null) return;
        int started = 0;
        foreach (TransmitItem item in Items.Where(i => i.Enabled))
        {
            if (!item.TryGetFrame(out CanFrame frame)) continue;
            if (item.CycleMs < 0.1)
            {
                item.Problem = "Set a cycle time to send it cyclically.";
                continue;
            }

            item.Problem = string.Empty;
            item.Job = _periodic.Start(frame, TimeSpan.FromMilliseconds(item.CycleMs), Math.Max(1, item.Burst));
            started++;
        }

        IsCyclicRunning = started > 0;
        _report(started > 0 ? $"Sending {started} message(s) cyclically" : "Nothing to send: tick at least one row with a valid frame and a cycle time.");
    }

    // Concurrent so the same button can stop a running sequence.
    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private async Task ToggleSequenceAsync()
    {
        if (_sequence is { } running)
        {
            await running.CancelAsync();
            return;
        }

        if (_channel() is not { } channel) return;
        var steps = new List<SequenceStep>();
        foreach (TransmitItem item in Items.Where(i => i.Enabled))
        {
            if (!item.TryGetFrame(out CanFrame frame)) return;
            steps.Add(new SequenceStep(frame, TimeSpan.FromMilliseconds(Math.Max(0, item.CycleMs)), Math.Max(1, item.Burst)));
        }

        if (steps.Count == 0)
        {
            _report("Nothing to send: tick at least one row.");
            return;
        }

        using var cts = new CancellationTokenSource();
        _sequence = cts;
        IsSequenceRunning = true;
        string runs = SequenceRepeat == 0 ? "until stopped" : $"{SequenceRepeat} time(s)";
        _report($"Running a sequence of {steps.Count} step(s) {runs}");
        try
        {
            long sent = await TransmitSequence.RunAsync(steps, SequenceRepeat, channel.SendAsync, cts.Token);
            _report($"Sequence done: {sent:N0} frames sent");
        }
        catch (OperationCanceledException)
        {
            _report("Sequence stopped");
        }
        catch (Exception ex)
        {
            _report($"Sequence failed: {ex.Message}");
        }
        finally
        {
            _sequence = null;
            IsSequenceRunning = false;
        }
    }

    public void StopAll()
    {
        StopCyclic();
        _sequence?.Cancel();
    }

    private void StopCyclic()
    {
        _periodic?.StopAll();
        Refresh();
        IsCyclicRunning = false;
    }

    public void Shutdown()
    {
        StopAll();
        _periodic?.Dispose();
        _periodic = null;
        Save();
    }

    private sealed record Stored(bool Enabled, string Frame, double CycleMs, int Burst, string Comment);

    private void Load()
    {
        try
        {
            if (File.Exists(_storePath))
            {
                List<Stored>? stored = JsonSerializer.Deserialize<List<Stored>>(File.ReadAllText(_storePath));
                foreach (Stored s in stored ?? [])
                {
                    Items.Add(new TransmitItem { Enabled = s.Enabled, FrameText = s.Frame, CycleMs = s.CycleMs, Burst = Math.Max(1, s.Burst), Comment = s.Comment ?? string.Empty });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _report($"Could not read the saved transmit list: {ex.Message}");
        }

        if (Items.Count == 0)
        {
            Items.Add(new TransmitItem { FrameText = "123#DEADBEEF", CycleMs = 100, Comment = "Example: 11-bit ID" });
            Items.Add(new TransmitItem { FrameText = "18FEF100#FFFF00FFFFFFFFFF", CycleMs = 1000, Enabled = false, Comment = "Example: 29-bit ID" });
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            var stored = Items.Select(i => new Stored(i.Enabled, i.FrameText, i.CycleMs, i.Burst, i.Comment)).ToList();
            File.WriteAllText(_storePath, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the list is a nuisance, not a reason to stop the app from closing.
            System.Diagnostics.Debug.WriteLine($"Could not save the transmit list: {ex.Message}");
        }
    }
}
