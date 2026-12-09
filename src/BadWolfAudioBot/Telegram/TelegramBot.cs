using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BadWolfAudioBot.Spotify;

namespace BadWolfAudioBot.Telegram;

internal static class TelegramConfiguration
{
    internal static bool IsValidToken(string token) =>
        token.Length <= 200 && Regex.IsMatch(token, @"\A[0-9]+:[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);

    // Empty means discovery-only mode. No account mutation is possible until
    // at least one numeric Telegram user ID has explicitly been authorized.
    internal static bool TryParseUserIds(string? value, out HashSet<long> ids)
    {
        ids = [];
        foreach (string part in (value ?? "").Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries))
        {
            if (!part.All(char.IsAsciiDigit) || !long.TryParse(part, out long id) || id <= 0)
            {
                ids.Clear();
                return false;
            }
            ids.Add(id);
        }
        return true;
    }
}

internal sealed record TelegramMessage(long ChatId, long UserId, string Text, IReadOnlyList<string> EntityLinks);
internal sealed record TelegramUpdate(long Id, TelegramMessage? Message);

internal sealed class TelegramMessageProcessor
{
    // Match whole link tokens, not a Spotify-looking substring in another URL.
    private static readonly Regex LinkPattern = new(
        """(?<![\p{L}\p{N}_:/@.-])(?:https://[^\s<>"']+|spotify:[^\s<>"']+|open\.spotify\.com/[^\s<>"']+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly HashSet<long> allowedUsers;
    private readonly Func<string, CancellationToken, Task<string>> saveTrack;

    internal TelegramMessageProcessor(IEnumerable<long> allowedUsers, Func<string, CancellationToken, Task<string>> saveTrack)
    {
        this.allowedUsers = new(allowedUsers);
        this.saveTrack = saveTrack;
    }

    internal static string[] TrackIds(string text, IEnumerable<string> entityLinks) =>
        LinkPattern.Matches(text).Cast<Match>().Select(m => m.Value).Concat(entityLinks)
            .Select(link => link.TrimEnd('.', ',', ';', '!', '?', ')', ']', '}'))
            .Select(link => SpotifyTrackLink.TryGetTrackId(link, out string id) ? id : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    internal async Task<string?> ProcessAsync(TelegramMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Only private chats with the actual sender are eligible. Forwarded
        // content is authorized by the submitting user, not its original author.
        if (message.UserId <= 0 || message.ChatId != message.UserId) return null;
        string text = message.Text.Trim();
        bool help = text == "/start" || text.StartsWith("/start ", StringComparison.Ordinal) || text == "/help";
        if (!allowedUsers.Contains(message.UserId))
            return help ? $"Your Telegram user ID is {message.UserId}. Ask the BadWolfAudioBot administrator to authorize it." : null;
        if (help) return $"Your Telegram user ID is {message.UserId}. Send one Spotify track link to save it to Liked Songs.";
        string[] ids = TrackIds(text, message.EntityLinks);
        if (ids.Length != 1) return "Send one direct Spotify track link (open.spotify.com/track/...) or spotify:track: URI.";
        ct.ThrowIfCancellationRequested();
        return await saveTrack(ids[0], ct);
    }
}

// Deliberately do not retain raw Telegram error descriptions or request URLs:
// the API includes the bot credential in the URL path.
internal sealed class TelegramApiException(int code, TimeSpan? retryAfter = null)
    : Exception($"Telegram API returned HTTP {code}.")
{
    internal int Code { get; } = code;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
    internal bool IsPermanent => Code is 400 or 401 or 403 or 404 or 409;
}

internal sealed class TelegramBotClient
{
    private readonly HttpClient http;
    private readonly string token;

    internal TelegramBotClient(HttpClient http, string token)
    {
        if (!TelegramConfiguration.IsValidToken(token)) throw new ArgumentException("Invalid Telegram bot token.", nameof(token));
        this.http = http;
        this.token = token;
    }

    private async Task<JsonDocument> RequestAsync(string method, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.telegram.org/bot" + token + "/" + method)
        {
            Content = JsonContent.Create(body)
        };
        using var response = await http.SendAsync(request, ct);
        JsonDocument json;
        try { json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)); }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            throw new TelegramApiException((int)response.StatusCode, response.Headers.RetryAfter?.Delta);
        }
        var root = json.RootElement;
        if (response.IsSuccessStatusCode && root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            return json;

        int code = (int)response.StatusCode;
        TimeSpan? retry = response.Headers.RetryAfter?.Delta;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.Number &&
                error.TryGetInt32(out int parsedCode)) code = parsedCode;
            if (root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty("retry_after", out var seconds) && seconds.ValueKind == JsonValueKind.Number &&
                seconds.TryGetInt32(out int delay) && delay > 0) retry = TimeSpan.FromSeconds(delay);
        }
        json.Dispose();
        throw new TelegramApiException(code, retry);
    }

    internal async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken ct)
    {
        using var json = await RequestAsync("getUpdates", new { offset, timeout = 25, allowed_updates = new[] { "message" } }, ct);
        if (!json.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            throw new JsonException("Invalid Telegram update list.");
        var updates = new List<TelegramUpdate>();
        foreach (var update in result.EnumerateArray())
        {
            if (!TryLong(update, "update_id", out long id) || id < 0 || id == long.MaxValue) continue;
            TelegramMessage? message = null;
            if (update.TryGetProperty("message", out var item)) message = ParseMessage(item);
            updates.Add(new(id, message));
        }
        return updates.OrderBy(x => x.Id).ToArray();
    }

    internal async Task SendMessageAsync(long chatId, string text, CancellationToken ct)
    {
        using var json = await RequestAsync("sendMessage", new
        {
            chat_id = chatId,
            text = SpotifyPlayback.LimitText(text, 4000),
            link_preview_options = new { is_disabled = true }
        }, ct);
    }

    private static TelegramMessage? ParseMessage(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("chat", out var chat) || ReadString(chat, "type") != "private" ||
            !TryLong(chat, "id", out long chatId) ||
            !item.TryGetProperty("from", out var from) || !TryLong(from, "id", out long userId) ||
            (from.TryGetProperty("is_bot", out var isBot) && isBot.ValueKind == JsonValueKind.True)) return null;
        var links = new List<string>();
        foreach (string key in new[] { "entities", "caption_entities" })
        {
            if (!item.TryGetProperty(key, out var entities) || entities.ValueKind != JsonValueKind.Array) continue;
            foreach (var entity in entities.EnumerateArray())
                if (ReadString(entity, "type") == "text_link" && ReadString(entity, "url") is string url)
                    links.Add(url);
        }
        return new(chatId, userId, ReadString(item, "text") ?? ReadString(item, "caption") ?? "", links);
    }

    private static bool TryLong(JsonElement item, string name, out long value)
    {
        value = 0;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out value);
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}

internal static class TelegramPolling
{
    // One consumer: process each update before confirming its offset. If the
    // process crashes before acknowledgement, the library membership check
    // makes Telegram's redelivery harmless.
    internal static async Task RunAsync(TelegramBotClient client, TelegramMessageProcessor processor,
        Action<string> status, CancellationToken ct)
    {
        long offset = 0;
        int delaySeconds = 2;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var updates = await client.GetUpdatesAsync(offset, ct);
                status("Listening for Telegram messages.");
                delaySeconds = 2;
                foreach (var update in updates)
                {
                    if (update.Id < offset) continue;
                    ct.ThrowIfCancellationRequested();
                    string? reply = null;
                    if (update.Message is { } message)
                    {
                        try { reply = await processor.ProcessAsync(message, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception) { reply = "Could not process the track. Check BadWolfAudioBot and try again."; }
                    }
                    // If the reply itself fails, do not repeat the library write.
                    offset = update.Id + 1;
                    if (reply is not null && update.Message is { } target)
                    {
                        try { await client.SendMessageAsync(target.ChatId, reply, ct); }
                        // A recipient can block the bot or delete a chat after
                        // sending a message. Do not stop other users' polling.
                        catch (TelegramApiException ex) when (ex.Code is 400 or 403) { }
                    }
                }
            }
            catch (TelegramApiException ex) when (ex.IsPermanent) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or TelegramApiException)
            {
                var wait = TimeSpan.FromSeconds(delaySeconds);
                if (ex is TelegramApiException { RetryAfter: { } retry } && retry > wait) wait = retry;
                // Bound each individual delay for Task.Delay, without ignoring
                // Telegram's requested wait. No raw exception/URL is displayed.
                status("Telegram temporarily unavailable. Retrying.");
                while (wait > TimeSpan.Zero)
                {
                    var chunk = wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait;
                    await Task.Delay(chunk, ct);
                    wait -= chunk;
                }
                delaySeconds = Math.Min(60, delaySeconds * 2);
            }
        }
    }
}
