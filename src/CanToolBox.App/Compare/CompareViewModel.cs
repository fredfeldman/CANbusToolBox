using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CanToolBox.App.Bits;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Compare;

/// <summary>One identifier in the comparison.</summary>
public sealed class CompareRow(IdDifference difference, string name)
{
    public IdDifference Difference { get; } = difference;

    public string Channel { get; } = difference.Key.Channel == 0 ? "*" : difference.Key.Channel.ToString(CultureInfo.InvariantCulture);

    public string Id { get; } = difference.Key.IdText;

    public string Name { get; } = name;

    public long FramesA => Difference.FramesA;

    public long FramesB => Difference.FramesB;

    public string CycleA { get; } = Cycle(difference.CycleA);

    public string CycleB { get; } = Cycle(difference.CycleB);

    public string Result { get; } = difference.Result switch
    {
        IdComparison.OnlyInA => "Only in A",
        IdComparison.OnlyInB => "Only in B",
        IdComparison.BitsDiffer => difference.DifferingBits == 1 ? "1 bit differs" : $"{difference.DifferingBits} bits differ",
        IdComparison.TimingOrLengthDiffers => "Timing or length",
        _ => "Same",
    };

    public string Bits { get; } = difference.Describe();

    private static string Cycle(double? ms) => ms is double v ? v.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;
}

/// <summary>
/// The Compare tab: two recordings, identifier by identifier — which occur in one only, and which bits change in
/// one but not the other or hold different values. Record once without and once with an action to find the bits
/// that carry it.
/// </summary>
public sealed partial class CompareViewModel : ObservableObject
{
    public static readonly Brush OnlyA = Frozen(Color.FromRgb(0x9E, 0xC9, 0xF5));
    public static readonly Brush OnlyB = Frozen(Color.FromRgb(0xA8, 0xE0, 0x9C));
    public static readonly Brush Differs = Frozen(Color.FromRgb(0xF5, 0x9E, 0x9E));
    public static readonly Brush Both = Frozen(Color.FromRgb(0xF7, 0xE7, 0xA6));

    private readonly IFileDialogs _dialogs;
    private readonly DbcSet _dbc;
    private readonly Action<string> _status;
    private readonly Action<FrameIdKey, int, int, int> _defineSignal;
    private List<CompareRow> _all = [];

    public CompareViewModel(IFileDialogs dialogs, DbcSet dbc, Action<string> status, Action<FrameIdKey, int, int, int> defineSignal)
    {
        _dialogs = dialogs;
        _dbc = dbc;
        _status = status;
        _defineSignal = defineSignal;
    }

    public ObservableCollection<CompareRow> Rows { get; } = [];

    public ObservableCollection<BitCell> Cells { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand))]
    public partial string PathA { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand))]
    public partial string PathB { get; set; } = string.Empty;

    /// <summary>Treat the same ID on different channels as one (two recordings made on different adapters).</summary>
    [ObservableProperty]
    public partial bool IgnoreChannel { get; set; }

    /// <summary>Hide identifiers that are the same in both.</summary>
    [ObservableProperty]
    public partial bool DifferencesOnly { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DefineSignalCommand))]
    public partial CompareRow? SelectedRow { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; } = "Pick two logs: A without the action, B with it";

    [ObservableProperty]
    public partial string DetailText { get; set; } = string.Empty;

    partial void OnDifferencesOnlyChanged(bool value) => Show();

    partial void OnSelectedRowChanged(CompareRow? value)
    {
        foreach (BitCell c in Cells) c.PropertyChanged -= OnCellChanged;
        Cells.Clear();
        DetailText = string.Empty;
        if (value is null) return;
        IdDifference d = value.Difference;
        List<BitCell> cells = BitCell.ForBytes(d.Bits.Length / 8);
        foreach (BitCell c in cells)
        {
            c.PropertyChanged += OnCellChanged;
            BitComparison kind = d.Bits[c.Bit];
            int at = c.Bit / 8;
            int a = at < d.ValueA.Length ? (d.ValueA[at] >> (c.Bit % 8)) & 1 : 0;
            int b = at < d.ValueB.Length ? (d.ValueB[at] >> (c.Bit % 8)) & 1 : 0;
            (c.Text, c.Background, string what) = kind switch
            {
                BitComparison.ConstantSame => (a.ToString(CultureInfo.InvariantCulture), BitCell.Plain, $"always {a} in both"),
                BitComparison.ConstantDifferent => ($"{a}/{b}", Differs, $"always {a} in A, always {b} in B"),
                BitComparison.ChangesOnlyInA => ($"~/{b}", OnlyA, $"changes in A, always {b} in B"),
                BitComparison.ChangesOnlyInB => ($"{a}/~", OnlyB, $"always {a} in A, changes in B"),
                BitComparison.ChangesInBoth => ("~", Both, "changes in both"),
                _ => (string.Empty, BitCell.Absent, "not in both payloads"),
            };
            c.ToolTip = $"{c.Where}\n{what}";
        }

        foreach (BitCell c in cells) Cells.Add(c);
        DetailText = string.Create(CultureInfo.InvariantCulture,
            $"{value.Id}{(value.Name.Length > 0 ? " (" + value.Name + ")" : string.Empty)}: A {d.FramesA:N0} frames of {d.LengthA} bytes, B {d.FramesB:N0} frames of {d.LengthB} bytes. {(value.Bits.Length > 0 ? value.Bits : "No bit tells them apart.")}");
    }

    [RelayCommand]
    private void PickA()
    {
        if (_dialogs.PickLogToOpen("Log A: without the action") is { } path) PathA = path;
    }

    [RelayCommand]
    private void PickB()
    {
        if (_dialogs.PickLogToOpen("Log B: with the action") is { } path) PathB = path;
    }

    private bool CanCompare() => !IsBusy && PathA.Length > 0 && PathB.Length > 0;

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private async Task CompareAsync()
    {
        IsBusy = true;
        string a = PathA;
        string b = PathB;
        bool ignoreChannel = IgnoreChannel;
        SummaryText = "Comparing…";
        try
        {
            IReadOnlyList<IdDifference> result = await Task.Run(() =>
            {
                using ILogReader readerA = LogFormats.OpenReader(a);
                using ILogReader readerB = LogFormats.OpenReader(b);
                return LogComparison.Compare(readerA.ReadFrames(), readerB.ReadFrames(), ignoreChannel);
            });
            _all = result.Select(d => new CompareRow(d, NameOf(d.Key))).ToList();
            Show();
            int onlyA = result.Count(d => d.Result == IdComparison.OnlyInA);
            int onlyB = result.Count(d => d.Result == IdComparison.OnlyInB);
            int bits = result.Count(d => d.Result == IdComparison.BitsDiffer);
            int timing = result.Count(d => d.Result == IdComparison.TimingOrLengthDiffers);
            SummaryText = $"{result.Count} IDs: {onlyA} only in A, {onlyB} only in B, {bits} with bits that differ, {timing} with other timing or length";
            _status($"Compared {Path.GetFileName(a)} with {Path.GetFileName(b)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or FormatException)
        {
            SummaryText = $"Cannot compare: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanDefineSignal() => SelectedRow is { Difference.Key.Lin: false } && BitCell.Selection(Cells) is not null;

    [RelayCommand(CanExecute = nameof(CanDefineSignal))]
    private void DefineSignal()
    {
        if (SelectedRow is not { } row || BitCell.Selection(Cells) is not (int first, int last)) return;
        FrameIdKey key = row.Difference.Key;
        if (key.Channel == 0) key = key with { Channel = 1 };
        _defineSignal(key, first, last, Cells.Count / 8);
    }

    /// <summary>Called after the DBC files change: shows the new message names.</summary>
    public void OnDbcChanged()
    {
        if (_all.Count == 0) return;
        _all = _all.Select(r => new CompareRow(r.Difference, NameOf(r.Difference.Key))).ToList();
        Show();
    }

    private void Show()
    {
        FrameIdKey? keep = SelectedRow?.Difference.Key;
        Rows.Clear();
        foreach (CompareRow r in _all.Where(r => !DifferencesOnly || r.Difference.Result != IdComparison.Same)) Rows.Add(r);
        SelectedRow = keep is null ? null : Rows.FirstOrDefault(r => r.Difference.Key == keep);
    }

    private void OnCellChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BitCell.IsSelected)) DefineSignalCommand.NotifyCanExecuteChanged();
    }

    private string NameOf(FrameIdKey key) =>
        (key.Lin ? _dbc.Find(CanFrame.Lin(key.Id, ReadOnlyMemory<byte>.Empty)) : _dbc.Find(key.Id, key.Extended))?.Name ?? string.Empty;

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}
