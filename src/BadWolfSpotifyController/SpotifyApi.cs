using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BadWolfSpotifyController;

internal sealed class SpotifyException(string message) : Exception(message) { }

internal sealed record SpotifyDevice(string Id, string Name, bool Active)
{
    public string Label => Active ? Name + " (active)" : Name;
}

internal sealed record SpotifyTrack(string Uri, string Name, string Artists)
{
    public string Label => string.IsNullOrEmpty(Artists) ? Name : $"{Name} — {Artists}";
}

internal enum PlaybackCommand { Resume, Pause, Previous, Next }

// Only the official Spotify APIs. No audio capture, Discord integration or DRM handling.
internal sealed class SpotifyApi
{
    private readonly HttpClient http;
    private readonly string clientId;
    private readonly Action<string?> saveRefreshToken;
    private string? refreshToken;
    private string? accessToken;
    private DateTimeOffset expiresAt;

    internal SpotifyApi(HttpClient http, string clientId, string? refreshToken, Action<string?> saveRefreshToken)
    {
        this.http = http;
        this.clientId = clientId;
        this.refreshToken = refreshToken;
        this.saveRefreshToken = saveRefreshToken;
    }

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
        using var content = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync("https://accounts.spotify.com/api/token", content, ct);
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        if (!response.IsSuccessStatusCode)
        {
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
    }

    internal void Forget()
    {
        saveRefreshToken(null);
        accessToken = refreshToken = null;
        expiresAt = default;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (accessToken is null || DateTimeOffset.UtcNow.AddSeconds(60) >= expiresAt)
            await RefreshAsync(ct);
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, "https://api.spotify.com/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null) request.Content = JsonContent.Create(body);
            var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return response;
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                await RefreshAsync(ct);
                continue;
            }
            using (response)
                throw await ResponseErrorAsync(response, ct);
        }
    }

    private static async Task<SpotifyException> ResponseErrorAsync(HttpResponseMessage response, CancellationToken ct, JsonDocument? parsed = null)
    {
        switch ((int)response.StatusCode)
        {
            case 400: return new SpotifyException("Spotify rejected the request. Check the Client ID, redirect URI and selected track.");
            case 401: return new SpotifyException("Spotify authorization failed. Forget the account and connect again.");
            case 403: return new SpotifyException("Spotify refused access. Check Premium, the app allowlist, granted permissions and device restrictions.");
            case 404: return new SpotifyException("Spotify device is unavailable. Open Spotify, then refresh the device list.");
            case 429:
                JsonDocument? own = null;
                try
                {
                    var json = parsed ?? (own = await ReadJsonAsync(response, ct));
                    string? reason = String(json.RootElement, "reason");
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error))
                        reason ??= String(error, "reason");
                    if (reason == "QUOTA_EXCEEDED")
                        return new SpotifyException("Spotify development quota exceeded. Try again when the quota resets.");
                }
                catch (JsonException) { }
                finally { own?.Dispose(); }
                string retry = response.Headers.RetryAfter?.Delta is TimeSpan delay
                    ? $" Retry after {Math.Ceiling(delay.TotalSeconds)} seconds." : " Try again later.";
                return new SpotifyException("Spotify rate limit reached." + retry);
            default: return new SpotifyException($"Spotify returned HTTP {(int)response.StatusCode}.");
        }
    }

    internal async Task<List<SpotifyDevice>> GetDevicesAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "me/player/devices", null, ct);
        using var json = await ReadJsonAsync(response, ct);
        var result = new List<SpotifyDevice>();
        if (json.RootElement.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
            foreach (var device in devices.EnumerateArray())
            {
                string? id = String(device, "id");
                if (string.IsNullOrEmpty(id) || True(device, "is_restricted")) continue;
                result.Add(new(id, String(device, "name") ?? "Spotify device", True(device, "is_active")));
            }
        return result;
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

    internal async Task ControlAsync(PlaybackCommand command, string deviceId, CancellationToken ct)
    {
        var (method, endpoint) = command switch
        {
            PlaybackCommand.Resume => (HttpMethod.Put, "play"),
            PlaybackCommand.Pause => (HttpMethod.Put, "pause"),
            PlaybackCommand.Previous => (HttpMethod.Post, "previous"),
            PlaybackCommand.Next => (HttpMethod.Post, "next"),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        using var response = await SendAsync(method, $"me/player/{endpoint}?device_id=" + Uri.EscapeDataString(deviceId), null, ct);
    }

    internal async Task<(SpotifyTrack? Track, bool Playing)> GetPlaybackAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "me/player", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return (null, false);
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        var track = root.TryGetProperty("item", out var item) ? ParseTrack(item) : null;
        return (track, True(root, "is_playing"));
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

    private static string? String(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool True(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}
