using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BadWolfAudioBot;

internal sealed record AppSettings
{
    public bool DarkTheme { get; init; }
    public double VolumePercent { get; init; } = 100;
    public double LocalVolumePercent { get; init; } = 0;
    public int StreamBufferMs { get; init; } = StreamBufferProfile.DefaultMs;
    public bool DeviceCaptureMode { get; init; }
    public string? CaptureDeviceId { get; init; }
    public bool LocalMonitorEnabled { get; init; }
    public string? LocalOutputDeviceId { get; init; }
    public ulong? DiscordServerId { get; init; }
    public ulong? DiscordVoiceChannelId { get; init; }
    public bool DiscordCommandsEnabled { get; init; }
    public string? ProtectedBotToken { get; init; }
    public bool TelegramEnabled { get; init; }
    public string? ProtectedTelegramToken { get; init; }
    public string TelegramAllowedUserIds { get; init; } = "";
}

// The settings file contains appearance and volume preferences and a DPAPI-protected token.
// CurrentUser scope binds the secret to the Windows account; never write plaintext.
internal sealed class SettingsStore
{
    private readonly string path;

    public SettingsStore(string? path = null)
    {
        this.path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BadWolfAudioBot", "settings.json");
    }

    public AppSettings Load()
    {
        if (!File.Exists(path)) return new AppSettings();
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        return settings with
        {
            VolumePercent = double.IsFinite(settings.VolumePercent)
                ? Math.Clamp(settings.VolumePercent, 0, 100) : 100,
            LocalVolumePercent = double.IsFinite(settings.LocalVolumePercent)
                ? Math.Clamp(settings.LocalVolumePercent, 0, 100) : 0,
            StreamBufferMs = StreamBufferProfile.Normalize(settings.StreamBufferMs)
        };
    }

    public void Save(AppSettings settings)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"settings.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    [SupportedOSPlatform("windows")]
    public static string ProtectToken(string token)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(token);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    [SupportedOSPlatform("windows")]
    public static string? ReadToken(AppSettings settings) => UnprotectToken(settings.ProtectedBotToken);

    [SupportedOSPlatform("windows")]
    internal static string? UnprotectToken(string? protectedToken)
    {
        if (string.IsNullOrEmpty(protectedToken)) return null;
        byte[] plaintext = ProtectedData.Unprotect(Convert.FromBase64String(protectedToken),
            null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
