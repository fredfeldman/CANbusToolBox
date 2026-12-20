using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CanToolBox.App.Scripts;
using CanToolBox.Dbc;
using CanToolBox.Logging;
using Microsoft.Win32;

namespace CanToolBox.App;

public partial class MainWindow : Window, IFileDialogs
{
    private readonly MainViewModel _viewModel;
    private bool _closingDone;
    private bool _closing;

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
        WireScriptEditor(_viewModel.Scripts);
        _viewModel.TabRequested += (_, name) =>
        {
            if (FindName(name) is System.Windows.Controls.TabItem tab) tab.IsSelected = true;
        };
    }

    /// <summary>AvalonEdit's text is not a bindable property, so the editor and the view model are kept in step here.</summary>
    private void WireScriptEditor(ScriptsViewModel scripts)
    {
        ScriptEditor.Text = scripts.EditorText;
        ScriptEditor.TextChanged += (_, _) =>
        {
            if (scripts.EditorText != ScriptEditor.Text) scripts.EditorText = ScriptEditor.Text;
        };
        scripts.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScriptsViewModel.EditorText) && ScriptEditor.Text != scripts.EditorText)
            {
                ScriptEditor.Text = scripts.EditorText;
            }
        };
        scripts.GoToLineRequested += (_, line) =>
        {
            if (line < 1 || line > ScriptEditor.Document.LineCount) return;
            ScriptEditor.TextArea.Caret.Line = line;
            ScriptEditor.TextArea.Caret.Column = 1;
            ScriptEditor.ScrollToLine(line);
            ScriptEditor.Focus();
        };
        scripts.LinesAdded += (_, _) =>
        {
            if (scripts.ConsoleLines.Count > 0) ConsoleList.ScrollIntoView(scripts.ConsoleLines[^1]);
        };
        _viewModel.Diagnostics.LinesAdded += (_, _) =>
        {
            if (_viewModel.Diagnostics.LogLines.Count > 0) DiagLog.ScrollIntoView(_viewModel.Diagnostics.LogLines[^1]);
        };
        _viewModel.CanOpen.LinesAdded += (_, _) =>
        {
            if (_viewModel.CanOpen.LogLines.Count > 0) CanOpenLog.ScrollIntoView(_viewModel.CanOpen.LogLines[^1]);
        };
        ScriptEditor.InputBindings.Add(new KeyBinding(scripts.SaveCommand, Key.S, ModifierKeys.Control));
        ScriptEditor.InputBindings.Add(new KeyBinding(scripts.RunCommand, Key.F5, ModifierKeys.None));
        ScriptEditor.InputBindings.Add(new KeyBinding(scripts.StopCommand, Key.F5, ModifierKeys.Shift));
    }

    private void OnConsoleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        _viewModel.Scripts.BrowseHistory(e.Key == Key.Up ? -1 : 1);
        ConsoleInputBox.CaretIndex = ConsoleInputBox.Text.Length;
        e.Handled = true;
    }

    private void OnConsoleDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ConsoleList.SelectedItem is ConsoleLine line) _viewModel.Scripts.GoToLine(line);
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

    public string? PickFirmwareToOpen()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Pick the firmware to flash",
            Filter = CanToolBox.Diagnostics.FirmwareImage.DialogFilter,
            CheckFileExists = true,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickBinaryToSave(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save the memory read from the ECU",
            Filter = "Binary (*.bin)|*.bin|All files (*.*)|*.*",
            FileName = suggestedName,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickCsvToSave(string title, string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "CSV (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = suggestedName,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public SignalExportTarget? PickSignalExport(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export decoded signals",
            Filter = "CSV, a column per signal (*.csv)|*.csv|CSV, a row per value (*.csv)|*.csv|MF4, a channel group per message (*.mf4)|*.mf4",
            FileName = suggestedName,
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true) return null;
        SignalExportFormat format = dialog.FilterIndex switch
        {
            2 => SignalExportFormat.CsvLong,
            3 => SignalExportFormat.Mf4,
            _ => System.IO.Path.GetExtension(dialog.FileName).Equals(".mf4", StringComparison.OrdinalIgnoreCase) ? SignalExportFormat.Mf4 : SignalExportFormat.CsvWide,
        };
        return new SignalExportTarget(dialog.FileName, format);
    }

    public string? PickEdsToOpen()
    {
        string samples = System.IO.Path.Combine(AppContext.BaseDirectory, "samples");
        var dialog = new OpenFileDialog
        {
            Title = "Load a CANopen EDS file",
            Filter = "CANopen device descriptions (*.eds;*.dcf)|*.eds;*.dcf|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = System.IO.Directory.Exists(samples) ? samples : string.Empty,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickA2lToOpen()
    {
        string samples = System.IO.Path.Combine(AppContext.BaseDirectory, "samples");
        var dialog = new OpenFileDialog
        {
            Title = "Load an A2L file",
            Filter = "ASAM MCD-2 MC (*.a2l)|*.a2l|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = System.IO.Directory.Exists(samples) ? samples : string.Empty,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickDiagnosticsToOpen()
    {
        string samples = System.IO.Path.Combine(AppContext.BaseDirectory, "samples");
        var dialog = new OpenFileDialog
        {
            Title = "Load names for DIDs, trouble codes and routines",
            Filter = CanToolBox.Diagnostics.DiagnosticDatabase.DialogFilter,
            CheckFileExists = true,
            InitialDirectory = System.IO.Directory.Exists(samples) ? samples : string.Empty,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public string? PickDbcToSave(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Create a DBC file",
            Filter = "DBC files (*.dbc)|*.dbc",
            FileName = suggestedName,
            AddExtension = true,
            OverwritePrompt = true,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public bool? AskToSaveDbcChanges(IReadOnlyList<string> files)
    {
        MessageBoxResult answer = MessageBox.Show(
            this,
            $"Save the changes to {string.Join(", ", files)}?",
            "CANbus Tool Box",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        return answer switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };
    }

    public string? PickDbcToOpen()
    {
        string samples = System.IO.Path.Combine(AppContext.BaseDirectory, "samples");
        var dialog = new OpenFileDialog
        {
            Title = "Load a DBC or LDF file",
            Filter = DatabaseFile.DialogFilter,
            CheckFileExists = true,
            InitialDirectory = System.IO.Directory.Exists(samples) ? samples : string.Empty,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Starting up", ex);
            _viewModel.StatusText = $"Problem while starting: {ex.Message}";
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingDone) return;
        if (!_closing && _viewModel.DbcEditor.HasUnsavedChanges)
        {
            bool? save = AskToSaveDbcChanges(_viewModel.DbcEditor.UnsavedFiles);
            if (save is null || (save == true && !_viewModel.DbcEditor.SaveAll()))
            {
                e.Cancel = true;
                return;
            }
        }

        // Close the adapter cleanly (an SLCAN device gets its close command) and finish any recording first.
        e.Cancel = true;
        if (_closing) return; // already shutting down; it closes the window when done
        _closing = true;
        try
        {
            await _viewModel.DisposeAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Shutting down", ex);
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
