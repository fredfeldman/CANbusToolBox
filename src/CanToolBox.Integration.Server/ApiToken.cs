using System.Security.Cryptography;
using System.Text;

namespace CanToolBox.Integration.Server;

/// <summary>The secret a client sends as <c>Authorization: Bearer …</c>: random, kept in a file only this user reads.</summary>
public static class ApiToken
{
    /// <summary>Where the app and <c>cantoolbox serve</c> keep it: <c>%APPDATA%\CANbusToolBox\api-token</c>.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CANbusToolBox", "api-token");

    /// <summary>A new token: 32 random bytes as base64url, 43 characters.</summary>
    public static string Create() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The token in <paramref name="path"/>; a new one is made and saved when the file is missing or empty.</summary>
    public static string LoadOrCreate(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (File.Exists(path))
        {
            string existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 16) return existing;
        }

        return Renew(path);
    }

    /// <summary>Makes a new token and saves it to <paramref name="path"/>, so the old one stops working.</summary>
    public static string Renew(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string token = Create();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null) Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllText(temp, token, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return token;
    }

    /// <summary>Compares in constant time, so the answer's timing tells nothing about the token.</summary>
    public static bool Matches(string? given, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (given is null) return false;
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(given));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
