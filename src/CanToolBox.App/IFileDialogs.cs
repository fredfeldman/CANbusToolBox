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

    /// <summary>Asks for an ASAM A2L file; null when cancelled.</summary>
    string? PickA2lToOpen();

    /// <summary>Asks for a file with names for diagnostic data (.diag); null when cancelled.</summary>
    string? PickDiagnosticsToOpen();

    /// <summary>Asks for a firmware file to flash (Intel HEX, S-record or binary); null when cancelled.</summary>
    string? PickFirmwareToOpen();

    /// <summary>Asks where to save binary data read from an ECU; null when cancelled.</summary>
    string? PickBinaryToSave(string suggestedName);

    /// <summary>Asks where to save a CSV file; null when cancelled.</summary>
    string? PickCsvToSave(string title, string suggestedName);

    /// <summary>Asks where to export decoded signals; the file type chosen picks the format. Null when cancelled.</summary>
    SignalExportTarget? PickSignalExport(string suggestedName);

    /// <summary>Asks where to create a new DBC file; null when cancelled.</summary>
    string? PickDbcToSave(string suggestedName);

    /// <summary>Asks whether to save changed DBC files before closing: true to save, false to drop the changes, null to stay open.</summary>
    bool? AskToSaveDbcChanges(IReadOnlyList<string> files);
}

/// <summary>Where and how to export decoded signals.</summary>
public sealed record SignalExportTarget(string Path, CanToolBox.Logging.SignalExportFormat Format);
