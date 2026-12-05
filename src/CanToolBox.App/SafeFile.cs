using System.IO;

namespace CanToolBox.App;

/// <summary>Writing settings files so a crash or a full disk never leaves half a file behind.</summary>
internal static class SafeFile
{
    /// <summary>Writes to a temporary file in the same folder, then moves it over <paramref name="path"/>.</summary>
    public static void WriteAllText(string path, string text)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) TryDelete(temp);
        }
    }

    /// <summary>
    /// Keeps a file that could not be read as <c>name.bad</c> (replacing an older one), so the defaults
    /// written next do not destroy what the user had. Returns the new name, or null when it could not be moved.
    /// </summary>
    public static string? SetAside(string path)
    {
        string bad = path + ".bad";
        try
        {
            File.Move(path, bad, overwrite: true);
            return bad;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not set {path} aside: {ex.Message}");
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not delete {path}: {ex.Message}");
        }
    }
}
