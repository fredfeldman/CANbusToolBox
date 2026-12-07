using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Bits;

/// <summary>One payload byte in the sniffer list, highlighted while it changes.</summary>
public sealed partial class ByteCell : ObservableObject
{
    public static readonly Brush Changed = Frozen(Color.FromRgb(0xFF, 0xD2, 0x4D));

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Brush Background { get; set; } = Brushes.Transparent;

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}

/// <summary>One identifier in the sniffer list.</summary>
public sealed partial class SnifferRow(FrameIdKey key) : ObservableObject
{
    public FrameIdKey Key { get; } = key;

    public string Channel { get; } = key.Channel.ToString(CultureInfo.InvariantCulture);

    public string Id { get; } = key.IdText;

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long Frames { get; set; }

    /// <summary>How many bits (not notched) have changed.</summary>
    [ObservableProperty]
    public partial int ChangingBits { get; set; }

    public ObservableCollection<ByteCell> Bytes { get; } = [];
}

/// <summary>
/// The Bits tab: every identifier with its bytes lit up while they change (the sniffer), and for the selected one
/// each bit's value, a heat map of how often it changed, and when it last did. Notch hides what changes on its own.
/// </summary>
public sealed partial class BitsViewModel : ObservableObject
{
    /// <summary>How long a change stays highlighted.</summary>
    private const long RecentNs = 1_000_000_000;

    /// <summary>With <see cref="ChangingOnly"/>, how long an identifier stays listed after its last change.</summary>
    private const long ChangingWindowNs = 10_000_000_000;

    private readonly BitActivity _activity;
    private readonly DbcSet _dbc;
    private readonly Action<string> _status;
    private readonly Action<FrameIdKey, int, int, int> _defineSignal;
    private readonly Dictionary<FrameIdKey, SnifferRow> _rows = [];
    private long _version = -1;
    private long _timeBaseNs;

    /// <param name="defineSignal">Opens the DBC editor with a new signal: identifier, first and last bit, payload length.</param>
    public BitsViewModel(BitActivity activity, DbcSet dbc, Action<string> status, Action<FrameIdKey, int, int, int> defineSignal)
    {
        _activity = activity;
        _dbc = dbc;
        _status = status;
        _defineSignal = defineSignal;
    }

    public ObservableCollection<SnifferRow> Rows { get; } = [];

    /// <summary>The selected identifier's bits.</summary>
    public ObservableCollection<BitCell> Cells { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DefineSignalCommand))]
    public partial SnifferRow? SelectedRow { get; set; }

    /// <summary>List only identifiers with a bit (not notched) that changed in the last 10 s.</summary>
    [ObservableProperty]
    public partial bool ChangingOnly { get; set; }

    /// <summary>What the selected bits hold, such as "start bit 16, length 8: raw 60 (0x3C)".</summary>
    [ObservableProperty]
    public partial string SelectionText { get; set; } = "Click a bit, Shift+click another to select the bits between";

    /// <summary>A summary of the selected identifier.</summary>
    [ObservableProperty]
    public partial string DetailText { get; set; } = string.Empty;

    partial void OnSelectedRowChanged(SnifferRow? value)
    {
        foreach (BitCell c in Cells) c.PropertyChanged -= OnCellChanged;
        Cells.Clear();
        _version = -1;
        Refresh();
    }

    partial void OnChangingOnlyChanged(bool value)
    {
        _version = -1;
        Refresh();
    }

    /// <summary>Selects <paramref name="key"/> in the list, adding it if it is hidden.</summary>
    public void Show(FrameIdKey key)
    {
        if (ChangingOnly) ChangingOnly = false;
        _version = -1;
        Refresh();
        SelectedRow = _rows.GetValueOrDefault(key);
    }

    /// <summary>Called after the DBC files change, to show the new message names.</summary>
    public void OnDbcChanged()
    {
        foreach (SnifferRow row in _rows.Values) row.Name = FindMessage(row.Key)?.Name ?? string.Empty;
        _version = -1;
    }

    public void Clear()
    {
        _rows.Clear();
        Rows.Clear();
        SelectedRow = null;
        _version = -1;
    }

    public void Refresh(long timeBaseNs)
    {
        _timeBaseNs = timeBaseNs;
        Refresh();
    }

    private void Refresh()
    {
        long version = _activity.Version;
        if (version == _version) return;
        _version = version;

        IReadOnlyList<BitSnapshot> all = _activity.Snapshot();
        if (all.Count == 0)
        {
            if (Rows.Count > 0) Clear();
            return;
        }

        // "Now" is the newest frame, so a log read from a file lights up the same way as a live bus.
        long now = all.Max(s => s.LastFrameNs);
        foreach (BitSnapshot s in all)
        {
            bool listed = !ChangingOnly || (s.LastUnnotchedChangeNs is long t && t != 0 && now - t <= ChangingWindowNs);
            _rows.TryGetValue(s.Key, out SnifferRow? row);
            if (!listed)
            {
                if (row is not null && !ReferenceEquals(row, SelectedRow))
                {
                    Rows.Remove(row);
                    _rows.Remove(s.Key);
                }

                if (row is null) continue;
            }

            if (row is null)
            {
                row = new SnifferRow(s.Key) { Name = FindMessage(s.Key)?.Name ?? string.Empty };
                _rows.Add(s.Key, row);
                int at = 0;
                while (at < Rows.Count && FrameIdKey.Compare(Rows[at].Key, s.Key) < 0) at++;
                Rows.Insert(at, row);
            }

            UpdateRow(row, s, now);
            if (ReferenceEquals(row, SelectedRow)) UpdateCells(s, now);
        }
    }

    private static void UpdateRow(SnifferRow row, BitSnapshot s, long now)
    {
        row.Frames = s.Frames;
        int changing = 0;
        for (int i = 0; i < s.Toggles.Length; i++)
        {
            if (s.Toggles[i] > 0 && !s.Notched[i]) changing++;
        }

        row.ChangingBits = changing;
        while (row.Bytes.Count > s.Data.Length) row.Bytes.RemoveAt(row.Bytes.Count - 1);
        while (row.Bytes.Count < s.Data.Length) row.Bytes.Add(new ByteCell());
        for (int i = 0; i < s.Data.Length; i++)
        {
            ByteCell cell = row.Bytes[i];
            cell.Text = s.Data[i].ToString("X2", CultureInfo.InvariantCulture);
            cell.Background = s.ByteChangedSince(i, now - RecentNs) ? ByteCell.Changed : Brushes.Transparent;
        }
    }

    private void UpdateCells(BitSnapshot s, long now)
    {
        if (BitCell.Resize(Cells, s.Data.Length))
        {
            foreach (BitCell c in Cells) c.PropertyChanged += OnCellChanged;
        }

        DbcMessage? message = FindMessage(s.Key);
        Dictionary<int, string> owners = SignalOwners(message);
        long busiest = 0;
        for (int i = 0; i < s.Toggles.Length; i++)
        {
            if (!s.Notched[i]) busiest = Math.Max(busiest, s.Toggles[i]);
        }

        foreach (BitCell c in Cells)
        {
            int b = c.Bit;
            bool one = ((s.Data[b / 8] >> (b % 8)) & 1) != 0;
            long toggles = s.Toggles[b];
            bool notched = s.Notched[b];
            bool recent = !notched && s.LastChangeNs[b] != 0 && now - s.LastChangeNs[b] <= RecentNs;
            c.Text = one ? "1" : "0";
            c.Background = notched ? BitCell.Absent : Heat(toggles, busiest);
            c.Foreground = notched ? BitCell.Muted : BitCell.Ink;
            c.Edge = recent ? BitCell.RecentEdge : BitCell.QuietEdge;
            c.Weight = recent ? FontWeights.Bold : FontWeights.Normal;
            string tip = string.Create(CultureInfo.InvariantCulture, $"{c.Where}\n{toggles:N0} changes");
            if (s.LastChangeNs[b] != 0) tip += string.Create(CultureInfo.InvariantCulture, $", last at {(s.LastChangeNs[b] - _timeBaseNs) / 1e9:0.000} s");
            if (notched) tip += "\nNotched: ignored as noise";
            if (owners.TryGetValue(b, out string? owner)) tip += "\n" + owner;
            c.ToolTip = tip;
        }

        DetailText = string.Create(CultureInfo.InvariantCulture,
            $"{s.Key.IdText} on channel {s.Key.Channel}{(message is null ? string.Empty : " (" + message.Name + ")")}: {s.Frames:N0} frames, {s.Data.Length} bytes");
        UpdateSelectionText();
    }

    private void OnCellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BitCell.IsSelected)) return;
        UpdateSelectionText();
        DefineSignalCommand.NotifyCanExecuteChanged();
    }

    private void UpdateSelectionText()
    {
        if (BitCell.Selection(Cells) is not (int first, int last) || SelectedRow is null)
        {
            SelectionText = "Click a bit, Shift+click another to select the bits between";
            return;
        }

        BitSnapshot? s = _activity.Snapshot(SelectedRow.Key);
        int length = last - first + 1;
        string text = string.Create(CultureInfo.InvariantCulture, $"Start bit {first}, length {length} (Intel)");
        if (s is not null && length <= 64)
        {
            var probe = new DbcSignal { Name = "x", StartBit = first, Length = length };
            if (probe.TryGetRaw(s.Data, out ulong raw)) text += string.Create(CultureInfo.InvariantCulture, $": raw {raw} (0x{raw:X})");
        }

        SelectionText = text;
    }

    private bool CanDefineSignal() => SelectedRow is { Key.Lin: false } && BitCell.Selection(Cells) is not null;

    /// <summary>Opens the DBC editor with a signal over the selected bits.</summary>
    [RelayCommand(CanExecute = nameof(CanDefineSignal))]
    private void DefineSignal()
    {
        if (SelectedRow is not { } row || BitCell.Selection(Cells) is not (int first, int last)) return;
        _defineSignal(row.Key, first, last, Cells.Count / 8);
    }

    /// <summary>Marks every bit that has changed so far as noise.</summary>
    [RelayCommand]
    private void Notch()
    {
        _activity.Notch();
        _status("Notched: bits that changed so far are ignored. Now do the thing you are looking for.");
        Refresh();
    }

    [RelayCommand]
    private void ClearNotch()
    {
        _activity.ClearNotch();
        _status("Every bit shows again");
        Refresh();
    }

    [RelayCommand]
    private void ResetCounts()
    {
        _activity.ResetCounts();
        _status("Change counts reset");
        Refresh();
    }

    private DbcMessage? FindMessage(FrameIdKey key) =>
        key.Lin ? _dbc.Find(CanFrame.Lin(key.Id, ReadOnlyMemory<byte>.Empty)) : _dbc.Find(key.Id, key.Extended);

    /// <summary>For each bit, the DBC signals that cover it: "EngineSpeed (bit 3 of 16)".</summary>
    internal static Dictionary<int, string> SignalOwners(DbcMessage? message)
    {
        var owners = new Dictionary<int, string>();
        if (message is null) return owners;
        foreach (DbcSignal signal in message.Signals)
        {
            IReadOnlyList<int> bits = signal.BitPositions();
            for (int i = 0; i < bits.Count; i++)
            {
                string text = string.Create(CultureInfo.InvariantCulture, $"{signal.Name} (bit {i} of {bits.Count})");
                owners[bits[i]] = owners.TryGetValue(bits[i], out string? before) ? before + ", " + text : text;
            }
        }

        return owners;
    }

    private static Brush Heat(long toggles, long busiest)
    {
        if (toggles <= 0 || busiest <= 0) return BitCell.Plain;
        int level = (int)Math.Round(10 * Math.Log(1 + toggles) / Math.Log(1 + busiest));
        return BitCell.Heat[Math.Clamp(level, 1, 10)];
    }
}
