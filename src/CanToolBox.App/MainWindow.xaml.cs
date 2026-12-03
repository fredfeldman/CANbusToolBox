using System.ComponentModel;
using System.Windows;

namespace CanToolBox.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private bool _closingDone;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.RowsAppended += (_, _) =>
        {
            if (_viewModel.AutoScroll && _viewModel.Rows.Count > 0)
            {
                TraceGrid.ScrollIntoView(_viewModel.Rows[^1]);
            }
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingDone) return;

        // Close the adapter cleanly (an SLCAN device gets its close command) before the window goes.
        e.Cancel = true;
        try
        {
            await _viewModel.DisposeAsync();
        }
        finally
        {
            _closingDone = true;
            Close();
        }
    }
}
