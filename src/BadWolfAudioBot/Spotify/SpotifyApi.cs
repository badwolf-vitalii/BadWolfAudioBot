using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

internal class SpotifyException(string message, HttpStatusCode? statusCode = null, TimeSpan? retryAfter = null) : Exception(message)
{
    internal HttpStatusCode? StatusCode { get; } = statusCode;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed record SpotifyDevice(string Id, string Name, bool Active, string? Type = null)
{
    public string Label => Active ? Name + " (active)" : Name;
}

// Device IDs can change when a Spotify Connect client reconnects. A name/type
// is only a fallback hint, not a unique identifier: never guess between matches
// or silently switch a previous selection to an unrelated active device.
internal static class SpotifyDeviceSelection
{
    internal static SpotifyDevice? Resolve(IReadOnlyList<SpotifyDevice> devices, SpotifyDevice? previous)
    {
        if (previous is not null)
        {
            var exact = devices.FirstOrDefault(x => x.Id == previous.Id);
            if (exact is not null) return exact;
            var matching = devices.Where(x =>
                string.Equals(x.Name, previous.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Type, previous.Type, StringComparison.OrdinalIgnoreCase)).ToList();
            return matching.Count == 1 ? matching[0] : null;
        }
        var active = devices.Where(x => x.Active).ToList();
        return active.Count == 1 ? active[0] : devices.Count == 1 ? devices[0] : null;
    }
}

internal sealed record SpotifyTrack(string Uri, string Name, string Artists)
{
    public string Label => string.IsNullOrEmpty(Artists) ? Name : $"{Name} — {Artists}";
    internal string ArtistFirstLabel => string.IsNullOrWhiteSpace(Artists) ? Name : $"{Artists} — {Name}";
}

// A snapshot of actual Spotify playback, not the last requested track.
// Unknown progress/duration remain unknown rather than being fabricated.
internal sealed record SpotifyPlayback(SpotifyTrack? Track, bool Playing, int? ProgressMs, int? DurationMs,
    bool? ShuffleEnabled = null, string? RepeatMode = null)
{
    internal static SpotifyPlayback Empty { get; } = new(null, false, null, null);

    internal string? Nickname => Track is null ? null : LimitText(Track.ArtistFirstLabel, 32);
    internal string? Activity => Track is null ? null :
        LimitText((Playing ? "" : "Paused: ") + Track.ArtistFirstLabel, 128);

    internal static string ShuffleLabel(bool? enabled) => enabled switch
    {
        true => "On", false => "Off", _ => "Unavailable"
    };

    internal static string RepeatLabel(string? mode) => mode switch
    {
        "off" => "Off", "context" => "Playlist / album", "track" => "Track", _ => "Unavailable"
    };

    internal string DescribeModes() =>
        $"Shuffle: {ShuffleLabel(ShuffleEnabled)} | Repeat: {RepeatLabel(RepeatMode)}";

    internal string Describe()
    {
        if (Track is null) return "No current Spotify track on the selected device.\n" + DescribeModes();
        string state = Playing ? "▶ Playing" : "⏸ Paused";
        if (ProgressMs is not int progress || DurationMs is not int duration || duration <= 0)
            return $"{state}: {Track.ArtistFirstLabel}\nPlayback progress unavailable.\n{DescribeModes()}";
        progress = Math.Clamp(progress, 0, duration);
        int filled = Math.Clamp((int)(10.0 * progress / duration), 0, 10);
        string bar = new string('━', filled) + new string('─', 10 - filled);
        return $"{state}: {Track.ArtistFirstLabel}\n{bar}  {FormatTime(progress)} / {FormatTime(duration)}\n{DescribeModes()}";
    }

    private static string FormatTime(int milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" :
            $"{time.Minutes:00}:{time.Seconds:00}";
    }

    // Keep a conservative UTF-16 limit without splitting a surrogate pair,
    // combining sequence or emoji grapheme. Discord names are single-line.
    internal static string LimitText(string value, int limit)
    {
        string clean = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0) clean = "Unknown track";
        if (clean.Length <= limit) return clean;
        var elements = StringInfo.GetTextElementEnumerator(clean);
        int end = 0;
        while (elements.MoveNext())
        {
            int next = elements.ElementIndex + elements.GetTextElement().Length;
            if (next >= limit) break;
            end = next;
        }
        return clean[..end].TrimEnd() + "…";
    }
}

internal static class SpotifyTrackLink
{
    internal static bool IsTrackId(string id) =>
        id.Length == 22 && id.All(c => char.IsAsciiLetterOrDigit(c));

    internal static bool TryGetTrackId(string input, out string id) => TryGetCatalogId(input, "track", out id);

    internal static bool TryGetPlaylistId(string input, out string id) => TryGetCatalogId(input, "playlist", out id);
    internal static bool TryGetAlbumId(string input, out string id) => TryGetCatalogId(input, "album", out id);

    private static bool TryGetCatalogId(string input, string kind, out string id)
    {
        id = "";
        input = input.Trim();
        string prefix = "spotify:" + kind + ":";
        if (input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string value = input[prefix.Length..];
            if (!IsTrackId(value)) return false;
            id = value;
            return true;
        }
        if (input.StartsWith("open.spotify.com/", StringComparison.OrdinalIgnoreCase))
            input = "https://" + input;
        if (!System.Uri.TryCreate(input, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            !string.Equals(url.Host, "open.spotify.com", StringComparison.OrdinalIgnoreCase))
            return false;
        string[] parts = url.AbsolutePath.Trim('/').Split('/');
        if (parts.Length == 3 && parts[0].StartsWith("intl-", StringComparison.Ordinal))
            parts = parts[1..];
        if (parts.Length != 2 || parts[0] != kind || !IsTrackId(parts[1])) return false;
        id = parts[1];
        return true;
    }

    internal static bool LooksLikeLink(string input) =>
        input.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase) ||
        input.Contains("://", StringComparison.Ordinal) ||
        input.StartsWith("open.spotify.com/", StringComparison.OrdinalIgnoreCase) ||
        input.StartsWith("spotify.link/", StringComparison.OrdinalIgnoreCase);
}

internal enum PlaybackCommand { Resume, Pause, Previous, Next }

// Only the official Spotify APIs. No audio capture, Discord integration or DRM handling.
internal sealed partial class SpotifyApi
{
    private readonly HttpClient http;
    private readonly string clientId;
    private readonly Action<string?> saveRefreshToken;
    private readonly Action<string>? diagnostics;
    private string? refreshToken;
    private string? accessToken;
    private HashSet<string>? grantedScopes;
    private DateTimeOffset expiresAt;

    internal SpotifyApi(HttpClient http, string clientId, string? refreshToken, Action<string?> saveRefreshToken,
        Action<string>? diagnostics = null)
    {
        this.http = http;
        this.clientId = clientId;
        this.refreshToken = refreshToken;
        this.saveRefreshToken = saveRefreshToken;
        this.diagnostics = diagnostics;
    }

    // Log only selected fields. Never include request/response bodies, authorization
    // headers, search queries, callback URLs, OAuth codes or code verifiers.
    private void Log(string message)
    {
        if (diagnostics is null) return;
        foreach (string? secret in new[] { accessToken, refreshToken, clientId })
            if (!string.IsNullOrEmpty(secret))
                message = message.Replace(secret, "[redacted]", StringComparison.Ordinal);
        diagnostics(message);
    }

    private static string Field(string? value) =>
        value is null ? "<missing>" : JsonSerializer.Serialize(value.Length > 256 ? value[..256] + "..." : value);

    private static string Flag(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => "<unknown>"
            } : "<missing>";

    private static string DescribeDevice(JsonElement device) =>
        $"name={Field(String(device, "name"))}; id={Field(String(device, "id"))}; type={Field(String(device, "type"))}; " +
        $"is_active={Flag(device, "is_active")}; is_restricted={Flag(device, "is_restricted")}";

    internal void LogRefreshState(bool? browserPlaying, SpotifyDevice? previous) =>
        Log($"Refresh: embedded browser playing={browserPlaying?.ToString() ?? "not initialized"}; previous selection id={Field(previous?.Id)}.");

    internal void LogSelection(SpotifyDevice? selected) =>
        Log(selected is null ? "Device selection: none." :
            $"Device selection: name={Field(selected.Name)}; id={Field(selected.Id)}; active={selected.Active}.");

    internal bool HasSession => !string.IsNullOrEmpty(refreshToken);

    internal Task ExchangeCodeAsync(AuthorizationGrant grant, CancellationToken ct) =>
        RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId,
            ["code"] = grant.Code, ["redirect_uri"] = SpotifyOAuth.RedirectUri,
            ["code_verifier"] = grant.Verifier
        }, ct);

    private Task RefreshAsync(CancellationToken ct)
    {
        if (!HasSession) throw new SpotifyException("Connect your Spotify account first.");
        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = clientId,
            ["refresh_token"] = refreshToken!
        }, ct);
    }

    private async Task RequestTokenAsync(Dictionary<string, string> fields, CancellationToken ct)
    {
        string grantType = fields["grant_type"];
        string appSuffix = clientId.Length >= 8 ? clientId[^8..] : "<unavailable>";
        Log($"OAuth {grantType}; client ID suffix={appSuffix}.");
        using var content = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync("https://accounts.spotify.com/api/token", content, ct);
        Log($"POST /api/token ({grantType}): HTTP {(int)response.StatusCode}.");
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        if (!response.IsSuccessStatusCode)
        {
            string? error = String(root, "error");
            Log("OAuth error: " + (error is "invalid_grant" or "invalid_client" or "invalid_request" or "invalid_scope" or "unauthorized_client"
                ? error : "<other or missing>") + ".");
            if (fields["grant_type"] == "refresh_token" && String(root, "error") == "invalid_grant")
            {
                Forget();
                throw new SpotifyException("Spotify authorization expired or was revoked. Connect again.");
            }
            throw await ResponseErrorAsync(response, ct, json);
        }

        string? nextAccess = String(root, "access_token");
        string? nextRefresh = String(root, "refresh_token") ?? refreshToken;
        if (string.IsNullOrWhiteSpace(nextAccess) || string.IsNullOrWhiteSpace(nextRefresh))
            throw new SpotifyException("Spotify did not provide the required authorization tokens.");
        if (!root.TryGetProperty("expires_in", out var expiry) || !expiry.TryGetInt32(out int seconds) || seconds <= 0)
            throw new SpotifyException("Spotify returned an invalid token lifetime.");

        if (!string.Equals(refreshToken, nextRefresh, StringComparison.Ordinal))
            saveRefreshToken(nextRefresh);
        refreshToken = nextRefresh;
        accessToken = nextAccess;
        expiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
        string? scope = String(root, "scope");
        // A refresh can omit scope, meaning the previous grant is unchanged.
        // On startup with a saved token we may not know the actual scope set.
        if (scope is not null)
            grantedScopes = new HashSet<string>(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        else if (grantType == "authorization_code")
            grantedScopes = null;
        if (scope is null)
            Log("OAuth granted scopes: not included in this response.");
        else
        {
            // Only log recognized scope names, not arbitrary response strings.
            string[] requested = SpotifyOAuth.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Log("OAuth granted requested scopes: " + string.Join(" ", requested.Where(granted.Contains)) +
                "; missing requested scopes: " + string.Join(" ", requested.Where(x => !granted.Contains(x))) +
                $"; other scope count={granted.Count(x => !requested.Contains(x))}.");
        }
    }

    internal void Forget()
    {
        saveRefreshToken(null);
        accessToken = refreshToken = null;
        grantedScopes = null;
        expiresAt = default;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct,
        Action? beforeSend = null)
    {
        if (accessToken is null || DateTimeOffset.UtcNow.AddSeconds(60) >= expiresAt)
            await RefreshAsync(ct);
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            beforeSend?.Invoke();
            using var request = new HttpRequestMessage(method, "https://api.spotify.com/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null) request.Content = JsonContent.Create(body);
            string endpoint = path.Split('?')[0];
            if (endpoint.StartsWith("tracks/", StringComparison.Ordinal)) endpoint = "tracks/{id}";
            if (endpoint.StartsWith("albums/", StringComparison.Ordinal)) endpoint = "albums/{id}";
            if (endpoint.StartsWith("playlists/", StringComparison.Ordinal))
                endpoint = endpoint.EndsWith("/items", StringComparison.Ordinal) ? "playlists/{id}/items" : "playlists/{id}";
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, ct); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                Log($"{method} /v1/{endpoint}: {ex.GetType().Name}.");
                throw;
            }
            Log($"{method} /v1/{endpoint}: HTTP {(int)response.StatusCode}; attempt={attempt + 1}." +
                (response.Headers.RetryAfter?.Delta is TimeSpan retry ? $" Retry-After={Math.Ceiling(retry.TotalSeconds)}s." : ""));
            if (response.IsSuccessStatusCode) return response;
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                await RefreshAsync(ct);
                continue;
            }
            using (response)
            {
                var error = response.StatusCode == HttpStatusCode.Forbidden
                    ? await ForbiddenAsync(response, method, endpoint, ct)
                    : await ResponseErrorAsync(response, ct);
                Log($"{method} /v1/{endpoint}: {error.Message}");
                throw error;
            }
        }
    }

    // Never echo raw Spotify messages, headers or IDs into logs or Discord.
    // Recognize a small set of stable reason codes and scope failures; unknown
    // errors retain their endpoint so the operator knows which stage failed.
    private async Task<SpotifyException> ForbiddenAsync(HttpResponseMessage response, HttpMethod method,
        string endpoint, CancellationToken ct)
    {
        string? required = endpoint switch
        {
            "me/library/contains" or "me/tracks" => "user-library-read",
            "me/library" when method == HttpMethod.Put => "user-library-modify",
            "me/playlists" when method == HttpMethod.Get => "playlist-read-private",
            "playlists/{id}/items" when method == HttpMethod.Get => "playlist-read-private",
            "me/player" when method == HttpMethod.Get => "user-read-playback-state",
            "me/player/devices" => "user-read-playback-state",
            _ when endpoint.StartsWith("me/player/", StringComparison.Ordinal) => "user-modify-playback-state",
            _ => null
        };
        bool insufficient = response.Headers.WwwAuthenticate.Any(h =>
            h.Parameter?.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase) == true);
        string? reason = null;
        try
        {
            using var json = await ReadJsonAsync(response, ct);
            var root = json.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var value)
                ? value : root;
            reason = String(error, "reason") ?? String(root, "reason");
            string? message = String(error, "message");
            insufficient |= reason == "INSUFFICIENT_SCOPE" ||
                message?.Contains("insufficient client scope", StringComparison.OrdinalIgnoreCase) == true ||
                message?.Contains("insufficient scope", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException) { }
        string prefix = $"Spotify HTTP 403 ({method} /v1/{endpoint}). ";
        string advice;
        if (insufficient || required is not null && grantedScopes is not null && !grantedScopes.Contains(required))
            advice = (required is null ? "The authorization is missing a required permission." :
                $"Required permission: {required}.") + " In Spotify API settings, choose Forget account, then Connect Spotify and grant the requested permissions.";
        else
            advice = reason switch
            {
                "PREMIUM_REQUIRED" => "Spotify Premium is required.",
                "RESTRICTION_VIOLATED" => "Spotify rejected the operation due to a playback or content restriction.",
                "NO_ACTIVE_DEVICE" => "There is no active Spotify Connect device. Start playback on the selected device.",
                "DEVICE_NOT_CONTROLLABLE" => "The selected Spotify Connect device cannot be controlled.",
                _ => endpoint switch
                {
                    "me/library" or "me/library/contains" or "me/tracks" => "Spotify denied access to Liked Songs. Reconnect Spotify to grant library permissions. If it persists, check the app allowlist and API access.",
                    "me/playlists" => "Spotify denied access to the playlist library. Reconnect Spotify to grant playlist-read-private. If it persists, check the app allowlist and Premium subscription.",
                    "search" => "Spotify denied catalog search. Check the app's API access, allowlist and Premium subscription.",
                    "playlists/{id}" => "Spotify denied access to this playlist's metadata. Some playlists are not accessible to Development Mode apps.",
                    "albums/{id}" => "Spotify denied access to this album's metadata. Check the app's API access and account restrictions.",
                    "me/player/play" => "Spotify denied starting playback. Check the selected device, Premium and whether this content is playable on the account.",
                    _ => "Spotify refused access. Check Premium, the app allowlist, granted permissions and device restrictions."
                }
            };
        return new SpotifyException(prefix + advice, HttpStatusCode.Forbidden);
    }

    private static async Task<SpotifyException> ResponseErrorAsync(HttpResponseMessage response, CancellationToken ct, JsonDocument? parsed = null)
    {
        switch ((int)response.StatusCode)
        {
            case 400: return new SpotifyException("Spotify rejected the request. Check the Client ID, redirect URI and selected track.");
            case 401: return new SpotifyException("Spotify authorization failed. Forget the account and connect again.");
            case 403: return new SpotifyException("Spotify refused access. Check Premium, the app allowlist, granted permissions and device restrictions.", HttpStatusCode.Forbidden);
            case 404: return new SpotifyException("Spotify device is unavailable.", HttpStatusCode.NotFound);
            case 429:
                JsonDocument? own = null;
                try
                {
                    var json = parsed ?? (own = await ReadJsonAsync(response, ct));
                    string? reason = String(json.RootElement, "reason");
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error))
                        reason ??= String(error, "reason");
                    if (reason == "QUOTA_EXCEEDED")
                        return new SpotifyException("Spotify development quota exceeded. Try again when the quota resets.",
                            HttpStatusCode.TooManyRequests, response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(10));
                }
                catch (JsonException) { }
                finally { own?.Dispose(); }
                string retry = response.Headers.RetryAfter?.Delta is TimeSpan delay
                    ? $" Retry after {Math.Ceiling(delay.TotalSeconds)} seconds." : " Try again later.";
                return new SpotifyException("Spotify rate limit reached." + retry, HttpStatusCode.TooManyRequests,
                    response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate
                        ? retryDate - DateTimeOffset.UtcNow : TimeSpan.FromMinutes(1)));
            default: return new SpotifyException($"Spotify returned HTTP {(int)response.StatusCode}.");
        }
    }

    internal async Task<List<SpotifyDevice>> GetDevicesAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "me/player/devices", null, ct);
        using var json = await ReadJsonAsync(response, ct);
        var result = new List<SpotifyDevice>();
        if (json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
        {
            Log($"Devices returned by Spotify: {devices.GetArrayLength()}.");
            foreach (var device in devices.EnumerateArray())
            {
                string? id = String(device, "id");
                bool restricted = True(device, "is_restricted");
                string disposition = string.IsNullOrEmpty(id) ? "excluded: missing ID" :
                    restricted ? "excluded: restricted" : "included";
                Log($"Device: {DescribeDevice(device)}; {disposition}.");
                if (string.IsNullOrEmpty(id) || restricted) continue;
                result.Add(new(id, String(device, "name") ?? "Spotify device", True(device, "is_active"), String(device, "type")));
            }
        }
        else Log("Devices response has no valid devices array.");
        Log($"Controllable devices after filtering: {result.Count}.");
        return result;
    }

    internal async Task<SpotifyTrack?> ResolveTrackAsync(string input, CancellationToken ct)
    {
        input = input.Trim();
        if (!SpotifyTrackLink.TryGetTrackId(input, out string id))
        {
            if (SpotifyTrackLink.LooksLikeLink(input))
                throw new SpotifyException("Use a direct Spotify track link (open.spotify.com/track/...) or spotify:track: URI, not an album, playlist or shortened link.");
            return await SearchFirstAsync(input, ct);
        }

        try
        {
            using var response = await SendAsync(HttpMethod.Get, "tracks/" + id, null, ct);
            using var json = await ReadJsonAsync(response, ct);
            var item = json.RootElement;
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("is_playable", out var playable) && playable.ValueKind == JsonValueKind.False)
                throw new SpotifyException("The linked track is not playable on your account.");
            var track = ParseTrack(item) ?? throw new SpotifyException("Spotify returned an invalid track.");
            return track with { Uri = "spotify:track:" + id };
        }
        catch (SpotifyException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SpotifyException("The linked Spotify track was not found.");
        }
    }

    internal async Task<SpotifyTrack?> SearchFirstAsync(string query, CancellationToken ct)
    {
        string path = "search?type=track&limit=1&q=" + Uri.EscapeDataString(query);
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        using var json = await ReadJsonAsync(response, ct);
        if (!json.RootElement.TryGetProperty("tracks", out var tracks) ||
            !tracks.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() == 0) return null;
        var item = items[0];
        if (item.TryGetProperty("is_playable", out var playable) && playable.ValueKind == JsonValueKind.False)
            throw new SpotifyException("The first search result is not playable on your account.");
        return ParseTrack(item) ?? throw new SpotifyException("Spotify returned an invalid track.");
    }

    internal async Task PlayAsync(SpotifyTrack track, string deviceId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Put,
            "me/player/play?device_id=" + Uri.EscapeDataString(deviceId), new { uris = new[] { track.Uri } }, ct);
    }

    internal async Task ControlAsync(PlaybackCommand command, string deviceId, CancellationToken ct,
        Action? beforeSend = null)
    {
        var (method, endpoint) = command switch
        {
            PlaybackCommand.Resume => (HttpMethod.Put, "play"),
            PlaybackCommand.Pause => (HttpMethod.Put, "pause"),
            PlaybackCommand.Previous => (HttpMethod.Post, "previous"),
            PlaybackCommand.Next => (HttpMethod.Post, "next"),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        using var response = await SendAsync(method, $"me/player/{endpoint}?device_id=" + Uri.EscapeDataString(deviceId), null, ct, beforeSend);
    }

    // Mode changes read the actual selected-device state. Do not infer the
    // opposite of an unknown value, switch devices, or replay a toggle after
    // an ambiguous failure. Spotify accepts explicit state-setting requests.
    internal async Task<string> ChangePlaybackModeAsync(string deviceId, bool shuffle, string? mode,
        Action checkAllowed, CancellationToken ct)
    {
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            checkAllowed();
        }

        if (shuffle && mode is not (null or "on" or "off" or "status") ||
            !shuffle && mode is not (null or "off" or "context" or "track" or "status"))
            throw new SpotifyException("Invalid playback mode.");
        Check();
        var before = await GetPlaybackAsync(ct, deviceId);
        Check();
        string label = shuffle ? "Shuffle" : "Repeat";
        if (mode == "status") return before.DescribeModes();

        string desired, current, desiredLabel;
        if (shuffle)
        {
            if (before.ShuffleEnabled is not bool enabled)
                throw new SpotifyException("Shuffle state is unavailable on the selected device. Start Spotify playback first.");
            current = enabled ? "true" : "false";
            desired = (mode is null ? !enabled : mode == "on") ? "true" : "false";
            desiredLabel = SpotifyPlayback.ShuffleLabel(desired == "true");
        }
        else
        {
            if (before.RepeatMode is not ("off" or "context" or "track"))
                throw new SpotifyException("Repeat state is unavailable on the selected device. Start Spotify playback first.");
            current = before.RepeatMode;
            desired = mode ?? (current switch { "off" => "context", "context" => "track", _ => "off" });
            desiredLabel = SpotifyPlayback.RepeatLabel(desired);
        }
        if (desired == current) return before.DescribeModes();

        string endpoint = shuffle ? "shuffle" : "repeat";
        Check();
        using (var response = await SendAsync(HttpMethod.Put,
            $"me/player/{endpoint}?state={desired}&device_id=" + Uri.EscapeDataString(deviceId), null, ct, Check))
        { }

        // A 204 acknowledges the request, not necessarily an already updated
        // playback snapshot. Read back once; no polling or repeated writes.
        try
        {
            Check();
            var after = await GetPlaybackAsync(ct, deviceId);
            Check();
            bool confirmed = shuffle ? after.ShuffleEnabled == (desired == "true") : after.RepeatMode == desired;
            if (confirmed) return after.DescribeModes();
        }
        catch (Exception ex) when (ex is SpotifyException or HttpRequestException or OperationCanceledException or JsonException)
        {
            Log($"Playback mode readback unavailable: {ex.GetType().Name}.");
        }
        return $"{label}: {desiredLabel} requested (Spotify accepted; current state not yet confirmed). Use /nowplaying or status to check.";
    }

    // Only recover from an explicitly rejected device command (404). Do not
    // retry timeouts, rate limits, permission errors, or a failed search.
    internal async Task<SpotifyDevice> ExecuteWithDeviceRecoveryAsync(SpotifyDevice target,
        Func<SpotifyDevice, CancellationToken, Task> send,
        Action<List<SpotifyDevice>, SpotifyDevice?> applyDevices, CancellationToken ct)
    {
        try
        {
            await send(target, ct);
            return target;
        }
        catch (SpotifyException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log("Selected device rejected the command (404); rediscovering once.");
            // Drop the rejected selection even if discovery itself fails.
            applyDevices([], null);
            var fresh = await GetDevicesAsync(ct);
            ct.ThrowIfCancellationRequested();
            // The server explicitly rejected this ID. Do not reuse it, even
            // if the device list is temporarily stale.
            fresh.RemoveAll(x => x.Id == target.Id);
            var replacement = SpotifyDeviceSelection.Resolve(fresh, target);
            applyDevices(fresh, replacement);
            if (replacement is null)
                throw new SpotifyException("The selected Spotify device is not available yet. Start playback in the web player or choose a device.", HttpStatusCode.NotFound);
            Log("Retrying rejected device command once on the updated device ID.");
            try
            {
                await send(replacement, ct);
                return replacement;
            }
            catch (SpotifyException retryError) when (retryError.StatusCode == HttpStatusCode.NotFound)
            {
                fresh.RemoveAll(x => x.Id == replacement.Id);
                applyDevices(fresh, null);
                throw;
            }
        }
    }

    // GET /me needs no extra scopes for the display name. Do not retain or
    // log email, account identifiers, subscription details or raw profile JSON.
    internal async Task<string?> GetAccountDisplayNameAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "me", null, ct);
        using var json = await ReadJsonAsync(response, ct);
        string? name = String(json.RootElement, "display_name");
        Log($"Authorized Spotify account display name={Field(name)}.");
        return name;
    }

    internal async Task<SpotifyPlayback> GetPlaybackAsync(CancellationToken ct, string? expectedDeviceId = null,
        bool ignoreOtherDevice = false, bool logPlayback = true)
    {
        using var response = await SendAsync(HttpMethod.Get, "me/player", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            if (logPlayback) Log("Current playback: no active playback (204).");
            return SpotifyPlayback.Empty;
        }
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        if (logPlayback) Log($"Current playback: is_playing={Flag(root, "is_playing")}; " +
            (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("device", out var device) &&
                device.ValueKind == JsonValueKind.Object ? DescribeDevice(device) : "no device returned") + ".");
        if (expectedDeviceId is not null &&
            (!root.TryGetProperty("device", out var activeDevice) ||
             String(activeDevice, "id") != expectedDeviceId))
        {
            if (ignoreOtherDevice) return SpotifyPlayback.Empty;
            throw new SpotifyException("The current track belongs to another Spotify Connect device. Select the intended device and start playback there.");
        }
        var track = root.TryGetProperty("item", out var item) ? ParseTrack(item) : null;
        // Preserve the reported playback flag even for non-track/unknown media.
        // Metadata consumers still clear the Discord display when Track is null.
        bool? shuffle = root.TryGetProperty("shuffle_state", out var shuffleState) ? shuffleState.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => null
        } : null;
        string? repeat = String(root, "repeat_state");
        if (repeat is not ("off" or "context" or "track")) repeat = null;
        return new(track, True(root, "is_playing"), NonNegativeInt(root, "progress_ms"),
            track is null ? null : NonNegativeInt(item, "duration_ms"), shuffle, repeat);
    }

    private static SpotifyTrack? ParseTrack(JsonElement item)
    {
        string? uri = String(item, "uri");
        if (uri is null || !uri.StartsWith("spotify:track:", StringComparison.Ordinal)) return null;
        string artists = item.TryGetProperty("artists", out var array) && array.ValueKind == JsonValueKind.Array
            ? string.Join(", ", array.EnumerateArray().Select(x => String(x, "name")).Where(x => !string.IsNullOrEmpty(x)))
            : "";
        return new(uri, String(item, "name") ?? "Unknown track", artists);
    }

    private static int? NonNegativeInt(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number >= 0 ? number : null;

    private static string? String(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool True(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}
