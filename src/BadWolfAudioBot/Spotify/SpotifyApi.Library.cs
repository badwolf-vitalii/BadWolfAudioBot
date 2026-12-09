using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

internal sealed record SavedTrackResult(SpotifyTrack Track, bool AlreadySaved)
{
    internal string Message => (AlreadySaved ? "Already in Liked Songs: " : "Added to Liked Songs: ") + Track.ArtistFirstLabel;
}

internal sealed partial class SpotifyApi
{
    internal static bool IsLikedSongsName(string? name) =>
        string.Equals(name?.Trim(), "Liked Songs", StringComparison.OrdinalIgnoreCase);

    // Liked Songs is not a playlist context in the official Web API.
    // Read every saved-track page and hand Spotify the ordered playable URIs.
    // Never create a mirror playlist, modify the library, or silently truncate.
    internal async Task<IReadOnlyList<string>> ReadLikedSongsAsync(Action check, CancellationToken ct)
    {
        const int limit = 50;
        var tracks = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int offset = 0; offset <= 100000; offset += limit)
        {
            ct.ThrowIfCancellationRequested();
            check();
            using var response = await SendAsync(HttpMethod.Get,
                $"me/tracks?limit={limit}&offset={offset}", null, ct, check);
            using var json = await ReadJsonAsync(response, ct);
            check();
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array || !root.TryGetProperty("next", out var next))
                throw new SpotifyException("Spotify returned an invalid Liked Songs page. Playback was not changed.");
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("track", out var track) ||
                    track.ValueKind != JsonValueKind.Object || True(track, "is_local") ||
                    (track.TryGetProperty("is_playable", out var playable) && playable.ValueKind == JsonValueKind.False))
                    continue;
                string? uri = String(track, "uri");
                if (uri is not null && uri.StartsWith("spotify:track:", StringComparison.Ordinal) &&
                    SpotifyTrackLink.IsTrackId(uri["spotify:track:".Length..]) && seen.Add(uri))
                    tracks.Add(uri);
            }
            if (next.ValueKind == JsonValueKind.Null) return tracks;
            if (next.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(next.GetString()) || items.GetArrayLength() == 0)
                throw new SpotifyException("Spotify returned incomplete Liked Songs pagination. Playback was not changed.");
        }
        throw new SpotifyException("Liked Songs is too large to load safely. Playback was not changed.");
    }

    internal async Task PlayLikedSongsAsync(IReadOnlyList<string> tracks, string deviceId,
        CancellationToken ct, Action check)
    {
        if (tracks.Count == 0) throw new SpotifyException("Liked Songs contains no playable tracks.");
        using var response = await SendAsync(HttpMethod.Put,
            "me/player/play?device_id=" + Uri.EscapeDataString(deviceId),
            new { uris = tracks }, ct, check);
    }

    // All callers share SpotifyPanel's serialized operation gate. Do not use
    // playback resolution or a device: saving is an independent library action.
    internal async Task<SavedTrackResult> SaveLikedTrackAsync(string id, CancellationToken ct)
    {
        if (!SpotifyTrackLink.IsTrackId(id))
            throw new SpotifyException("Send a valid Spotify track link.");
        SpotifyTrack track;
        try
        {
            using var response = await SendAsync(HttpMethod.Get, "tracks/" + id, null, ct);
            using var json = await ReadJsonAsync(response, ct);
            track = ParseTrack(json.RootElement) ?? throw new SpotifyException("Spotify returned invalid track information.");
            // Spotify may relink metadata for a market; the submitted ID is the
            // library target, never a search result or the current track.
            track = track with { Uri = "spotify:track:" + id };
        }
        catch (SpotifyException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SpotifyException("The linked Spotify track was not found.");
        }

        string uris = "?uris=" + Uri.EscapeDataString(track.Uri);
        try
        {
            using var contains = await SendAsync(HttpMethod.Get, "me/library/contains" + uris, null, ct);
            using var saved = await ReadJsonAsync(contains, ct);
            if (saved.RootElement.ValueKind != JsonValueKind.Array ||
                saved.RootElement.GetArrayLength() != 1 ||
                saved.RootElement[0].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new SpotifyException("Spotify returned an invalid Liked Songs membership response.");
            if (saved.RootElement[0].GetBoolean()) return new(track, true);

            ct.ThrowIfCancellationRequested();
            using var added = await SendAsync(HttpMethod.Put, "me/library" + uris, null, ct);
            return new(track, false);
        }
        catch (SpotifyException ex)
        {
            // Existing exception messages are sanitized by SpotifyApi; include
            // the known track in the reply without echoing any raw HTTP body.
            throw new SpotifyException(track.ArtistFirstLabel + ": " + ex.Message, ex.StatusCode, ex.RetryAfter);
        }
    }
}
