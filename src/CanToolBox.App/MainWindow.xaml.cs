using System.ComponentModel;
using System.Windows;
using CanToolBox.Logging;
using Microsoft.Win32;

namespace CanToolBox.App;

public partial class MainWindow : Window, IFileDialogs
{
    private readonly MainViewModel _viewModel;
    private bool _closingDone;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(this);
        DataContext = _viewModel;
        _viewModel.RowsAppended += (_, _) =>
        {
            if (_viewModel.AutoScroll && _viewModel.Rows.Count > 0)
            {
                TraceGrid.ScrollIntoView(_viewModel.Rows[^1]);
            }
        };
        _viewModel.PlotDataChanged += (_, _) =>
        {
            if (PlotTab.IsSelected) Plot.InvalidateVisual();
        };
    }

    public string? PickLogToOpen(string title)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = LogFormats.FileDialogFilter(includeAll: true),
            CheckFileExists = true,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickLogToSave(string title, string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = LogFormats.FileDialogFilter(includeAll: false),
            FileName = suggestedName,
            AddExtension = true,
            OverwritePrompt = true,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickDbcToOpen()
    {
        string samples = System.IO.Path.Combine(AppContext.BaseDirectory, "samples");
        var dialog = new OpenFileDialog
        {
            Title = "Load a DBC file",
            Filter = "DBC files (*.dbc)|*.dbc|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = System.IO.Directory.Exists(samples) ? samples : string.Empty,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingDone) return;

        // Close the adapter cleanly (an SLCAN device gets its close command) and finish any recording first.
        e.Cancel = true;
        try
        {
            await _viewModel.DisposeAsync();
        }
        finally
        {
            _closingDone = true;

            // When nothing was open, the await above finished at once and we are still inside Closing,
            // where WPF refuses Close(). Close once this handler has returned.
            _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
