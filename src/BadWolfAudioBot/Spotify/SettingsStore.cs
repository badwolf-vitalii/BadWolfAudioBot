using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

internal sealed record ControllerSettings
{
    public string ClientId { get; init; } = "";
    public string? ProtectedRefreshToken { get; init; }
    public bool DarkTheme { get; init; }
    public string? PreferredDeviceId { get; init; }
    public string? PreferredDeviceName { get; init; }
    public string? PreferredDeviceType { get; init; }
}

internal sealed class SettingsStore
{
    private readonly string path;
    // Retain the former standalone settings location to preserve existing Spotify authorization.
    internal SettingsStore(string? path = null) => this.path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadWolfSpotifyController", "settings.json");

    internal ControllerSettings Load() =>
        File.Exists(path) ? JsonSerializer.Deserialize<ControllerSettings>(File.ReadAllText(path)) ?? new() : new();

    internal void Save(ControllerSettings settings)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"settings.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    [SupportedOSPlatform("windows")]
    internal static string Protect(string token)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(token);
        try { return Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    [SupportedOSPlatform("windows")]
    internal static string? Unprotect(string? protectedToken)
    {
        if (string.IsNullOrEmpty(protectedToken)) return null;
        byte[] plaintext = ProtectedData.Unprotect(Convert.FromBase64String(protectedToken), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
