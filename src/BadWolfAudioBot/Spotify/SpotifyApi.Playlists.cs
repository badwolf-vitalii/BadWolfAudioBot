using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

internal sealed record SpotifyPlaylist(string Id, string Name, string? Description,
    string? OwnerId = null, string? OwnerName = null, int? TotalItems = null)
{
    internal string Uri => "spotify:playlist:" + Id;
    internal string Link => "https://open.spotify.com/playlist/" + Id;
}

// Preserve structured candidates across the Spotify/Discord boundary.
internal sealed class SpotifyPlaylistChoiceException : SpotifyException
{
    internal IReadOnlyList<SpotifyPlaylist> Candidates { get; }

    internal SpotifyPlaylistChoiceException(IEnumerable<SpotifyPlaylist> candidates)
        : base("Several matching playlists found. Use /playlist name: with a Spotify playlist link:\n" +
            string.Join("\n", candidates.Take(5).Select((p, i) =>
                $"{i + 1}. {SpotifyPlayback.LimitText(p.Name, 90)}" +
                (string.IsNullOrWhiteSpace(p.OwnerName) ? "" : $" — {SpotifyPlayback.LimitText(p.OwnerName, 60)}") + $" — {p.Link}")))
    {
        Candidates = candidates.Take(5).ToArray();
    }
}

internal sealed partial class SpotifyApi
{
    private const string PlaylistMarker = "BadWolfAudioBot Discord user: ";

    // Personal playlists share the same identity and name matching rules for
    // both playback and edits. Playback never creates a playlist or changes a binding.
    private async Task<(SpotifyPlaylist? Playlist, string Name, string AccountId, bool Ambiguous)> FindPersonalPlaylistAsync(
        DiscordMusicStore store, DiscordRequestIdentity caller, Action check, CancellationToken ct)
    {
        check();
        using var profileResponse = await SendAsync(HttpMethod.Get, "me", null, ct);
        using var profile = await ReadJsonAsync(profileResponse, ct);
        string? accountId = String(profile.RootElement, "account_id");
        string? ownerId = String(profile.RootElement, "id");
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(ownerId))
            throw new SpotifyException("Spotify did not return a verified account identity. Reconnect Spotify before managing playlists.");

        check();
        var bindings = store.GetPlaylistBindings(accountId);
        bindings.TryGetValue(caller.UserKey, out string? mappedId);
        string marker = PlaylistMarker + caller.UserKey;
        string name = SpotifyPlayback.LimitText(
            string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName, 100);
        bool Unclaimed(SpotifyPlaylist p) => !bindings.Any(x => x.Key != caller.UserKey && x.Value == p.Id);
        bool NotAnotherUsersMarker(SpotifyPlaylist p) =>
            p.Description?.StartsWith(PlaylistMarker, StringComparison.Ordinal) != true || p.Description == marker;

        var owned = (await ReadAccountPlaylistsAsync(check, ct)).Where(p => p.OwnerId == ownerId).ToList();
        check();
        var playlist = owned.FirstOrDefault(p => p.Id == mappedId && Unclaimed(p) && NotAnotherUsersMarker(p));
        if (playlist is not null) return (playlist, name, accountId, false);

        var marked = owned.Where(p => p.Description == marker && Unclaimed(p)).ToList();
        if (marked.Count > 1)
            throw new SpotifyException("More than one playlist is marked for this Discord user. Resolve the duplicate playlists in Spotify.");
        if (marked.Count == 1) return (marked[0], name, accountId, false);

        var named = owned.Where(p => Unclaimed(p) &&
            p.Description?.StartsWith(PlaylistMarker, StringComparison.Ordinal) != true &&
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return (named.Count == 1 ? named[0] : null, name, accountId, named.Count > 1);
    }

    internal async Task<SpotifyPlaylist?> ResolvePersonalPlaylistAsync(DiscordMusicStore store,
        DiscordRequestIdentity member, Action check, CancellationToken ct)
    {
        var match = await FindPersonalPlaylistAsync(store, member, check, ct);
        if (match.Ambiguous)
            throw new SpotifyException($"Multiple playlists named '{match.Name}' exist. Use /playlist name: with an exact Spotify playlist link.");
        return match.Playlist;
    }

    private static SpotifyPlaylist? ParsePlaylist(JsonElement item)
    {
        string? id = String(item, "id");
        string? name = String(item, "name");
        if (!ValidPlaylistId(id) || string.IsNullOrWhiteSpace(name)) return null;
        string? ownerId = null, ownerName = null;
        if (item.TryGetProperty("owner", out var owner))
        {
            ownerId = String(owner, "id");
            ownerName = String(owner, "display_name");
        }
        int? total = null;
        if ((item.TryGetProperty("items", out var contents) || item.TryGetProperty("tracks", out contents)) &&
            contents.ValueKind == JsonValueKind.Object && contents.TryGetProperty("total", out var count) &&
            count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int n) && n >= 0)
            total = n;
        return new SpotifyPlaylist(id!, name, String(item, "description"), ownerId, ownerName, total);
    }

    private static SpotifyPlaylist? MatchPlaylistName(IEnumerable<SpotifyPlaylist> playlists, string name)
    {
        var candidates = playlists.DistinctBy(p => p.Id).ToList();
        var matches = candidates.Where(p => string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = candidates.Where(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count <= 1) return matches.SingleOrDefault();
        throw new SpotifyPlaylistChoiceException(matches);
    }

    internal async Task<SpotifyPlaylist?> ResolveNamedPlaylistAsync(string input, Action check, CancellationToken ct)
    {
        string name = input.Trim();
        check();
        if (SpotifyTrackLink.TryGetPlaylistId(name, out string id))
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, "playlists/" + Uri.EscapeDataString(id), null, ct);
                using var json = await ReadJsonAsync(response, ct);
                check();
                var exact = ParsePlaylist(json.RootElement);
                if (exact is null || exact.Id != id)
                    throw new SpotifyException("Spotify did not return the requested playlist.");
                return exact;
            }
            catch (SpotifyException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        }
        if (SpotifyTrackLink.LooksLikeLink(name))
            throw new SpotifyException("Enter a playlist name or a direct open.spotify.com/playlist link or playlist URI.");
        if (name.Length is 0 or > 250)
            throw new SpotifyException("Enter a playlist name of at most 250 characters.");

        // Prefer the account's own and followed playlists (including public
        // lists) over similarly named catalog results.
        var library = await ReadAccountPlaylistsAsync(check, ct);
        check();
        var match = MatchPlaylistName(library, name);
        if (match is not null) return match;

        // Development-mode Spotify API allows at most 10 search results per
        // page. Use the first ranked page and require an actual name match.
        // A failed library read must not silently fall back to a differently
        // owned public playlist with the same name.
        using var searchResponse = await SendAsync(HttpMethod.Get,
            "search?type=playlist&limit=10&q=" + Uri.EscapeDataString(name), null, ct, check);
        using var search = await ReadJsonAsync(searchResponse, ct);
        check();
        if (!search.RootElement.TryGetProperty("playlists", out var page))
            throw new SpotifyException("Spotify returned no valid playlist search response.");
        return MatchPlaylistName(PageItems(page).EnumerateArray().Select(ParsePlaylist).OfType<SpotifyPlaylist>(), name);
    }

    internal async Task PlayPlaylistAsync(SpotifyPlaylist playlist, string deviceId, CancellationToken ct,
        Action? beforeSend = null)
    {
        if (!ValidPlaylistId(playlist.Id))
            throw new SpotifyException("Invalid Spotify playlist ID.");
        if (playlist.TotalItems == 0)
            throw new SpotifyException($"Playlist '{playlist.Name}' is empty.");
        // Start the full Spotify context instead of fetching its tracks. The
        // current API restricts item enumeration for playlists we do not own.
        using var response = await SendAsync(HttpMethod.Put,
            "me/player/play?device_id=" + Uri.EscapeDataString(deviceId),
            new { context_uri = playlist.Uri, offset = new { position = 0 }, position_ms = 0 }, ct, beforeSend);
    }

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
            var match = await FindPersonalPlaylistAsync(store, caller, Check, ct);
            var (playlist, name, accountId, ambiguous) = match;
            string marker = PlaylistMarker + caller.UserKey;
            if (ambiguous && !add)
                return $"Multiple playlists named '{name}' exist; none was modified.";

            if (playlist is null)
            {
                if (!add) return $"No playlist exists for '{name}'. Nothing to remove.";
                Check();
                using var created = await SendAsync(HttpMethod.Post, "me/playlists",
                    new { name, @public = false, description = marker }, ct, Check);
                using var json = await ReadJsonAsync(created, ct);
                string? id = String(json.RootElement, "id");
                if (!ValidPlaylistId(id)) throw new SpotifyException("Spotify did not return a valid playlist ID.");
                playlist = new SpotifyPlaylist(id!, name, marker);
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
            throw new SpotifyException(ex.Message + " Playlist editing requires playlist-read-private, playlist-modify-private and playlist-modify-public.", HttpStatusCode.Forbidden);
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

    private async Task<List<SpotifyPlaylist>> ReadAccountPlaylistsAsync(Action check, CancellationToken ct)
    {
        var result = new List<SpotifyPlaylist>();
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
                var playlist = ParsePlaylist(item);
                if (playlist is not null) result.Add(playlist);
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
