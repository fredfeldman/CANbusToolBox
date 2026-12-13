using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CanToolBox.App.Bits;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.DbcEditor;

/// <summary>A loaded DBC file the editor can change.</summary>
public sealed class EditableDbc(string path, DbcDatabase database)
{
    public string Path { get; } = path;

    public DbcDatabase Database { get; set; } = database;

    public bool Unsaved { get; set; }

    public override string ToString() => System.IO.Path.GetFileName(Path) + (Unsaved ? " ●" : string.Empty);
}

/// <summary>A message in the editor's list.</summary>
public sealed record MessageItem(DbcMessage Message)
{
    public override string ToString() => $"{Message.IdText}  {Message.Name}";
}

/// <summary>A signal in the editor's list.</summary>
public sealed record SignalItem(DbcSignal Signal)
{
    public string Name => Signal.Name;

    public string Bits => string.Create(CultureInfo.InvariantCulture,
        $"{Signal.StartBit}|{Signal.Length}@{(Signal.ByteOrder == SignalByteOrder.LittleEndian ? "Intel" : "Motorola")}{(Signal.IsSigned ? " signed" : string.Empty)}");

    public string Scale => string.Create(CultureInfo.InvariantCulture, $"×{Signal.Factor:G6} {(Signal.Offset < 0 ? "−" : "+")} {Math.Abs(Signal.Offset):G6}");

    public string Unit => Signal.Unit;

    public string Mux => Signal.IsMultiplexor ? "M" : Signal.MultiplexValue is long v ? "m" + v.ToString(CultureInfo.InvariantCulture) : string.Empty;
}

/// <summary>
/// The DBC tab: add, change and remove messages and signals of a loaded DBC file, see which bits each signal
/// covers over the latest payload, and save. Every change takes effect at once in the trace and Signals tab.
/// </summary>
public sealed partial class DbcEditorViewModel : ObservableObject
{
    public static readonly string[] ByteOrders = ["Intel (little-endian)", "Motorola (big-endian)"];
    public static readonly string[] ValueTypes = ["Integer", "Float (32-bit)", "Float (64-bit)"];
    public static readonly string[] MultiplexRoles = ["Always present", "Multiplexor (M)", "Multiplexed (m)"];

    private readonly Func<IReadOnlyList<KeyValuePair<string, DbcDatabase>>> _files;
    private readonly Action<string, DbcDatabase> _replace;
    private readonly Func<string, Task> _loadNew;
    private readonly Func<uint, bool, byte[]?> _latestData;
    private readonly IFileDialogs _dialogs;
    private readonly Action<string> _status;
    private readonly HashSet<string> _unsaved = new(StringComparer.OrdinalIgnoreCase);
    private bool _refilling;

    /// <param name="files">The loaded DBC files by path.</param>
    /// <param name="replace">Puts an edited database in place of the one loaded from a path.</param>
    /// <param name="loadNew">Loads a file just created.</param>
    /// <param name="latestData">The latest payload seen for an ID (any channel), to show under the layout.</param>
    public DbcEditorViewModel(
        Func<IReadOnlyList<KeyValuePair<string, DbcDatabase>>> files,
        Action<string, DbcDatabase> replace,
        Func<string, Task> loadNew,
        Func<uint, bool, byte[]?> latestData,
        IFileDialogs dialogs,
        Action<string> status)
    {
        _files = files;
        _replace = replace;
        _loadNew = loadNew;
        _latestData = latestData;
        _dialogs = dialogs;
        _status = status;
        foreach (BitCell c in Layout) c.PropertyChanged += OnLayoutCellChanged;
    }

    public ObservableCollection<EditableDbc> Files { get; } = [];

    public ObservableCollection<MessageItem> Messages { get; } = [];

    public ObservableCollection<SignalItem> Signals { get; } = [];

    /// <summary>The selected message's payload, coloured by signal.</summary>
    public ObservableCollection<BitCell> Layout { get; } = [];

    public bool HasUnsavedChanges => _unsaved.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(ApplyMessageCommand), nameof(NewMessageCommand))]
    public partial EditableDbc? SelectedFile { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveMessageCommand), nameof(ApplySignalCommand), nameof(NewSignalCommand))]
    public partial MessageItem? SelectedMessage { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveSignalCommand))]
    public partial SignalItem? SelectedSignal { get; set; }

    // The message form.
    [ObservableProperty]
    public partial string MessageId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool MessageExtended { get; set; }

    [ObservableProperty]
    public partial string MessageName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageSize { get; set; } = "8";

    [ObservableProperty]
    public partial string MessageTransmitter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageCycle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageComment { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageFormTitle { get; set; } = "New message";

    // The signal form.
    [ObservableProperty]
    public partial string SignalName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SignalStart { get; set; } = "0";

    [ObservableProperty]
    public partial string SignalLength { get; set; } = "8";

    [ObservableProperty]
    public partial string SignalByteOrder { get; set; } = ByteOrders[0];

    [ObservableProperty]
    public partial bool SignalSigned { get; set; }

    [ObservableProperty]
    public partial string SignalValueType { get; set; } = ValueTypes[0];

    [ObservableProperty]
    public partial string SignalFactor { get; set; } = "1";

    [ObservableProperty]
    public partial string SignalOffset { get; set; } = "0";

    [ObservableProperty]
    public partial string SignalMinimum { get; set; } = "0";

    [ObservableProperty]
    public partial string SignalMaximum { get; set; } = "255";

    [ObservableProperty]
    public partial string SignalUnit { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SignalMultiplexing { get; set; } = MultiplexRoles[0];

    [ObservableProperty]
    public partial string SignalMultiplexValue { get; set; } = "0";

    /// <summary>Value descriptions as "0=Off; 1=On".</summary>
    [ObservableProperty]
    public partial string SignalValues { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SignalComment { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SignalFormTitle { get; set; } = "New signal";

    /// <summary>The bits the signal form covers, or why it cannot be applied.</summary>
    [ObservableProperty]
    public partial string SignalCheck { get; set; } = string.Empty;

    partial void OnSelectedFileChanged(EditableDbc? value)
    {
        if (_refilling) return;
        FillMessages(null);
        ClearMessageForm();
    }

    partial void OnSelectedMessageChanged(MessageItem? value)
    {
        if (_refilling) return;
        if (value is null)
        {
            ClearMessageForm();
        }
        else
        {
            MessageSpec m = MessageSpec.From(value.Message);
            MessageId = m.Id.ToString(m.IsExtended ? "X8" : "X3", CultureInfo.InvariantCulture);
            MessageExtended = m.IsExtended;
            MessageName = m.Name;
            MessageSize = m.Size.ToString(CultureInfo.InvariantCulture);
            MessageTransmitter = m.Transmitter;
            MessageCycle = m.CycleTimeMs is double c ? c.ToString(CultureInfo.InvariantCulture) : string.Empty;
            MessageComment = m.Comment;
            MessageFormTitle = $"Message {value.Message.Name}";
        }

        FillSignals(null);
        ClearSignalForm();
    }

    partial void OnSelectedSignalChanged(SignalItem? value)
    {
        if (_refilling) return;
        if (value is null)
        {
            ClearSignalForm();
            return;
        }

        SignalSpec s = SignalSpec.From(value.Signal);
        SignalName = s.Name;
        SignalStart = s.StartBit.ToString(CultureInfo.InvariantCulture);
        SignalLength = s.Length.ToString(CultureInfo.InvariantCulture);
        SignalByteOrder = ByteOrders[s.ByteOrder == Dbc.SignalByteOrder.LittleEndian ? 0 : 1];
        SignalSigned = s.IsSigned;
        SignalValueType = ValueTypes[(int)s.ValueType];
        SignalFactor = Text(s.Factor);
        SignalOffset = Text(s.Offset);
        SignalMinimum = Text(s.Minimum);
        SignalMaximum = Text(s.Maximum);
        SignalUnit = s.Unit;
        SignalMultiplexing = MultiplexRoles[(int)s.Multiplexing];
        SignalMultiplexValue = s.MultiplexValue.ToString(CultureInfo.InvariantCulture);
        SignalValues = string.Join("; ", s.ValueDescriptions.OrderBy(kv => kv.Key).Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}={kv.Value}")));
        SignalComment = s.Comment;
        SignalFormTitle = $"Signal {s.Name}";
        UpdateLayout();
    }

    // Any change to the start, length or byte order redraws the preview.
    partial void OnSignalStartChanged(string value) => UpdateLayout();

    partial void OnSignalLengthChanged(string value) => UpdateLayout();

    partial void OnSignalByteOrderChanged(string value) => UpdateLayout();

    partial void OnSignalNameChanged(string value) => UpdateLayout();

    partial void OnSignalValueTypeChanged(string value) => UpdateLayout();

    partial void OnSignalMultiplexingChanged(string value) => UpdateLayout();

    partial void OnMessageSizeChanged(string value) => UpdateLayout();

    /// <summary>Fills the file list again after DBC files were loaded, unloaded or edited, keeping the selection.</summary>
    public void OnDbcChanged()
    {
        string? path = SelectedFile?.Path;
        _refilling = true;
        try
        {
            Files.Clear();
            foreach ((string p, DbcDatabase db) in _files())
            {
                if (!DatabaseFile.IsSavedAsIs(db)) continue; // LDF, ARXML, KCD, SYM: saving would write DBC text over them
                Files.Add(new EditableDbc(p, db) { Unsaved = _unsaved.Contains(p) });
            }

            _unsaved.RemoveWhere(p => !Files.Any(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase)));
            SelectedFile = Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) ?? Files.FirstOrDefault();
        }
        finally
        {
            _refilling = false;
        }

        DbcMessage? keepMessage = SelectedMessage?.Message;
        string? keepSignal = SelectedSignal?.Signal.Name;
        FillMessages(keepMessage);
        if (keepMessage is null || SelectedMessage is null) ClearMessageForm();
        FillSignals(keepSignal);
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        ApplyMessageCommand.NotifyCanExecuteChanged();
        NewMessageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Called by the UI timer: shows the latest payload under the layout.</summary>
    public void Refresh()
    {
        if (SelectedMessage is { } m && _latestData(m.Message.Id, m.Message.IsExtended) is { } data)
        {
            foreach (BitCell c in Layout)
            {
                c.Text = c.Byte < data.Length ? (((data[c.Byte] >> (c.Bit % 8)) & 1) != 0 ? "1" : "0") : string.Empty;
            }
        }
    }

    /// <summary>
    /// Starts a new signal over bits <paramref name="first"/> to <paramref name="last"/> of <paramref name="key"/>: picks the
    /// message (adding it to the selected file when it has none for this ID, or to a new file) and fills in the form.
    /// </summary>
    public async Task<bool> DefineSignalAsync(FrameIdKey key, int first, int last, int payloadLength)
    {
        if (key.Lin)
        {
            _status("LIN frames are described in LDF files, which cannot be edited here.");
            return false;
        }

        if (SelectedFile is null && Files.Count == 0)
        {
            await NewFileAsync();
            if (SelectedFile is null) return false;
        }

        // A file that already has this ID takes the signal: a second message for it elsewhere would never decode,
        // as a frame is decoded with the first file that knows it.
        EditableDbc file = Files.FirstOrDefault(f => f.Database.Find(key.Id, key.Extended) is not null) ?? SelectedFile ?? Files[0];
        SelectedFile = file;
        DbcMessage? message = file.Database.Find(key.Id, key.Extended);
        if (message is null)
        {
            var spec = new MessageSpec(key.Id, key.Extended, UniqueMessageName(file.Database, "MSG_" + key.IdText), Math.Clamp(payloadLength, 0, 64));
            if (!Apply(file, db => DbcEdit.PutMessage(db, null, spec), $"Added message {spec.Name} to {Path.GetFileName(file.Path)}")) return false;
            message = SelectedFile?.Database.Find(key.Id, key.Extended);
        }

        if (message is null) return false;
        SelectedMessage = Messages.FirstOrDefault(m => m.Message.Id == message.Id && m.Message.IsExtended == message.IsExtended);
        SelectedSignal = null;
        SignalSpec s = SignalSpec.ForBits(UniqueSignalName(message, string.Create(CultureInfo.InvariantCulture, $"Signal_{first}")), first, last);
        SignalName = s.Name;
        SignalStart = s.StartBit.ToString(CultureInfo.InvariantCulture);
        SignalLength = s.Length.ToString(CultureInfo.InvariantCulture);
        SignalMaximum = Text(s.Maximum);
        SignalFormTitle = "New signal";
        _status($"Name the new signal in {message.Name} and press Apply");
        return true;
    }

    /// <summary>A file was read from disk again: changes made here are gone.</summary>
    public void OnFileReloaded(string path)
    {
        if (_unsaved.Remove(path)) OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>Saves every changed file; false when one could not be saved.</summary>
    public bool SaveAll()
    {
        bool ok = true;
        foreach (EditableDbc f in Files.Where(f => _unsaved.Contains(f.Path)).ToList()) ok &= Save(f);
        return ok;
    }

    /// <summary>Whether <paramref name="path"/> has changes not saved yet.</summary>
    public bool IsUnsaved(string path) => _unsaved.Contains(path);

    /// <summary>Saves <paramref name="path"/> if it has changes; false when it could not be saved.</summary>
    public bool Save(string path) =>
        Files.FirstOrDefault(f => _unsaved.Contains(f.Path) && string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) is not { } file || Save(file);

    /// <summary>The names of files with changes not saved yet.</summary>
    public IReadOnlyList<string> UnsavedFiles => [.. _unsaved.Select(Path.GetFileName).OfType<string>()];

    [RelayCommand]
    private async Task NewFileAsync()
    {
        string? path = _dialogs.PickDbcToSave("new.dbc");
        if (path is null) return;
        try
        {
            DbcWriter.Save(DbcEdit.Empty(Path.GetFileName(path)), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status($"Cannot create {Path.GetFileName(path)}: {ex.Message}");
            return;
        }

        await _loadNew(path);
        SelectedFile = Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) ?? SelectedFile;
        _status($"Created {Path.GetFileName(path)}: add messages and signals, then Save");
    }

    private bool CanSave() => SelectedFile is not null;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (SelectedFile is { } f) Save(f);
    }

    private bool CanEditFile() => SelectedFile is not null;

    [RelayCommand(CanExecute = nameof(CanEditFile))]
    private void NewMessage()
    {
        SelectedMessage = null;
        ClearMessageForm();
    }

    [RelayCommand(CanExecute = nameof(CanEditFile))]
    private void ApplyMessage()
    {
        if (SelectedFile is not { } file) return;
        if (!TryMessageSpec(out MessageSpec? spec, out string? problem))
        {
            _status(problem!);
            return;
        }

        DbcMessage? existing = SelectedMessage?.Message;
        if (DbcEdit.Check(file.Database, existing, spec!) is { } reason)
        {
            _status(reason);
            return;
        }

        uint id = spec!.Id;
        bool extended = spec.IsExtended;
        if (Apply(file, db => DbcEdit.PutMessage(db, existing, spec), existing is null ? $"Added message {spec.Name}" : $"Changed message {spec.Name}"))
        {
            SelectedMessage = Messages.FirstOrDefault(m => m.Message.Id == id && m.Message.IsExtended == extended);
        }
    }

    private bool CanRemoveMessage() => SelectedMessage is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveMessage))]
    private void RemoveMessage()
    {
        if (SelectedFile is not { } file || SelectedMessage is not { } item) return;
        if (Apply(file, db => DbcEdit.RemoveMessage(db, item.Message), $"Removed message {item.Message.Name}")) SelectedMessage = null;
    }

    private bool CanEditSignals() => SelectedMessage is not null;

    [RelayCommand(CanExecute = nameof(CanEditSignals))]
    private void NewSignal()
    {
        SelectedSignal = null;
        ClearSignalForm();
        if (SelectedMessage is { } m) SignalName = UniqueSignalName(m.Message, "Signal");
    }

    [RelayCommand(CanExecute = nameof(CanEditSignals))]
    private void ApplySignal()
    {
        if (SelectedFile is not { } file || SelectedMessage is not { } item) return;
        if (!TrySignalSpec(out SignalSpec? spec, out string? problem))
        {
            _status(problem!);
            return;
        }

        DbcSignal? existing = SelectedSignal?.Signal;
        if (DbcEdit.Check(item.Message, existing, spec!) is { } reason)
        {
            _status(reason);
            return;
        }

        string name = spec!.Name;
        if (Apply(file, db => DbcEdit.PutSignal(db, item.Message, existing, spec), existing is null ? $"Added signal {item.Message.Name}.{name}" : $"Changed signal {item.Message.Name}.{name}"))
        {
            SelectedSignal = Signals.FirstOrDefault(s => s.Name == name);
        }
    }

    private bool CanRemoveSignal() => SelectedSignal is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveSignal))]
    private void RemoveSignal()
    {
        if (SelectedFile is not { } file || SelectedMessage is not { } m || SelectedSignal is not { } s) return;
        if (Apply(file, db => DbcEdit.RemoveSignal(db, m.Message, s.Signal), $"Removed signal {m.Message.Name}.{s.Name}")) SelectedSignal = null;
    }

    /// <summary>Puts the bits selected in the layout into the signal form (Intel, lowest bit first).</summary>
    [RelayCommand]
    private void UseSelectedBits()
    {
        if (BitCell.Selection(Layout) is not (int first, int last))
        {
            _status("Select bits in the layout first: click one, Shift+click another");
            return;
        }

        SignalByteOrder = ByteOrders[0];
        SignalStart = first.ToString(CultureInfo.InvariantCulture);
        SignalLength = (last - first + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Runs an edit, puts the result in place and remembers the file as changed. False (with the reason shown) when it fails.</summary>
    private bool Apply(EditableDbc file, Func<DbcDatabase, DbcDatabase> edit, string done)
    {
        DbcDatabase result;
        try
        {
            result = edit(file.Database);
        }
        catch (ArgumentException ex)
        {
            _status(ex.Message.Split(" (Parameter")[0]);
            return false;
        }

        _unsaved.Add(file.Path);
        _replace(file.Path, result); // raises the DBC change, which refills the lists through OnDbcChanged
        _status(done + " (not saved yet)");
        return true;
    }

    private bool Save(EditableDbc file)
    {
        string temp = file.Path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, DbcWriter.ToBytes(file.Database));
            File.Move(temp, file.Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
                // Left behind; the original is untouched.
            }

            _status($"Cannot save {Path.GetFileName(file.Path)}: {ex.Message}");
            return false;
        }

        _unsaved.Remove(file.Path);
        file.Unsaved = false;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RefreshFileNames();
        _status($"Saved {file.Path}");
        return true;
    }

    private void RefreshFileNames()
    {
        // The list shows "name ●" for unsaved files: put the items back so it redraws them.
        EditableDbc? selected = SelectedFile;
        _refilling = true;
        try
        {
            var all = Files.ToList();
            Files.Clear();
            foreach (EditableDbc f in all)
            {
                f.Unsaved = _unsaved.Contains(f.Path);
                Files.Add(f);
            }

            SelectedFile = selected;
        }
        finally
        {
            _refilling = false;
        }
    }

    private void FillMessages(DbcMessage? keep)
    {
        _refilling = true;
        try
        {
            Messages.Clear();
            if (SelectedFile is { } f)
            {
                foreach (DbcMessage m in f.Database.Messages.OrderBy(m => m.IsExtended).ThenBy(m => m.Id)) Messages.Add(new MessageItem(m));
            }

            SelectedMessage = keep is null ? null : Messages.FirstOrDefault(m => m.Message.Id == keep.Id && m.Message.IsExtended == keep.IsExtended);
        }
        finally
        {
            _refilling = false;
        }

        if (SelectedMessage is { } item) MessageFormTitle = $"Message {item.Message.Name}";
        RemoveMessageCommand.NotifyCanExecuteChanged();
        ApplySignalCommand.NotifyCanExecuteChanged();
        NewSignalCommand.NotifyCanExecuteChanged();
    }

    private void FillSignals(string? keep)
    {
        _refilling = true;
        try
        {
            Signals.Clear();
            if (SelectedMessage is { } m)
            {
                foreach (DbcSignal s in m.Message.Signals) Signals.Add(new SignalItem(s));
            }

            SelectedSignal = keep is null ? null : Signals.FirstOrDefault(s => s.Name == keep);
        }
        finally
        {
            _refilling = false;
        }

        if (SelectedSignal is { } item) SignalFormTitle = $"Signal {item.Name}";
        RemoveSignalCommand.NotifyCanExecuteChanged();
        UpdateLayout();
    }

    private void ClearMessageForm()
    {
        MessageId = string.Empty;
        MessageExtended = false;
        MessageName = SelectedFile is { } f ? UniqueMessageName(f.Database, "NewMessage") : string.Empty;
        MessageSize = "8";
        MessageTransmitter = string.Empty;
        MessageCycle = string.Empty;
        MessageComment = string.Empty;
        MessageFormTitle = "New message";
    }

    private void ClearSignalForm()
    {
        SignalName = string.Empty;
        SignalStart = "0";
        SignalLength = "8";
        SignalByteOrder = ByteOrders[0];
        SignalSigned = false;
        SignalValueType = ValueTypes[0];
        SignalFactor = "1";
        SignalOffset = "0";
        SignalMinimum = "0";
        SignalMaximum = "255";
        SignalUnit = string.Empty;
        SignalMultiplexing = MultiplexRoles[0];
        SignalMultiplexValue = "0";
        SignalValues = string.Empty;
        SignalComment = string.Empty;
        SignalFormTitle = "New signal";
        UpdateLayout();
    }

    /// <summary>Colours the layout by signal and outlines the bits the signal form covers.</summary>
    private void UpdateLayout()
    {
        if (_refilling) return;
        DbcMessage? message = SelectedMessage?.Message;
        int size = message?.Size ?? 0;
        if (BitCell.Resize(Layout, size))
        {
            foreach (BitCell c in Layout) c.PropertyChanged += OnLayoutCellChanged;
        }

        var owner = new Dictionary<int, (int Index, DbcSignal Signal)>();
        if (message is not null)
        {
            for (int i = 0; i < message.Signals.Count; i++)
            {
                foreach (int b in message.Signals[i].BitPositions()) owner.TryAdd(b, (i, message.Signals[i]));
            }
        }

        Dictionary<int, string> names = BitsViewModel.SignalOwners(message);
        HashSet<int> form = [];
        string check;
        if (message is null)
        {
            check = string.Empty;
        }
        else if (!TrySignalSpec(out SignalSpec? spec, out string? problem))
        {
            check = problem!;
        }
        else
        {
            var probe = new DbcSignal { Name = spec!.Name, StartBit = spec.StartBit, Length = spec.Length, ByteOrder = spec.ByteOrder };
            form = [.. probe.BitPositions()];
            check = DbcEdit.Check(message, SelectedSignal?.Signal, spec) ?? string.Create(CultureInfo.InvariantCulture,
                $"Bits {DescribeBits(probe)} (outlined): press Apply to {(SelectedSignal is null ? "add" : "change")} it");
        }

        SignalCheck = check;
        foreach (BitCell c in Layout)
        {
            bool mine = form.Contains(c.Bit);
            c.Background = owner.TryGetValue(c.Bit, out var o) ? BitCell.SignalColors[o.Index % BitCell.SignalColors.Length] : BitCell.Plain;
            c.Edge = mine ? BitCell.RecentEdge : BitCell.QuietEdge;
            c.Weight = mine ? FontWeights.Bold : FontWeights.Normal;
            c.ToolTip = c.Where + (names.TryGetValue(c.Bit, out string? n) ? "\n" + n : "\nUnused");
        }

        Refresh();
    }

    private void OnLayoutCellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BitCell.IsSelected)) UseSelectedBitsCommand.NotifyCanExecuteChanged();
    }

    private static string DescribeBits(DbcSignal probe)
    {
        IReadOnlyList<int> bits = probe.BitPositions();
        if (bits.Count == 0) return "none";
        return string.Create(CultureInfo.InvariantCulture, $"{bits[^1] / 8}.{bits[^1] % 8} (most significant) to {bits[0] / 8}.{bits[0] % 8}");
    }

    private bool TryMessageSpec(out MessageSpec? spec, out string? problem)
    {
        spec = null;
        string idText = MessageId.Trim();
        if (idText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) idText = idText[2..];
        if (!uint.TryParse(idText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id))
        {
            problem = "The ID is a hex number, such as 1A0 or 18FEF100.";
            return false;
        }

        if (!int.TryParse(MessageSize.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int size))
        {
            problem = "The size is a number of bytes, 0 to 64.";
            return false;
        }

        double? cycle = null;
        if (MessageCycle.Trim().Length > 0)
        {
            if (!double.TryParse(MessageCycle.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double c))
            {
                problem = "The cycle time is a number of milliseconds, or empty.";
                return false;
            }

            cycle = c;
        }

        spec = new MessageSpec(id, MessageExtended || id > 0x7FF, MessageName.Trim(), size)
        {
            Transmitter = MessageTransmitter.Trim(),
            Comment = MessageComment,
            CycleTimeMs = cycle,
        };
        problem = null;
        return true;
    }

    private bool TrySignalSpec(out SignalSpec? spec, out string? problem)
    {
        spec = null;
        if (!int.TryParse(SignalStart.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int start)
            || !int.TryParse(SignalLength.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int length))
        {
            problem = "Start bit and length are whole numbers.";
            return false;
        }

        if (!TryNumber(SignalFactor, out double factor) || !TryNumber(SignalOffset, out double offset)
            || !TryNumber(SignalMinimum, out double min) || !TryNumber(SignalMaximum, out double max))
        {
            problem = "Factor, offset, minimum and maximum are numbers, such as 0.25 or -40.";
            return false;
        }

        if (!long.TryParse(SignalMultiplexValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long muxValue)) muxValue = -1;
        if (!TryValueDescriptions(SignalValues, out Dictionary<long, string> values))
        {
            problem = "Value descriptions are written as 0=Off; 1=On.";
            return false;
        }

        spec = new SignalSpec(SignalName.Trim(), start, length)
        {
            ByteOrder = SignalByteOrder == ByteOrders[1] ? Dbc.SignalByteOrder.BigEndian : Dbc.SignalByteOrder.LittleEndian,
            IsSigned = SignalSigned,
            ValueType = (Dbc.SignalValueType)Math.Max(0, Array.IndexOf(ValueTypes, SignalValueType)),
            Factor = factor,
            Offset = offset,
            Minimum = min,
            Maximum = max,
            Unit = SignalUnit.Trim(),
            Comment = SignalComment,
            ValueDescriptions = values,
            Multiplexing = (MultiplexRole)Math.Max(0, Array.IndexOf(MultiplexRoles, SignalMultiplexing)),
            MultiplexValue = muxValue,
        };
        problem = null;
        return true;
    }

    /// <summary>Reads "0=Off; 1=On" (semicolons or new lines between pairs).</summary>
    public static bool TryValueDescriptions(string text, out Dictionary<long, string> values)
    {
        values = [];
        foreach (string part in text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !long.TryParse(part[..eq].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long raw)) return false;
            values[raw] = part[(eq + 1)..].Trim();
        }

        return true;
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string Text(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string UniqueMessageName(DbcDatabase db, string stem)
    {
        string name = stem;
        for (int n = 2; db.FindByName(name) is not null; n++) name = stem + "_" + n.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    private static string UniqueSignalName(DbcMessage message, string stem)
    {
        string name = stem;
        for (int n = 2; message.FindSignal(name) is not null; n++) name = stem + "_" + n.ToString(CultureInfo.InvariantCulture);
        return name;
    }
}
