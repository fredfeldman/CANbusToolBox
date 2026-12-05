using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CanToolBox.Core;
using CanToolBox.Dbc;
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
    private readonly DbcSet _dbc;
    private PeriodicTransmitter? _periodic;
    private CancellationTokenSource? _sequence;
    private TransmitItem? _watched;
    private DbcMessage? _editMessage;
    private bool _rebuildPosted;

    public TransmitViewModel(Func<IBusChannel?> channel, Action<string> report, DbcSet dbc, string? storePath = null)
    {
        _channel = channel;
        _report = report;
        _dbc = dbc;
        _storePath = storePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "transmit.json");
        Load();
        Items.CollectionChanged += (_, _) => PostSave();
    }

    private bool _savePosted;

    // Rows added, removed or moved: save once the current command is done (adding a schedule inserts many rows).
    private void PostSave()
    {
        if (_savePosted) return;
        if (SynchronizationContext.Current is { } context)
        {
            _savePosted = true;
            context.Post(_ => { _savePosted = false; Save(); }, null);
        }
        else
        {
            Save();
        }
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

    /// <summary>Messages of the loaded DBC files, for "Add from DBC".</summary>
    public ObservableCollection<DbcMessage> DbcMessages { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddFromDbcCommand))]
    public partial DbcMessage? SelectedDbcMessage { get; set; }

    /// <summary>The signals of the selected row's message, when a DBC knows it.</summary>
    public ObservableCollection<SignalEditRow> SignalEdits { get; } = [];

    [ObservableProperty]
    public partial string SignalEditTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasSignalEdits { get; set; }

    /// <summary>Schedule tables of the loaded LDF files, for "Add schedule".</summary>
    public ObservableCollection<LinScheduleTable> LinSchedules { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddScheduleCommand))]
    [NotifyPropertyChangedFor(nameof(HasLinSchedules))]
    public partial LinScheduleTable? SelectedSchedule { get; set; }

    public bool HasLinSchedules => LinSchedules.Count > 0;

    public void OnDbcChanged()
    {
        DbcMessages.Clear();
        foreach (DbcMessage m in _dbc.Messages.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)) DbcMessages.Add(m);
        SelectedDbcMessage = DbcMessages.FirstOrDefault();
        LinSchedules.Clear();
        foreach (LinScheduleTable t in _dbc.Databases.SelectMany(d => d.LinSchedules)) LinSchedules.Add(t);
        SelectedSchedule = LinSchedules.FirstOrDefault();
        OnPropertyChanged(nameof(HasLinSchedules));
        RebuildSignalEdits();
    }

    private bool HasSchedule() => SelectedSchedule is not null;

    /// <summary>Why <paramref name="frame"/> cannot go on <paramref name="channel"/>'s bus, or null when it can.</summary>
    private static string? WrongBus(IBusChannel channel, CanFrame frame) => (frame.IsLin, channel.Device.Capabilities.IsLin) switch
    {
        (true, false) => "A LIN frame; this is a CAN bus.",
        (false, true) => "A CAN frame; this is a LIN bus.",
        _ => null,
    };

    /// <summary>
    /// Adds one row per slot of an LDF schedule table: the whole frame where the master publishes it, a header
    /// where a slave answers, and the slot time as the delay. Run them with "Run sequence", Repeat 0.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSchedule))]
    private void AddSchedule()
    {
        LinScheduleTable table = SelectedSchedule!;
        int at = SelectedItem is null ? Items.Count : Items.IndexOf(SelectedItem) + 1;
        int added = 0;
        var skipped = new List<string>();
        foreach (LinScheduleEntry e in table.Entries)
        {
            if (e.Frame is not { } frame)
            {
                skipped.Add(e.Command);
                continue;
            }

            Items.Insert(at + added, new TransmitItem
            {
                FrameText = CandumpText.Format(frame),
                CycleMs = e.DelayMs,
                Comment = $"{table.Name}: {e.Command}" + (frame.IsRemote ? " (header; a slave answers)" : string.Empty),
            });
            added++;
        }

        if (added > 0) SelectedItem = Items[at];
        SequenceRepeat = 0;
        _report($"Added {added} slots of {table.Name} ({table.CycleMs:0.#} ms a pass); press Run sequence to run it as the LIN master"
            + (skipped.Count > 0 ? $". Left out: {string.Join(", ", skipped)}" : string.Empty));
    }

    private bool HasDbcMessage() => SelectedDbcMessage is not null;

    /// <summary>Adds a row for the chosen DBC message, with its signals at their start values.</summary>
    [RelayCommand(CanExecute = nameof(HasDbcMessage))]
    private void AddFromDbc()
    {
        DbcMessage m = SelectedDbcMessage!;
        var item = new TransmitItem
        {
            FrameText = CandumpText.Format(m.ToFrame(m.Encode())),
            CycleMs = m.CycleTimeMs ?? 100,
            Comment = m.Name,
        };
        Items.Insert(SelectedItem is null ? Items.Count : Items.IndexOf(SelectedItem) + 1, item);
        SelectedItem = item;
    }

    partial void OnSelectedItemChanged(TransmitItem? value)
    {
        if (_watched is not null) _watched.PropertyChanged -= OnWatchedItemChanged;
        _watched = value;
        if (_watched is not null) _watched.PropertyChanged += OnWatchedItemChanged;
        RebuildSignalEdits();
    }

    private void OnWatchedItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TransmitItem.FrameText)) return;
        if (!ShowSignalValues()) PostRebuild();
    }

    /// <summary>Lists the signals present in the selected row's frame.</summary>
    private void RebuildSignalEdits()
    {
        SignalEdits.Clear();
        _editMessage = null;
        if (SelectedItem is { } item && CandumpText.TryParse(item.FrameText, out CanFrame? frame, out _) && _dbc.Find(frame) is { } m)
        {
            _editMessage = m;
            byte[] data = Payload(m, frame);
            foreach (DbcSignal s in m.Signals.Where(s => s.Fits(data.Length) && s.IsActive(data)))
            {
                var row = new SignalEditRow(s, ApplySignal);
                row.Show(data);
                SignalEdits.Add(row);
            }

            SignalEditTitle = $"{m.Name} ({m.IdText})";
        }
        else
        {
            SignalEditTitle = string.Empty;
        }

        HasSignalEdits = SignalEdits.Count > 0;
    }

    /// <summary>Updates the shown values in place. False when the frame now has another message or other signals.</summary>
    private bool ShowSignalValues()
    {
        if (SelectedItem is not { } item || !CandumpText.TryParse(item.FrameText, out CanFrame? frame, out _)) return SignalEdits.Count == 0;
        DbcMessage? m = _dbc.Find(frame);
        if (m != _editMessage) return false;
        if (m is null) return true;
        byte[] data = Payload(m, frame);
        List<DbcSignal> active = m.Signals.Where(s => s.Fits(data.Length) && s.IsActive(data)).ToList();
        if (!active.SequenceEqual(SignalEdits.Select(r => r.Signal))) return false;
        foreach (SignalEditRow row in SignalEdits) row.Show(data);
        return true;
    }

    // The grid may still be committing the edit that changed the frame; rebuild its rows afterwards.
    private void PostRebuild()
    {
        if (_rebuildPosted) return;
        _rebuildPosted = true;
        if (SynchronizationContext.Current is { } context)
        {
            context.Post(_ => { _rebuildPosted = false; RebuildSignalEdits(); }, null);
        }
        else
        {
            _rebuildPosted = false;
            RebuildSignalEdits();
        }
    }

    /// <summary>Sets one signal of the selected row's frame from what was typed: a number or a value-table text.</summary>
    private void ApplySignal(SignalEditRow row, string text)
    {
        if (SelectedItem is not { } item || _editMessage is not { } m || !CandumpText.TryParse(item.FrameText, out CanFrame? frame, out _)) return;
        DbcSignal s = row.Signal;
        if (!TryReadValue(s, text, out double value))
        {
            string choices = s.ValueDescriptions.Count > 0 ? $" or one of: {string.Join(", ", s.ValueDescriptions.Values)}" : string.Empty;
            item.Problem = $"{s.Name}: '{text}' is not a number{choices}";
            row.Show(Payload(m, frame));
            return;
        }

        item.Problem = s.Minimum < s.Maximum && (value < s.Minimum || value > s.Maximum)
            ? string.Create(CultureInfo.InvariantCulture, $"{s.Name}: {value:G} is outside {s.Minimum:G}…{s.Maximum:G}")
            : string.Empty;
        byte[] data = m.Encode(new Dictionary<string, double> { [s.Name] = value }, Payload(m, frame));

        // Keep the row's own ID and format: a J1939 row may use another source address than the DBC.
        CanFrame updated = frame.Format == FrameFormat.Fd
            ? CanFrame.Fd(frame.Id, Core.Dlc.IsValidFdLength(data.Length) ? data : CanFrame.PadFd(data), frame.IsExtended, frame.BitRateSwitch)
            : CanFrame.Classic(frame.Id, data.AsMemory(0, Math.Min(data.Length, CanFrame.MaxClassicLength)), frame.IsExtended);
        item.FrameText = CandumpText.Format(updated);
    }

    private static bool TryReadValue(DbcSignal s, string text, out double value)
    {
        text = text.Trim();
        if (s.Unit.Length > 0 && text.EndsWith(s.Unit, StringComparison.OrdinalIgnoreCase)) text = text[..^s.Unit.Length].Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) return true;
        foreach ((long raw, string description) in s.ValueDescriptions)
        {
            if (string.Equals(description, text, StringComparison.OrdinalIgnoreCase))
            {
                value = s.ToPhysical((ulong)raw & (s.Length >= 64 ? ulong.MaxValue : (1UL << s.Length) - 1));
                return true;
            }
        }

        return false;
    }

    /// <summary>The frame's payload, padded to the message size so every signal can be set.</summary>
    private static byte[] Payload(DbcMessage m, CanFrame frame)
    {
        byte[] data = new byte[Math.Max(frame.Length, Math.Min(m.Size, frame.Format == FrameFormat.Fd ? CanFrame.MaxFdLength : CanFrame.MaxClassicLength))];
        frame.Data.Span.CopyTo(data);
        return data;
    }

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
        IBusChannel? channel = _channel();
        foreach (TransmitItem item in Items.Where(i => i.Enabled))
        {
            if (!item.TryGetFrame(out CanFrame frame)) continue;
            if (channel is not null && WrongBus(channel, frame) is { } wrong)
            {
                item.Problem = wrong;
                continue;
            }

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
        int leftOut = 0;
        foreach (TransmitItem item in Items.Where(i => i.Enabled))
        {
            if (!item.TryGetFrame(out CanFrame frame)) return;
            if (WrongBus(channel, frame) is { } wrong)
            {
                // A list often holds CAN and LIN rows; run the ones this bus can carry.
                item.Problem = wrong;
                leftOut++;
                continue;
            }

            item.Problem = string.Empty;
            steps.Add(new SequenceStep(frame, TimeSpan.FromMilliseconds(Math.Max(0, item.CycleMs)), Math.Max(1, item.Burst)));
        }

        if (steps.Count == 0)
        {
            _report(leftOut > 0 ? "Nothing to send: none of the ticked rows suit this bus." : "Nothing to send: tick at least one row.");
            return;
        }

        using var cts = new CancellationTokenSource();
        _sequence = cts;
        IsSequenceRunning = true;
        string runs = SequenceRepeat == 0 ? "until stopped" : $"{SequenceRepeat} time(s)";
        _report($"Running a sequence of {steps.Count} step(s) {runs}" + (leftOut > 0 ? $"; {leftOut} ticked row(s) left out (wrong kind of bus)" : string.Empty));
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
                List<Stored?>? stored = JsonSerializer.Deserialize<List<Stored?>>(File.ReadAllText(_storePath));
                foreach (Stored? s in stored ?? [])
                {
                    if (s is null) continue;
                    Items.Add(new TransmitItem
                    {
                        Enabled = s.Enabled,
                        FrameText = s.Frame ?? string.Empty,
                        CycleMs = s.CycleMs,
                        Burst = Math.Max(1, s.Burst),
                        Comment = s.Comment ?? string.Empty,
                    });
                }
            }
        }
        catch (JsonException ex)
        {
            string? kept = SafeFile.SetAside(_storePath);
            _report($"Could not read the saved transmit list: {ex.Message}" + (kept is null ? string.Empty : $" (kept as {Path.GetFileName(kept)})"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _report($"Could not read the saved transmit list: {ex.Message}");
        }

        if (Items.Count == 0)
        {
            Items.Add(new TransmitItem { FrameText = "123#DEADBEEF", CycleMs = 100, Comment = "Example: 11-bit ID" });
            Items.Add(new TransmitItem { FrameText = "18FEF100#FFFF00FFFFFFFFFF", CycleMs = 1000, Enabled = false, Comment = "Example: 29-bit ID" });
        }
    }

    /// <summary>Writes the list to its file (also done on shutdown and after rows are added, removed or moved).</summary>
    public void Save()
    {
        try
        {
            var stored = Items.Select(i => new Stored(i.Enabled, i.FrameText, i.CycleMs, i.Burst, i.Comment)).ToList();
            SafeFile.WriteAllText(_storePath, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Losing the list is a nuisance, not a reason to stop the app from closing.
            System.Diagnostics.Debug.WriteLine($"Could not save the transmit list: {ex.Message}");
        }
    }
}

/// <summary>One signal of the selected transmit row, edited as a physical value.</summary>
public sealed partial class SignalEditRow : ObservableObject
{
    private readonly Action<SignalEditRow, string> _apply;
    private bool _showing;

    public SignalEditRow(DbcSignal signal, Action<SignalEditRow, string> apply)
    {
        Signal = signal;
        _apply = apply;
        Range = string.Create(CultureInfo.InvariantCulture, $"{signal.Minimum:G6} … {signal.Maximum:G6}");
        Choices = string.Join(", ", signal.ValueDescriptions.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value}"));
    }

    public DbcSignal Signal { get; }

    public string Name => Signal.Name;

    public string Unit => Signal.Unit;

    public string Range { get; }

    /// <summary>Value-table entries, such as "0 Park, 1 Reverse".</summary>
    public string Choices { get; }

    /// <summary>The physical value; typing a number or a value-table text sets the signal.</summary>
    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Raw { get; set; } = string.Empty;

    public void Show(ReadOnlySpan<byte> data)
    {
        if (!Signal.TryGetRaw(data, out ulong raw)) return;
        _showing = true;
        try
        {
            Value = Signal.FormatValue(Signal.ToPhysical(raw));
            string? description = Signal.Describe(raw);
            Raw = "0x" + raw.ToString("X", CultureInfo.InvariantCulture) + (description is null ? string.Empty : $" ({description})");
        }
        finally
        {
            _showing = false;
        }
    }

    partial void OnValueChanged(string value)
    {
        if (!_showing) _apply(this, value);
    }
}
