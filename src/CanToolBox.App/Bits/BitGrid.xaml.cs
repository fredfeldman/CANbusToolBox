using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace CanToolBox.App.Bits;

/// <summary>Shows <see cref="BitCell"/>s as a byte-by-bit grid with byte labels; selecting cells sets their IsSelected.</summary>
public partial class BitGrid : UserControl
{
    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register(
        nameof(Cells), typeof(IEnumerable), typeof(BitGrid), new PropertyMetadata(null, (d, e) => ((BitGrid)d).OnCellsChanged(e.OldValue, e.NewValue)));

    public static readonly DependencyProperty GridNameProperty = DependencyProperty.Register(
        nameof(GridName), typeof(string), typeof(BitGrid), new PropertyMetadata("Bits"));

    public BitGrid()
    {
        InitializeComponent();
    }

    public IEnumerable? Cells
    {
        get => (IEnumerable?)GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    /// <summary>The name screen readers and UI tests find the grid by.</summary>
    public string GridName
    {
        get => (string)GetValue(GridNameProperty);
        set => SetValue(GridNameProperty, value);
    }

    private void OnCellsChanged(object? oldValue, object? newValue)
    {
        if (oldValue is INotifyCollectionChanged o) o.CollectionChanged -= OnCollectionChanged;
        if (newValue is INotifyCollectionChanged n) n.CollectionChanged += OnCollectionChanged;
        UpdateLabels();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateLabels();

    private void UpdateLabels()
    {
        int count = Cells?.Cast<object>().Count() ?? 0;
        Labels.ItemsSource = Enumerable.Range(0, (count + 7) / 8).Select(i => "Byte " + i.ToString(CultureInfo.InvariantCulture)).ToList();
    }
}
