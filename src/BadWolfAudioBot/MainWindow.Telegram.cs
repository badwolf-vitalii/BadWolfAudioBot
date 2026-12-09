using System.Net.Http;
using System.Windows;

namespace BadWolfAudioBot;

public partial class MainWindow
{
    private CancellationTokenSource? telegramStop;
    private Task telegramTask = Task.CompletedTask;
    private bool telegramStopping;

    private void LoadTelegramPreferences()
    {
        TelegramUsersBox.Text = settings.TelegramAllowedUserIds ?? "";
        try
        {
            TelegramTokenBox.Password = SettingsStore.UnprotectToken(settings.ProtectedTelegramToken) ?? "";
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SetTelegramStatus("Saved Telegram token cannot be decrypted. Enter it again.");
        }
        UpdateTelegramControls();
    }

    private void UpdateTelegramControls()
    {
        bool editing = telegramStop is null && !telegramStopping && !closing;
        TelegramTokenBox.IsEnabled = editing;
        TelegramUsersBox.IsEnabled = editing;
        TelegramStartButton.IsEnabled = editing;
        TelegramForgetButton.IsEnabled = editing && settings.ProtectedTelegramToken is not null;
        TelegramStopButton.IsEnabled = !closing && !telegramStopping &&
            (telegramStop is not null || settings.TelegramEnabled);
    }

    private void SetTelegramStatus(string status)
    {
        if (TelegramStatusText.Text == status) return;
        TelegramStatusText.Text = status;
        // Status strings are fixed operational messages, never URLs, tokens,
        // sender IDs, Spotify credentials or message contents.
        DiagnosticLog.Write("Telegram", status);
    }

    private void StartSavedTelegram()
    {
        if (!settings.TelegramEnabled || telegramStop is not null || closing) return;
        string token = TelegramTokenBox.Password.Trim();
        if (!Telegram.TelegramConfiguration.IsValidToken(token) ||
            !Telegram.TelegramConfiguration.TryParseUserIds(TelegramUsersBox.Text, out var ids))
        {
            SetTelegramStatus("Saved Telegram configuration is invalid. Check the token and user IDs.");
            return;
        }
        StartTelegram(token, ids);
    }

    private void TelegramStart_Click(object sender, RoutedEventArgs e)
    {
        if (closing || telegramStop is not null || telegramStopping) return;
        string token = TelegramTokenBox.Password.Trim();
        if (!Telegram.TelegramConfiguration.IsValidToken(token))
        {
            SetTelegramStatus("Enter a valid BotFather token.");
            return;
        }
        if (!Telegram.TelegramConfiguration.TryParseUserIds(TelegramUsersBox.Text, out var ids))
        {
            SetTelegramStatus("Enter valid positive numeric Telegram user IDs.");
            return;
        }
        try
        {
            string normalized = string.Join(", ", ids.OrderBy(x => x));
            var next = settings with
            {
                TelegramEnabled = true,
                ProtectedTelegramToken = SettingsStore.ProtectToken(token),
                TelegramAllowedUserIds = normalized
            };
            if (!TrySaveSettings(next))
            {
                SetTelegramStatus("Could not save Telegram configuration. Bot not started.");
                return;
            }
            TelegramUsersBox.Text = normalized;
            StartTelegram(token, ids);
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SetTelegramStatus("Could not protect the Telegram token. Bot not started.");
        }
    }

    private void StartTelegram(string token, HashSet<long> ids)
    {
        if (closing || telegramStop is not null) return;
        var stop = new CancellationTokenSource();
        telegramStop = stop;
        UpdateTelegramControls();
        SetTelegramStatus("Connecting to Telegram…");
        telegramTask = RunTelegramAsync(token, ids, stop);
    }

    private async Task RunTelegramAsync(string token, HashSet<long> ids, CancellationTokenSource stop)
    {
        // This lifecycle runs independently of the Discord client. HTTP is
        // asynchronous; Spotify operations resume on the WPF dispatcher and
        // use the same serialized gate as all other Spotify commands.
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        try
        {
            var bot = new Telegram.TelegramBotClient(http, token);
            var processor = new Telegram.TelegramMessageProcessor(ids, spotifyPanel.SaveTelegramTrackAsync);
            await Telegram.TelegramPolling.RunAsync(bot, processor, status =>
                SetTelegramStatus(ids.Count == 0 && status == "Listening for Telegram messages."
                    ? "Discovery only: send /start to find your Telegram ID."
                    : status), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            SetTelegramStatus("Telegram bot is stopped.");
        }
        catch (Telegram.TelegramApiException ex)
        {
            SetTelegramStatus(ex.Code switch
            {
                401 or 404 => "Telegram rejected the token. Check it in BotFather.",
                409 => "Telegram polling conflict. Stop other instances or remove the bot webhook.",
                403 => "Telegram denied access to the bot.",
                _ => $"Telegram bot stopped (HTTP {ex.Code}). Check the configuration."
            });
        }
        catch (Exception)
        {
            // HTTP exceptions can contain the token-bearing URL.
            SetTelegramStatus("Telegram bot stopped unexpectedly. Check the configuration and try again.");
        }
        finally
        {
            if (ReferenceEquals(telegramStop, stop)) telegramStop = null;
            stop.Dispose();
            UpdateTelegramControls();
        }
    }

    private async Task StopTelegramAsync()
    {
        var stop = telegramStop;
        if (stop is null) return;
        stop.Cancel();
        await telegramTask;
    }

    private async void TelegramStop_Click(object sender, RoutedEventArgs e)
    {
        if (closing || telegramStopping) return;
        telegramStopping = true;
        UpdateTelegramControls();
        try
        {
            // Cancel before persisting, so no additional Spotify write starts
            // while the stop operation is in progress.
            Task stopped = StopTelegramAsync();
            bool saved = TrySaveSettings(settings with { TelegramEnabled = false });
            await stopped;
            SetTelegramStatus(saved ? "Telegram bot is stopped." :
                "Telegram bot is stopped, but could not save the disabled preference.");
        }
        finally
        {
            telegramStopping = false;
            UpdateTelegramControls();
        }
    }

    private void TelegramForget_Click(object sender, RoutedEventArgs e)
    {
        if (closing || telegramStop is not null || telegramStopping) return;
        if (!TrySaveSettings(settings with { TelegramEnabled = false, ProtectedTelegramToken = null }))
        {
            SetTelegramStatus("Could not remove the saved Telegram token.");
            return;
        }
        TelegramTokenBox.Clear();
        SetTelegramStatus("Saved Telegram token removed.");
        UpdateTelegramControls();
    }
}
