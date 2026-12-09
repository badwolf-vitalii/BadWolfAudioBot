using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

internal sealed partial class SpotifyApi
{
    private const string PlaylistMarker = "BadWolfAudioBot Discord user: ";
    private sealed record Playlist(string Id, string Name, string? Description);

    // All operations share SpotifyPanel's existing operation gate. Only playlists
    // owned by the authorized account are eligible, never followed/collaborative
    // playlists belonging to another Spotify user.
    internal async Task<string> ChangePersonalPlaylistAsync(DiscordMusicStore store,
        DiscordRequestIdentity caller, SpotifyTrack track, bool add, Action checkAllowed, CancellationToken ct)
    {
        if (!SpotifyTrackLink.TryGetTrackId(track.Uri, out _) ||
            !track.Uri.StartsWith("spotify:track:", StringComparison.Ordinal))
            throw new SpotifyException("Only a Spotify catalog track can be added to or removed from a playlist.");

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            checkAllowed();
        }

        try
        {
            Check();
            using var profileResponse = await SendAsync(HttpMethod.Get, "me", null, ct);
            using var profile = await ReadJsonAsync(profileResponse, ct);
            string? accountId = String(profile.RootElement, "account_id");
            string? ownerId = String(profile.RootElement, "id");
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(ownerId))
                throw new SpotifyException("Spotify did not return a verified account identity. Reconnect Spotify before managing playlists.");

            Check();
            var bindings = store.GetPlaylistBindings(accountId);
            bindings.TryGetValue(caller.UserKey, out string? mappedId);
            string marker = PlaylistMarker + caller.UserKey;
            string name = SpotifyPlayback.LimitText(
                string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName, 100);
            bool Unclaimed(Playlist p) => !bindings.Any(x => x.Key != caller.UserKey && x.Value == p.Id);
            bool NotAnotherUsersMarker(Playlist p) =>
                p.Description?.StartsWith(PlaylistMarker, StringComparison.Ordinal) != true || p.Description == marker;

            var owned = await ReadOwnedPlaylistsAsync(ownerId, Check, ct);
            Check();
            Playlist? playlist = owned.FirstOrDefault(p => p.Id == mappedId && Unclaimed(p) && NotAnotherUsersMarker(p));
            if (playlist is null)
            {
                var marked = owned.Where(p => p.Description == marker && Unclaimed(p)).ToList();
                if (marked.Count > 1)
                    throw new SpotifyException("More than one playlist is marked for your Discord user. Resolve the duplicate playlists in Spotify.");
                playlist = marked.SingleOrDefault();
            }

            // Adopt an existing, uniquely named, unclaimed owned playlist. If
            // there is ambiguity, never guess which existing list to modify.
            if (playlist is null)
            {
                var named = owned.Where(p => Unclaimed(p) &&
                    p.Description?.StartsWith(PlaylistMarker, StringComparison.Ordinal) != true &&
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (named.Count == 1) playlist = named[0];
                else if (!add && named.Count > 1)
                    return $"Multiple playlists named '{name}' exist; none was modified.";
            }

            if (playlist is null)
            {
                if (!add) return $"No playlist exists for '{name}'. Nothing to remove.";
                Check();
                using var created = await SendAsync(HttpMethod.Post, "me/playlists",
                    new { name, @public = false, description = marker }, ct, Check);
                using var json = await ReadJsonAsync(created, ct);
                string? id = String(json.RootElement, "id");
                if (!ValidPlaylistId(id)) throw new SpotifyException("Spotify did not return a valid playlist ID.");
                playlist = new Playlist(id!, name, marker);
            }

            // Bind before altering the playlist contents. If storage is not
            // available, fail closed instead of risking another user's list.
            Check();
            store.BindPlaylist(accountId, caller.UserKey, playlist.Id);
            bool contains = await PlaylistContainsAsync(playlist.Id, track.Uri, Check, ct);
            Check();
            if (add == contains)
                return add ? $"Already in playlist '{playlist.Name}': {track.Label}" :
                    $"Not in playlist '{playlist.Name}': {track.Label}";

            string path = "playlists/" + Uri.EscapeDataString(playlist.Id) + "/items";
            if (add)
            {
                using var response = await SendAsync(HttpMethod.Post, path, new { uris = new[] { track.Uri } }, ct, Check);
                return $"Added to playlist '{playlist.Name}': {track.Label}";
            }
            else
            {
                using var response = await SendAsync(HttpMethod.Delete, path,
                    new { items = new[] { new { uri = track.Uri } } }, ct, Check);
                return $"Removed from playlist '{playlist.Name}': {track.Label}";
            }
        }
        catch (SpotifyException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new SpotifyException("Spotify refused playlist access. Forget account and Connect Spotify again to grant playlist-read-private, playlist-modify-private and playlist-modify-public. Check your Spotify app permissions if it still fails.", HttpStatusCode.Forbidden);
        }
    }

    private static bool ValidPlaylistId(string? id) =>
        id is not null && SpotifyTrackLink.IsTrackId(id);

    private static JsonElement PageItems(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
            throw new SpotifyException("Spotify returned an invalid playlist page. No playlist was changed.");
        return items;
    }

    private static bool HasNextPage(JsonElement root)
    {
        if (!root.TryGetProperty("next", out var next))
            throw new SpotifyException("Spotify returned incomplete playlist pagination. No playlist was changed.");
        return next.ValueKind switch
        {
            JsonValueKind.Null => false,
            JsonValueKind.String when !string.IsNullOrEmpty(next.GetString()) => true,
            _ => throw new SpotifyException("Spotify returned invalid playlist pagination.")
        };
    }

    private async Task<List<Playlist>> ReadOwnedPlaylistsAsync(string ownerId, Action check, CancellationToken ct)
    {
        var result = new List<Playlist>();
        const int limit = 50;
        // Never follow arbitrary URLs in a response. Reconstruct the next
        // offset using the known Spotify endpoint.
        for (int offset = 0; offset <= 100000; offset += limit)
        {
            check();
            using var response = await SendAsync(HttpMethod.Get, $"me/playlists?limit={limit}&offset={offset}", null, ct);
            using var json = await ReadJsonAsync(response, ct);
            var root = json.RootElement;
            foreach (var item in PageItems(root).EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("owner", out var owner) || String(owner, "id") != ownerId)
                    continue;
                string? id = String(item, "id");
                string? name = String(item, "name");
                if (ValidPlaylistId(id) && name is not null)
                    result.Add(new Playlist(id!, name, String(item, "description")));
            }
            if (!HasNextPage(root)) return result.DistinctBy(x => x.Id).ToList();
        }
        throw new SpotifyException("The Spotify playlist list is too large to verify safely.");
    }

    private async Task<bool> PlaylistContainsAsync(string playlistId, string uri, Action check, CancellationToken ct)
    {
        const int limit = 50;
        for (int offset = 0; offset <= 100000; offset += limit)
        {
            check();
            using var response = await SendAsync(HttpMethod.Get,
                $"playlists/{Uri.EscapeDataString(playlistId)}/items?limit={limit}&offset={offset}", null, ct);
            using var json = await ReadJsonAsync(response, ct);
            var root = json.RootElement;
            foreach (var entry in PageItems(root).EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                // Current /items responses use "item"; tolerate the deprecated
                // "track" response property when present for older clients.
                if (!entry.TryGetProperty("item", out var item) && !entry.TryGetProperty("track", out item)) continue;
                if (String(item, "uri") == uri) return true;
            }
            if (!HasNextPage(root)) return false;
        }
        throw new SpotifyException("The Spotify playlist is too large to verify safely.");
    }
}
