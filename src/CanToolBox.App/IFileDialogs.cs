namespace CanToolBox.App;

/// <summary>File pickers the view model asks the window for.</summary>
public interface IFileDialogs
{
    /// <returns>The chosen log file, or null when cancelled.</returns>
    string? PickLogToOpen(string title);

    /// <returns>The path to save to, or null when cancelled. The extension picks the format.</returns>
    string? PickLogToSave(string title, string suggestedName);

    /// <returns>The chosen DBC file, or null when cancelled.</returns>
    string? PickDbcToOpen();

    /// <summary>Asks for an EDS or DCF file; null when cancelled.</summary>
    string? PickEdsToOpen();
}
