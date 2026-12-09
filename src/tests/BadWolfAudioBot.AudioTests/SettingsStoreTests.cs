using System.Security.Cryptography;
using System.Text.Json;

namespace BadWolfAudioBot;

internal static class SettingsStoreTests
{
    public static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        var store = new SettingsStore(path);
        try
        {
            Check(!store.Load().DarkTheme && store.Load().ProtectedBotToken is null &&
                store.Load().VolumePercent == 100, "default settings");
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, """{"DarkTheme":true}""");
            Check(store.Load().VolumePercent == 100, "legacy settings keep default volume");
            Check(store.Load().StreamBufferMs == 500, "legacy settings default to stable streaming");
            Check(!store.Load().TelegramEnabled && store.Load().ProtectedTelegramToken is null &&
                store.Load().TelegramAllowedUserIds.Length == 0, "legacy settings leave Telegram disabled");
            foreach (int profile in new[] { 100, 250, 500, 1000 })
            {
                store.Save(store.Load() with { StreamBufferMs = profile });
                Check(store.Load().StreamBufferMs == profile, "stream buffer profile round-trips: " + profile);
            }
            store.Save(store.Load() with { StreamBufferMs = -1 });
            Check(store.Load().StreamBufferMs == 500, "invalid streaming profile falls back to stable");
            store.Save(new AppSettings { VolumePercent = -5 });
            Check(store.Load().VolumePercent == 0, "negative volume clamped");
            store.Save(new AppSettings { VolumePercent = 120 });
            Check(store.Load().VolumePercent == 100, "excessive volume clamped");
            store.Save(new AppSettings { VolumePercent = 0 });
            Check(store.Load().VolumePercent == 0, "muted volume persists");
            store.Save(new AppSettings { DarkTheme = true, VolumePercent = 23.75 });
            Check(store.Load().VolumePercent == 23.75, "fractional volume persists");
            Check(store.Load().DarkTheme, "dark theme persists");
            Check(store.Load().LocalVolumePercent == 0 && !store.Load().LocalMonitorEnabled &&
                !store.Load().DeviceCaptureMode, "legacy settings preserve original source mode and silent monitor");
            store.Save(store.Load() with { LocalVolumePercent = 180 });
            Check(store.Load().LocalVolumePercent == 100, "local gain clamped");
            store.Save(store.Load() with { LocalVolumePercent = 18.5, LocalMonitorEnabled = true,
                DeviceCaptureMode = true, CaptureDeviceId = "cable", LocalOutputDeviceId = "headphones" });
            Check(store.Load().LocalVolumePercent == 18.5 && store.Load().VolumePercent == 23.75 &&
                store.Load().LocalMonitorEnabled && store.Load().DeviceCaptureMode &&
                store.Load().CaptureDeviceId == "cable" && store.Load().LocalOutputDeviceId == "headphones",
                "independent gains and exact endpoint preferences round-trip");
            Check(store.Load().DiscordServerId is null && store.Load().DiscordVoiceChannelId is null &&
                !store.Load().DiscordCommandsEnabled, "legacy settings do not grant chat permission");
            store.Save(store.Load() with { DiscordServerId = 123456789012345678UL,
                DiscordVoiceChannelId = 987654321098765432UL, DiscordCommandsEnabled = true });
            Check(store.Load().DiscordServerId == 123456789012345678UL &&
                store.Load().DiscordVoiceChannelId == 987654321098765432UL &&
                store.Load().DiscordCommandsEnabled, "Discord snowflake IDs and explicit permission persist");
            if (OperatingSystem.IsWindows())
            {
                string token = "test-only-" + Guid.NewGuid().ToString("N");
                var settings = store.Load() with { ProtectedBotToken = SettingsStore.ProtectToken(token) };
                store.Save(settings);
                Check(!File.ReadAllText(path).Contains(token, StringComparison.Ordinal), "token not stored as plaintext");
                Check(SettingsStore.ReadToken(store.Load()) == token, "DPAPI token round-trip");
                store.Save(store.Load() with { DarkTheme = false });
                Check(!store.Load().DarkTheme && SettingsStore.ReadToken(store.Load()) == token, "theme switch preserves token");
                bool rejected = false;
                try { SettingsStore.ReadToken(new AppSettings { ProtectedBotToken = Convert.ToBase64String(new byte[64]) }); }
                catch (CryptographicException) { rejected = true; }
                Check(rejected, "invalid encrypted token rejected");
                string telegramToken = "123456789:test-only-" + Guid.NewGuid().ToString("N");
                store.Save(store.Load() with { TelegramEnabled = true, ProtectedTelegramToken = SettingsStore.ProtectToken(telegramToken),
                    TelegramAllowedUserIds = "1234567890123, 42" });
                var telegram = store.Load();
                Check(telegram.TelegramEnabled && SettingsStore.UnprotectToken(telegram.ProtectedTelegramToken) == telegramToken &&
                    telegram.TelegramAllowedUserIds == "1234567890123, 42" && !File.ReadAllText(path).Contains(telegramToken),
                    "Telegram enabled preference, allowlist and DPAPI token persist");
                store.Save(telegram with { DarkTheme = true, TelegramEnabled = false });
                Check(!store.Load().TelegramEnabled && SettingsStore.UnprotectToken(store.Load().ProtectedTelegramToken) == telegramToken &&
                    SettingsStore.ReadToken(store.Load()) == token, "stopping Telegram preserves both encrypted credentials");
                store.Save(store.Load() with { ProtectedTelegramToken = null });
                Check(SettingsStore.UnprotectToken(store.Load().ProtectedTelegramToken) is null &&
                    SettingsStore.ReadToken(store.Load()) == token, "forget Telegram token independently");
                store.Save(store.Load() with { ProtectedBotToken = null });
                Check(SettingsStore.ReadToken(store.Load()) is null, "forget token");
                Check(store.Load().VolumePercent == 23.75, "token and theme changes preserve volume");
            }
            Check(Directory.GetFiles(directory).SequenceEqual(new[] { path }), "no temporary settings files left");
            File.WriteAllText(path, "{invalid");
            bool invalid = false;
            try { store.Load(); } catch (JsonException) { invalid = true; }
            Check(invalid, "malformed settings detected");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }
}
