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
