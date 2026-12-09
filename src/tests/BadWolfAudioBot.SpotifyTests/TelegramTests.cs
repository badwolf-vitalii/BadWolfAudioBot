using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BadWolfAudioBot.Spotify;
using BadWolfAudioBot.Telegram;

internal static class TelegramTests
{
    private const string TrackId = "0123456789ABCDEFGHIJKL";
    private const string OtherId = "0123456789ABCDEFGHIJKM";
    private const string Link = "https://open.spotify.com/track/" + TrackId;
    private const string BotToken = "123456789:dummy_bot_token";
    private const string TelegramUrl = "https://api.telegram.org/bot" + BotToken + "/";
    private const long UserId = 1234567890123;

    internal static async Task RunAsync()
    {
        Check(TelegramConfiguration.IsValidToken(BotToken) &&
            !TelegramConfiguration.IsValidToken(BotToken + "/getUpdates") &&
            !TelegramConfiguration.IsValidToken("https://evil.invalid"), "Telegram token validation");
        Check(TelegramConfiguration.TryParseUserIds("42, 1234567890123;42", out var users) &&
            users.SetEquals(new long[] { 42, UserId }), "allowlist supports 64-bit user IDs and deduplicates");
        Check(TelegramConfiguration.TryParseUserIds("", out var empty) && empty.Count == 0 &&
            !TelegramConfiguration.TryParseUserIds("42, -1", out _) &&
            !TelegramConfiguration.TryParseUserIds("42, anyone", out _), "empty allowlist is safe; invalid IDs rejected");

        Check(TelegramMessageProcessor.TrackIds("Share: (" + Link + "?si=test).", []).SequenceEqual(new[] { TrackId }),
            "extract exact track from shared text with query and punctuation");
        Check(TelegramMessageProcessor.TrackIds("https://open.spotify.com/intl-it/track/" + TrackId + " spotify:track:" + TrackId, [])
            .SequenceEqual(new[] { TrackId }), "localized link and Spotify URI identify the same track");
        Check(TelegramMessageProcessor.TrackIds("Listen here", [Link]).SequenceEqual(new[] { TrackId }),
            "Telegram text-link entity supported");
        foreach (string invalid in new[] { "https://open.spotify.com/album/" + TrackId, "https://evil.invalid/track/" + TrackId,
            "https://evil.invalid/?next=" + Link, "https://open.spotify.com.evil.invalid/track/" + TrackId,
            "https://open.spotify.com@evil.invalid/track/" + TrackId, Link + "X", "http://open.spotify.com/track/" + TrackId,
            "https://spotify.link/short", "not a link" })
            Check(TelegramMessageProcessor.TrackIds(invalid, []).Length == 0, "reject unsupported or spoofed track input");

        int saves = 0;
        var processor = new TelegramMessageProcessor([UserId], (id, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Check(id == TrackId, "Telegram dispatches the exact Spotify ID");
            saves++;
            return Task.FromResult("saved");
        });
        Check(await processor.ProcessAsync(new(UserId, UserId, Link, []), default) == "saved" && saves == 1,
            "authorized private message saves");
        Check(await processor.ProcessAsync(new(UserId, 42, Link, []), default) is null &&
            await processor.ProcessAsync(new(42, 42, Link, []), default) is null &&
            await processor.ProcessAsync(new(-1, UserId, Link, []), default) is null && saves == 1,
            "unauthorized senders and non-private chat IDs cannot save");
        Check((await processor.ProcessAsync(new(42, 42, "/start", []), default))!.Contains("42") && saves == 1,
            "discovery returns only sender's ID without saving");
        Check((await processor.ProcessAsync(new(UserId, UserId, Link + " https://open.spotify.com/track/" + OtherId, []), default))!
            .Contains("one direct") && saves == 1, "reject ambiguous multi-track message");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await processor.ProcessAsync(new(UserId, UserId, Link, []), cancelled.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { Check(saves == 1, "cancelled message never saves"); }
        }

        // Exercise the real Spotify API request sequence: only exact catalog
        // metadata and current-user library endpoints, never playback/device.
        var handler = new QueueHandler();
        using var http = new HttpClient(handler);
        var api = new SpotifyApi(http, "test-client", "refresh", _ => { });
        const string prefix = "https://api.spotify.com/v1/";
        string query = "?uris=" + Uri.EscapeDataString("spotify:track:" + TrackId);
        void Metadata() => handler.Add(HttpMethod.Get, prefix + "tracks/" + TrackId, (_, _) =>
            Reply(HttpStatusCode.OK, """{"uri":"spotify:track:0123456789ABCDEFGHIJKL","name":"Song","artists":[{"name":"Artist"}],"is_playable":false}"""));
        void Membership(string json) => handler.Add(HttpMethod.Get, prefix + "me/library/contains" + query, (_, _) => Reply(HttpStatusCode.OK, json));
        handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (_, _) =>
            Reply(HttpStatusCode.OK, """{"access_token":"access","expires_in":3600,"scope":"user-library-read user-library-modify"}"""));
        Metadata();
        Membership("[false]");
        handler.Add(HttpMethod.Put, prefix + "me/library" + query, (request, body) =>
        {
            Check(body.Length == 0 && request.Headers.Authorization?.Parameter == "access", "save exact URI with official library endpoint");
            return Reply(HttpStatusCode.OK);
        });
        var result = await api.SaveLikedTrackAsync(TrackId, default);
        Check(!result.AlreadySaved && result.Message == "Added to Liked Songs: Artist — Song", "save even when track is not currently playable");
        Metadata();
        Membership("[true]");
        result = await api.SaveLikedTrackAsync(TrackId, default);
        Check(result.AlreadySaved && result.Message == "Already in Liked Songs: Artist — Song" && handler.Remaining == 0,
            "duplicate submission never writes again");
        Metadata();
        Membership("[]");
        try { await api.SaveLikedTrackAsync(TrackId, default); throw new Exception("Invalid membership accepted"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("membership") && handler.Remaining == 0, "malformed membership fails closed"); }
        Metadata();
        handler.Add(HttpMethod.Get, prefix + "me/library/contains" + query, (_, _) =>
            Reply(HttpStatusCode.Forbidden, """{"error":{"message":"Insufficient client scope"}}"""));
        try { await api.SaveLikedTrackAsync(TrackId, default); throw new Exception("Permission failure ignored"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("user-library-read") && ex.Message.Contains("Connect Spotify") &&
            handler.Remaining == 0, "missing library read scope requests reauthorization without a write"); }
        Metadata();
        Membership("[false]");
        handler.Add(HttpMethod.Put, prefix + "me/library" + query, (_, _) =>
            Reply(HttpStatusCode.Forbidden, """{"error":{"message":"Insufficient client scope"}}"""));
        try { await api.SaveLikedTrackAsync(TrackId, default); throw new Exception("Write permission failure ignored"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("user-library-modify") && ex.Message.Contains("Artist — Song"),
            "write failure identifies track and missing scope"); }
        Check(handler.Remaining == 0, "all expected Spotify library requests consumed");

        Check(SpotifyApi.IsLikedSongsName(" liked SONGS ") && !SpotifyApi.IsLikedSongsName("My Liked Songs") &&
            !SpotifyApi.IsLikedSongsName(null), "only exact Liked Songs name selects the special library");
        handler.Add(HttpMethod.Get, prefix + "me/tracks?limit=50&offset=0", (_, _) =>
            Reply(HttpStatusCode.OK, """
                {"items":[{"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}},
                          {"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKM","is_playable":false}},
                          {"track":{"uri":"spotify:local:Artist:Album:Track:180","is_local":true}},
                          {"track":null}],"next":"https://untrusted.invalid/page"}
                """));
        handler.Add(HttpMethod.Get, prefix + "me/tracks?limit=50&offset=50", (_, _) =>
            Reply(HttpStatusCode.OK, """
                {"items":[{"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}},
                          {"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKN"}}],"next":null}
                """));
        var liked = await api.ReadLikedSongsAsync(() => { }, default);
        Check(liked.SequenceEqual(new[] { "spotify:track:" + TrackId, "spotify:track:0123456789ABCDEFGHIJKN" }),
            "read all Liked Songs pages, preserving order and excluding unavailable, local and duplicate tracks");
        handler.Add(HttpMethod.Put, prefix + "me/player/play?device_id=test-device", (request, body) =>
        {
            using var json = JsonDocument.Parse(body);
            Check(json.RootElement.GetProperty("uris").EnumerateArray().Select(x => x.GetString()).SequenceEqual(liked) &&
                !json.RootElement.TryGetProperty("context_uri", out _), "Liked Songs playback uses the official ordered URI array");
            return Reply(HttpStatusCode.NoContent);
        });
        await api.PlayLikedSongsAsync(liked, "test-device", default, () => { });
        try { await api.PlayLikedSongsAsync([], "test-device", default, () => { }); throw new Exception("Empty collection played"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("no playable"), "empty Liked Songs does not change playback"); }
        handler.Add(HttpMethod.Get, prefix + "me/tracks?limit=50&offset=0", (_, _) =>
            Reply(HttpStatusCode.OK, """{"items":[],"next":"https://api.spotify.com/v1/me/tracks?offset=50"}"""));
        try { await api.ReadLikedSongsAsync(() => { }, default); throw new Exception("Invalid page accepted"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("pagination"), "incomplete pagination fails without playing a partial list"); }
        handler.Add(HttpMethod.Get, prefix + "me/tracks?limit=50&offset=0", (_, _) =>
            Reply(HttpStatusCode.Forbidden, """{"error":{"message":"Insufficient client scope"}}"""));
        try { await api.ReadLikedSongsAsync(() => { }, default); throw new Exception("Missing read scope accepted"); }
        catch (SpotifyException ex) { Check(ex.Message.Contains("user-library-read"), "Liked Songs playback explains missing library scope"); }
        Check(handler.Remaining == 0, "no playlist changes or extra requests for Liked Songs playback");

        // Test a Telegram batch and subsequent acknowledgement without real
        // credentials. Group messages, bot senders and duplicates are ignored.
        var telegramHandler = new QueueHandler();
        using var telegramHttp = new HttpClient(telegramHandler);
        var bot = new TelegramBotClient(telegramHttp, BotToken);
        using var stop = new CancellationTokenSource();
        telegramHandler.Add(HttpMethod.Post, TelegramUrl + "getUpdates", (_, body) =>
        {
            using var json = JsonDocument.Parse(body);
            Check(json.RootElement.GetProperty("offset").GetInt64() == 0 &&
                json.RootElement.GetProperty("timeout").GetInt32() == 25 &&
                json.RootElement.GetProperty("allowed_updates")[0].GetString() == "message", "Telegram long polling is limited to messages");
            return Reply(HttpStatusCode.OK, """
                {"ok":true,"result":[
                    {"update_id":5,"message":{"chat":{"type":"private","id":1234567890123},"from":{"id":1234567890123,"is_bot":false},"caption":"song","caption_entities":[{"type":"text_link","url":"https://open.spotify.com/track/0123456789ABCDEFGHIJKL"}]}},
                    {"update_id":5,"message":{"chat":{"type":"private","id":1234567890123},"from":{"id":1234567890123},"text":"https://open.spotify.com/track/0123456789ABCDEFGHIJKL"}},
                    {"update_id":6,"message":{"chat":{"type":"group","id":-1},"from":{"id":1234567890123},"text":"https://open.spotify.com/track/0123456789ABCDEFGHIJKL"}},
                    {"update_id":7,"message":{"chat":{"type":"private","id":1234567890123},"from":{"id":1234567890123,"is_bot":true},"text":"https://open.spotify.com/track/0123456789ABCDEFGHIJKL"}},
                    {"update_id":8,"message":{"chat":{"type":"private","id":42},"from":{"id":42},"text":"https://open.spotify.com/track/0123456789ABCDEFGHIJKL"}}
                ]}
                """);
        });
        telegramHandler.Add(HttpMethod.Post, TelegramUrl + "sendMessage", (request, body) =>
        {
            using var json = JsonDocument.Parse(body);
            Check(json.RootElement.GetProperty("chat_id").GetInt64() == UserId &&
                json.RootElement.GetProperty("text").GetString() == "saved" &&
                !json.RootElement.TryGetProperty("parse_mode", out _), "reply only to authorized private chat as plain text");
            return Reply(HttpStatusCode.OK, """{"ok":true,"result":{}}""");
        });
        telegramHandler.Add(HttpMethod.Post, TelegramUrl + "getUpdates", (_, body) =>
        {
            using var json = JsonDocument.Parse(body);
            Check(json.RootElement.GetProperty("offset").GetInt64() == 9, "advance offset across all processed and ignored updates");
            stop.Cancel();
            return Reply(HttpStatusCode.OK, """{"ok":true,"result":[]}""");
        });
        try { await TelegramPolling.RunAsync(bot, processor, _ => { }, stop.Token); throw new Exception("Polling ignored cancellation"); }
        catch (OperationCanceledException) { Check(saves == 2 && telegramHandler.Remaining == 0, "polling serializes updates and stops promptly"); }
        telegramHandler.Add(HttpMethod.Post, TelegramUrl + "getUpdates", (_, _) =>
            Reply(HttpStatusCode.TooManyRequests, """{"ok":false,"error_code":429,"description":"secret raw error","parameters":{"retry_after":17}}"""));
        try { await bot.GetUpdatesAsync(0, default); throw new Exception("Rate limit ignored"); }
        catch (TelegramApiException ex)
        {
            Check(ex.Code == 429 && ex.RetryAfter == TimeSpan.FromSeconds(17) && !ex.Message.Contains("secret raw error") &&
                !ex.Message.Contains(BotToken), "Telegram honors retry delay and redacts raw errors");
        }
        Check(telegramHandler.Remaining == 0, "all expected Telegram requests consumed");
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string json = "") =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }
}
