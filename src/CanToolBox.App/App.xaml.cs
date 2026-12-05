using System.Windows;
using System.Windows.Threading;

namespace CanToolBox.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private bool _errorShown;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            CrashLog.Write(e.IsTerminating ? "Unhandled exception (the app ends)" : "Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>An error on the UI thread nothing caught: log it, say so, and keep running.</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Exception ex = e.Exception;
        CrashLog.Write("Unhandled exception on the UI thread", ex);
        try
        {
            if (MainWindow?.DataContext is MainViewModel vm) vm.StatusText = $"Unexpected error: {ex.Message} (details in {CrashLog.DefaultPath})";
            if (_errorShown) return;
            _errorShown = true;
            string text = $"Something went wrong:\n\n{ex.GetType().Name}: {ex.Message}\n\nThe app keeps running. Details are in {CrashLog.DefaultPath}; further errors only show in the status bar.";
            if (MainWindow is { IsLoaded: true } owner) MessageBox.Show(owner, text, "CANbus Tool Box", MessageBoxButton.OK, MessageBoxImage.Warning);
            else MessageBox.Show(text, "CANbus Tool Box", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception reportError)
        {
            CrashLog.Write("Could not report an error", reportError);
        }
    }
}
