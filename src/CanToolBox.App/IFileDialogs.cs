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

    /// <summary>Asks for a firmware file to flash (Intel HEX, S-record or binary); null when cancelled.</summary>
    string? PickFirmwareToOpen();

    /// <summary>Asks where to save binary data read from an ECU; null when cancelled.</summary>
    string? PickBinaryToSave(string suggestedName);

    /// <summary>Asks where to export decoded signals; the file type chosen picks the format. Null when cancelled.</summary>
    SignalExportTarget? PickSignalExport(string suggestedName);
}

/// <summary>Where and how to export decoded signals.</summary>
public sealed record SignalExportTarget(string Path, CanToolBox.Logging.SignalExportFormat Format);
