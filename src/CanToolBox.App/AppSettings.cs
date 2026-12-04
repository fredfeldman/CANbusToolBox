using System.IO;
using System.Text.Json;

namespace CanToolBox.App;

/// <summary>Settings kept between sessions in %APPDATA%\CANbusToolBox\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly string StorePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "settings.json");

    /// <summary>DBC files to load at start, in order.</summary>
    public List<string> DbcFiles { get; set; } = [];

    /// <summary>Network bridges the user added, as socketcand:// or cannelloni:// URLs.</summary>
    public List<string> NetworkBridges { get; set; } = [];

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(StorePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(StorePath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read the settings: {ex.Message}");
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save the settings: {ex.Message}");
        }
    }
}
