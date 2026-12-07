using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CanToolBox.App;

/// <summary>Settings kept between sessions in %APPDATA%\CANbusToolBox\settings.json.</summary>
public sealed class AppSettings
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "settings.json");

    private string _path = DefaultPath;

    /// <summary>DBC files to load at start, in order.</summary>
    public List<string> DbcFiles { get; set; } = [];

    /// <summary>Network bridges the user added, as socketcand:// or cannelloni:// URLs.</summary>
    public List<string> NetworkBridges { get; set; } = [];

    /// <summary>The Recording tab: triggers and file splitting.</summary>
    public RecordingSettings Recording { get; set; } = new();

    /// <summary>Where these settings are kept.</summary>
    [JsonIgnore]
    public string StorePath => _path;

    /// <summary>
    /// Reads the settings, or starts from defaults. A file that cannot be understood is kept as settings.json.bad
    /// rather than overwritten by the next save.
    /// </summary>
    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        AppSettings? settings = null;
        try
        {
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"The settings could not be read: {ex.Message}");
            SafeFile.SetAside(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read the settings: {ex.Message}");
        }

        settings ??= new AppSettings();
        settings._path = path;

        // "DbcFiles": null in the file, or null entries in a list.
        settings.DbcFiles = settings.DbcFiles?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? [];
        settings.Recording ??= new RecordingSettings();
        settings.NetworkBridges = settings.NetworkBridges?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? [];
        return settings;
    }

    public void Save()
    {
        try
        {
            SafeFile.WriteAllText(_path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save the settings: {ex.Message}");
        }
    }
}

/// <summary>What the Recording tab holds, as typed.</summary>
public sealed class RecordingSettings
{
    public bool UseOptions { get; set; }

    public string Filter { get; set; } = string.Empty;

    public string StartTrigger { get; set; } = string.Empty;

    public string StopTrigger { get; set; } = string.Empty;

    public string PreTriggerSeconds { get; set; } = string.Empty;

    public string PostTriggerSeconds { get; set; } = string.Empty;

    public bool Rearm { get; set; }

    public string SplitMegabytes { get; set; } = string.Empty;

    public string SplitMinutes { get; set; } = string.Empty;
}
