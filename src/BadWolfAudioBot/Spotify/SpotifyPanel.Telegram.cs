using System.Net.Http;

namespace BadWolfAudioBot.Spotify;

public partial class SpotifyPanel
{
    // Called on the WPF dispatcher by the single Telegram polling consumer.
    // No browser/device/Discord state is required to update the library.
    internal async Task<string> SaveTelegramTrackAsync(string id, CancellationToken telegramToken)
    {
        telegramToken.ThrowIfCancellationRequested();
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("Spotify operations must run on the UI dispatcher.");
        if (closing) return "BadWolfAudioBot is closing.";
        var current = api;
        if (current?.HasSession != true) return "Connect Spotify in BadWolfAudioBot first.";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, telegramToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            // Wait for the existing operation rather than competing for the
            // OAuth refresh token or returning a false success when busy.
            while (busy) await Task.Delay(150, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (closing || !ReferenceEquals(api, current) || !current.HasSession)
                return "Spotify authorization changed. Send the track again after connecting.";

            string result = "Could not save the track. Check Spotify authorization and try again.";
            await RunAsync(async _ =>
            {
                try
                {
                    var saved = await current.SaveLikedTrackAsync(id, timeout.Token);
                    result = saved.Message;
                    DiagnosticLog.Write("Telegram", saved.AlreadySaved ? "Track already in Liked Songs." : "Track saved to Liked Songs.");
                }
                catch (SpotifyException ex)
                {
                    result = "Could not save the track. " + ex.Message;
                    DiagnosticLog.Write("Telegram", "Spotify library operation rejected.");
                }
                catch (HttpRequestException)
                {
                    result = "Could not confirm the save because Spotify is unavailable. Send the same link again to check.";
                    DiagnosticLog.Write("Telegram", "Spotify library network request failed.");
                }
                catch (OperationCanceledException)
                {
                    result = "Spotify request timed out or was cancelled. Send the same link again to check.";
                }
                catch (Exception)
                {
                    result = "Could not save the track. Check BadWolfAudioBot and try again.";
                    DiagnosticLog.Write("Telegram", "Spotify library operation failed.");
                }
            });
            telegramToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!telegramToken.IsCancellationRequested)
        {
            return "Spotify is busy or unavailable. Send the same link again to check.";
        }
    }
}
