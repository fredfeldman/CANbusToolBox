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

    /// <summary>The .diag file with names for DIDs and trouble codes to load at start, or null.</summary>
    public string? DiagnosticFile { get; set; }

    /// <summary>The Recording tab: triggers and file splitting.</summary>
    public RecordingSettings Recording { get; set; } = new();

    /// <summary>The Integration tab: the API server.</summary>
    public IntegrationSettings Integration { get; set; } = new();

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
        settings.Integration ??= new IntegrationSettings();
        settings.Integration.AllowedDevices = settings.Integration.AllowedDevices?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? [];
        if (settings.Integration.Port is < 1 or > 65535) settings.Integration.Port = IntegrationSettings.DefaultPort;
        if (settings.Integration.SocketcandPort is < 1 or > 65535) settings.Integration.SocketcandPort = null;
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

/// <summary>The integration API: off until the user starts it, and then started with the app until they stop it.</summary>
public sealed class IntegrationSettings
{
    public const int DefaultPort = 47800;

    public bool Enabled { get; set; }

    public int Port { get; set; } = DefaultPort;

    /// <summary>Observe, Transmit or Control.</summary>
    public string Permission { get; set; } = "Transmit";

    public bool Mcp { get; set; } = true;

    /// <summary>The socketcand server's port, or null for none.</summary>
    public int? SocketcandPort { get; set; }

    /// <summary>Devices clients may open themselves, besides the ones the user opened.</summary>
    public List<string> AllowedDevices { get; set; } = ["virtual:*"];
}