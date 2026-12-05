using System.Globalization;
using System.IO;

namespace CanToolBox.App;

/// <summary>Errors nothing else caught, appended to %LOCALAPPDATA%\CANbusToolBox\crash.log.</summary>
public static class CrashLog
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CANbusToolBox", "crash.log");

    private static readonly Lock Gate = new();

    /// <summary>Appends a time-stamped entry with the whole exception; never throws.</summary>
    public static void Write(string source, Exception? exception, string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            string entry = string.Create(CultureInfo.InvariantCulture,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}  {source}{Environment.NewLine}{exception?.ToString() ?? "(no exception)"}{Environment.NewLine}{Environment.NewLine}");
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, entry);
            }
        }
        catch (Exception ex)
        {
            // Nowhere left to report to.
            System.Diagnostics.Debug.WriteLine($"Could not write the crash log: {ex.Message}");
        }
    }
}
