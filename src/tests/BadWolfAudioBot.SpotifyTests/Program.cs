using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BadWolfAudioBot.Spotify;
using BadWolfAudioBot;
using Microsoft.Data.Sqlite;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

static HttpResponseMessage Reply(HttpStatusCode code, string? json = null) =>
    new(code) { Content = new StringContent(json ?? "", Encoding.UTF8, "application/json") };

const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
Check(SpotifyOAuth.CreateChallenge(verifier) == challenge, "RFC 7636 PKCE challenge");
string auth = SpotifyOAuth.BuildAuthorizeUrl("test-client", verifier, "test-state");
Check(auth.Contains("code_challenge=" + challenge) && auth.Contains("code_challenge_method=S256") &&
      auth.Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A8765%2Fcallback") &&
      !auth.Contains("client_secret") && !auth.Contains(verifier), "authorization URL contains only public PKCE challenge");
Check(auth.Contains("show_dialog=true"), "explicit Connect requests a fresh OAuth consent dialog");
Check(auth.Contains("playlist-read-private") && auth.Contains("playlist-modify-private") &&
    auth.Contains("playlist-modify-public") && auth.Contains("user-library-read") && auth.Contains("user-library-modify"),
    "OAuth requests playlist and Liked Songs permissions");
Check(SpotifyOAuth.ParseCallback("GET /callback?code=abc%2Bdef&state=state HTTP/1.1", "state")?["code"] == "abc+def", "callback decodes code");
Check(SpotifyOAuth.ParseCallback("GET /callback?code=abc&state=wrong HTTP/1.1", "state") is null, "reject wrong OAuth state");
Check(SpotifyOAuth.ParseCallback("GET /callback?code=abc&state=state&state=other HTTP/1.1", "state") is null, "reject duplicate callback fields");
Check(SpotifyOAuth.ParseCallback("GET /favicon.ico HTTP/1.1", "state") is null, "reject unrelated callback");
Check(SpotifyOAuth.ParseCallback("GET /callback?error=access_denied&state=state HTTP/1.1", "state")?["error"] == "access_denied", "parse declined authorization");

var handler = new QueueHandler();
using var http = new HttpClient(handler);
string? saved = null;
var diagnosticMessages = new List<string>();
var api = new SpotifyApi(http, "test-client", null, token => saved = token, diagnosticMessages.Add);
handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (request, body) =>
{
    Check(body.Contains("grant_type=authorization_code") && body.Contains("code_verifier=" + verifier) &&
        body.Contains("client_id=test-client") && !body.Contains("client_secret"), "PKCE code exchange");
    return Reply(HttpStatusCode.OK, """{"access_token":"access1","refresh_token":"refresh1","expires_in":3600,"scope":"user-read-playback-state user-modify-playback-state"}""");
});
await api.ExchangeCodeAsync(new AuthorizationGrant("test-code", verifier), default);
Check(api.HasSession && saved == "refresh1", "refresh token saved after authorization");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", (r,b) =>
{
    Check(r.Headers.Authorization?.Parameter == "access1", "bearer header");
    return Reply(HttpStatusCode.OK, """{"devices":[{"id":"device1","name":"Desktop","is_active":true},{"id":"restricted","name":"Restricted","is_restricted":true},{"id":null,"name":"Unavailable"}]}""");
});
var devices = await api.GetDevicesAsync(default);
Check(devices.Count == 1 && devices[0].Id == "device1" && devices[0].Active, "filter uncontrollable devices");
api.LogRefreshState(true, null);
api.LogSelection(devices[0]);
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me", (r,b) =>
    Reply(HttpStatusCode.OK, """{"display_name":"Second account","email":"private-email@example.invalid","account_id":"private-account-identifier"}"""));
Check(await api.GetAccountDisplayNameAsync(default) == "Second account", "identify authorized account without extra scopes");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
    Reply(HttpStatusCode.OK, """{"is_playing":true,"device":{"id":"device1","name":"Desktop","is_active":true,"is_restricted":false}}"""));
Check((await api.GetPlaybackAsync(default)).Playing, "current device diagnostics");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", (r,b) =>
    Reply(HttpStatusCode.OK, """{"devices":[]}"""));
Check((await api.GetDevicesAsync(default)).Count == 0, "empty server device list");
string messages = string.Join("\n", diagnosticMessages);
Check(messages.Contains("GET /v1/me/player/devices: HTTP 200") &&
    messages.Contains("Devices returned by Spotify: 3") && messages.Contains("excluded: restricted") &&
    messages.Contains("excluded: missing ID") && messages.Contains("Controllable devices after filtering: 1") &&
    messages.Contains("Devices returned by Spotify: 0") && messages.Contains("Device selection: name="),
    "log server device count, filter decisions and selection");
Check(messages.Contains("OAuth granted requested scopes: user-read-playback-state user-modify-playback-state") &&
    messages.Contains("Second account") && messages.Contains("Current playback: is_playing=true"),
    "log actual granted scopes, authorized account and current device");
Check(!new[] { "access1", "refresh1", "test-client", "test-code", verifier,
    "private-email@example.invalid", "private-account-identifier" }.Any(messages.Contains),
    "diagnostics exclude tokens, OAuth credentials and unrelated profile fields");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/search?type=track&limit=1&q=Song%20%26%20Artist", (r,b) =>
    Reply(HttpStatusCode.OK, """{"tracks":{"items":[{"uri":"spotify:track:first","name":"First","artists":[{"name":"Artist"}]},{"uri":"spotify:track:second","name":"Second"}]}}"""));
var track = await api.SearchFirstAsync("Song & Artist", default);
Check(track?.Uri == "spotify:track:first" && track.Label == "First — Artist", "first search result only");
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=device1", (r,b) =>
{
    using var json = JsonDocument.Parse(b);
    Check(json.RootElement.GetProperty("uris")[0].GetString() == "spotify:track:first", "play correct first result on selected device");
    return Reply(HttpStatusCode.NoContent);
});
await api.PlayAsync(track!, devices[0].Id, default);
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/search?type=track&limit=1&q=Missing", (r,b) =>
    Reply(HttpStatusCode.OK, """{"tracks":{"items":[]}}"""));
Check(await api.SearchFirstAsync("Missing", default) is null, "no search results");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/search?type=track&limit=1&q=Unavailable", (r,b) =>
    Reply(HttpStatusCode.OK, """{"tracks":{"items":[{"uri":"spotify:track:unavailable","name":"Unavailable","is_playable":false}]}}"""));
try { await api.SearchFirstAsync("Unavailable", default); throw new Exception("Unplayable result accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("not playable"), "unplayable first result rejected"); }

// Use synthetic IDs and fake HTTP responses; do not contact Spotify.
const string linkedId = "0123456789ABCDEFGHIJKL";
const string linkedUri = "spotify:track:" + linkedId;
const string linkedUrl = "https://open.spotify.com/track/" + linkedId;
Check(SpotifyTrackLink.TryGetTrackId(linkedUrl + "?si=example", out var fromLink) && fromLink == linkedId &&
    SpotifyTrackLink.TryGetTrackId("https://open.spotify.com/intl-it/track/" + linkedId, out var fromIntl) && fromIntl == linkedId &&
    SpotifyTrackLink.TryGetTrackId(linkedUri, out var fromUri) && fromUri == linkedId &&
    SpotifyTrackLink.TryGetTrackId("open.spotify.com/track/" + linkedId, out var fromBare) && fromBare == linkedId,
    "direct Spotify links and URIs resolve the exact track ID");
foreach (string invalidLink in new[] {
    "https://example.invalid/track/" + linkedId,
    "https://open.spotify.com.example.invalid/track/" + linkedId,
    "https://open.spotify.com/album/" + linkedId,
    "https://open.spotify.com/track/short",
    "https://spotify.link/example",
    "spotify:playlist:" + linkedId })
{
    try { await api.ResolveTrackAsync(invalidLink, default); throw new Exception("Invalid link accepted"); }
    catch (SpotifyException ex) { Check(ex.Message.Contains("direct Spotify track link"), "reject unsupported link without network access"); }
}
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/tracks/" + linkedId, (r,b) =>
    Reply(HttpStatusCode.OK, """{"uri":"spotify:track:0123456789ABCDEFGHIJKL","name":"Linked track","artists":[{"name":"Artist"}]}"""));
var linkedTrack = await api.ResolveTrackAsync(linkedUrl + "?si=example", default);
Check(linkedTrack?.Uri == linkedUri && linkedTrack.Label == "Linked track — Artist", "link uses track endpoint, not search");
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=device1", (r,b) =>
{
    using var json = JsonDocument.Parse(b);
    Check(json.RootElement.GetProperty("uris")[0].GetString() == linkedUri, "play exact linked URI");
    return Reply(HttpStatusCode.NoContent);
});
await api.PlayAsync(linkedTrack!, "device1", default);
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/tracks/" + linkedId, (r,b) => Reply(HttpStatusCode.NotFound));
try { await api.ResolveTrackAsync(linkedUri, default); throw new Exception("Missing track accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("track was not found"), "missing link gives track error"); }
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
    Reply(HttpStatusCode.OK, """{"is_playing":true,"progress_ms":97000,"device":{"id":"device1"},"item":{"uri":"spotify:track:0123456789ABCDEFGHIJKL","name":"Current track","duration_ms":272000,"artists":[{"name":"Artist"}]}}"""));
var playing = await api.GetPlaybackAsync(default, "device1");
Check(playing.Track?.Uri == linkedUri && playing.ProgressMs == 97000 && playing.DurationMs == 272000,
    "read actual current track and progress on selected device");
Check(playing.Nickname == "Artist — Current track" && playing.Activity == playing.Nickname &&
    playing.Describe().Contains("01:37 / 04:32"), "artist-first display and accurate progress");
Check((playing with { Playing = false }).Activity == "Paused: Artist — Current track" &&
    (playing with { Playing = false }).Describe().Contains("Paused"), "paused playback is identified");
Check((playing with { ProgressMs = null }).Describe().Contains("unavailable") &&
    (playing with { DurationMs = 0 }).Describe().Contains("unavailable") &&
    (playing with { ProgressMs = 999999 }).Describe().Contains("04:32 / 04:32"),
    "unknown or out-of-range progress is handled");
string longName = SpotifyPlayback.LimitText(new string('a', 30) + "🎵🎵", 32);
Check(longName.Length <= 32 && !longName.Any(char.IsSurrogate) && longName.EndsWith("…"),
    "nickname truncation never splits an emoji");
Check(SpotifyPlayback.LimitText("Artist\n — Track", 32) == "Artist — Track",
    "nickname is a single line");
// Read actual playback state before any mode change and verify it once afterwards.
const string modeDevice = "device1";
const string playbackUrl = "https://api.spotify.com/v1/me/player";
void ModeSnapshot(bool shuffle, string repeat, string device = modeDevice)
{
    handler.Add(HttpMethod.Get, playbackUrl, (r,b) => Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new
    {
        is_playing = true, device = new { id = device }, shuffle_state = shuffle, repeat_state = repeat
    })));
}
void ModeWrite(string endpoint, string state, HttpStatusCode response = HttpStatusCode.NoContent)
{
    handler.Add(HttpMethod.Put, playbackUrl + "/" + endpoint + "?state=" + state + "&device_id=" + modeDevice, (r,b) =>
    {
        Check(b == "", "mode API uses explicit state and device ID, no request body");
        return Reply(response);
    });
}
Task<string> Mode(bool shuffle, string? mode = null, Action? check = null) =>
    api.ChangePlaybackModeAsync(modeDevice, shuffle, mode, check ?? (() => { }), default);
ModeSnapshot(false, "off");
ModeWrite("shuffle", "true");
ModeSnapshot(true, "off");
Check((await Mode(true)).Contains("Shuffle: On | Repeat: Off"), "shuffle toggles actual state and confirms readback");
ModeSnapshot(true, "context");
ModeWrite("shuffle", "false");
ModeSnapshot(false, "context");
Check((await Mode(true, "off")).Contains("Shuffle: Off | Repeat: Playlist / album"), "explicit shuffle off preserves actual repeat mode");
ModeSnapshot(false, "context");
Check((await Mode(true, "off")).Contains("Shuffle: Off"), "explicit current shuffle setting avoids a redundant write");
ModeSnapshot(true, "off");
ModeWrite("repeat", "context");
ModeSnapshot(true, "context");
Check((await Mode(false)).Contains("Repeat: Playlist / album"), "cycle repeat off to context");
ModeSnapshot(true, "context");
ModeWrite("repeat", "track");
ModeSnapshot(true, "track");
Check((await Mode(false)).Contains("Repeat: Track"), "cycle repeat context to track");
ModeSnapshot(false, "track");
ModeWrite("repeat", "off");
ModeSnapshot(false, "off");
Check((await Mode(false)).Contains("Repeat: Off"), "cycle repeat track to off");
ModeSnapshot(false, "off");
ModeWrite("repeat", "track");
ModeSnapshot(false, "track");
Check((await Mode(false, "track")).Contains("Repeat: Track"), "explicit repeat track setting");
ModeSnapshot(true, "track");
Check((await Mode(false, "status")).Contains("Shuffle: On | Repeat: Track"), "status reads actual modes without writing");
ModeSnapshot(false, "off");
ModeWrite("shuffle", "true");
ModeSnapshot(false, "off");
Check((await Mode(true, "on")).Contains("not yet confirmed"), "stale Spotify readback never claims the new mode is confirmed");
ModeSnapshot(false, "off");
ModeWrite("repeat", "context");
handler.Add(HttpMethod.Get, playbackUrl, (r,b) => Reply(HttpStatusCode.TooManyRequests));
Check((await Mode(false)).Contains("not yet confirmed"), "readback rate limit never retries an accepted mode change");
handler.Add(HttpMethod.Get, playbackUrl, (r,b) => Reply(HttpStatusCode.OK,
    """{"is_playing":true,"device":{"id":"device1"},"shuffle_state":null,"repeat_state":"unexpected"}"""));
try { await Mode(true); throw new Exception("Unknown shuffle accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("Shuffle state is unavailable"), "unknown shuffle cannot be toggled"); }
handler.Add(HttpMethod.Get, playbackUrl, (r,b) => Reply(HttpStatusCode.NoContent));
try { await Mode(false); throw new Exception("Unknown repeat accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("Repeat state is unavailable"), "no active playback cannot be cycled"); }
ModeSnapshot(true, "track", "another-device");
try { await Mode(true); throw new Exception("Wrong device accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("another Spotify Connect device"), "mode command never affects an unrelated active device"); }
bool modeAllowed = true;
handler.Add(HttpMethod.Get, playbackUrl, (r,b) =>
{
    modeAllowed = false;
    return Reply(HttpStatusCode.OK, """{"device":{"id":"device1"},"shuffle_state":false,"repeat_state":"off"}""");
});
try
{
    await Mode(true, "on", () => { if (!modeAllowed) throw new SpotifyException("Permission revoked"); });
    throw new Exception("Revoked mode command accepted");
}
catch (SpotifyException ex) { Check(ex.Message.Contains("Permission revoked"), "revocation during mode lookup prevents any write"); }
Check(handler.Remaining == 0, "mode commands use only expected endpoints and never replay a toggle");

string musicDirectory = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.MusicTests", Guid.NewGuid().ToString("N"));
try
{
    var store = new DiscordMusicStore(Path.Combine(musicDirectory, "music.db"));
    var caller = new DiscordRequestIdentity(ulong.MaxValue, 22, 33, 44, "alice", "Alice");
    var other = caller with { InteractionId = 2, UserId = 45, Username = "bob" };
    Check(store.BeginRequest(caller, "Alice's requested track") && !store.BeginRequest(caller, "duplicate"),
        "persist play request once per Discord interaction");
    store.CompleteRequest(caller.InteractionId, new PlayRequestOutcome { Track = playing.Track, Status = "accepted" });
    Check(store.BeginRequest(other, "no matching track"), "persist second user request independently");
    store.CompleteRequest(other.InteractionId, new PlayRequestOutcome { Status = "not_found" });
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = store.DatabasePath, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT interaction_id, user_id, username, query, track_uri, status, requested_at_utc, completed_at_utc FROM play_requests ORDER BY user_id";
        using var rows = cmd.ExecuteReader();
        Check(rows.Read() && rows.GetString(0) == ulong.MaxValue.ToString() &&
            rows.GetString(1) == "44" && rows.GetString(2) == "alice" &&
            rows.GetString(3) == "Alice's requested track" && rows.GetString(4) == linkedUri &&
            rows.GetString(5) == "accepted" && DateTimeOffset.Parse(rows.GetString(6)).Offset == TimeSpan.Zero &&
            !rows.IsDBNull(7), "SQLite retains full request identity, query, resolved track and UTC timestamps");
        Check(rows.Read() && rows.GetString(1) == "45" && rows.IsDBNull(4) &&
            rows.GetString(5) == "not_found" && !rows.Read(), "SQLite persists unsuccessful requests without a fabricated track");
    }

    const string p1 = "1111111111111111111111", p2 = "2222222222222222222222",
        p3 = "3333333333333333333333", p4 = "4444444444444444444444";
    const string root = "https://api.spotify.com/v1/";
    string PlaylistItems(string id, int offset = 0) => root + "playlists/" + id + "/items?limit=50&offset=" + offset;
    string PlaylistWrite(string id) => root + "playlists/" + id + "/items";
    object Row(string id, string name, string? description = null, string owner = "owner-A") =>
        new { id, name, description, owner = new { id = owner } };
    void Profile(string account = "account-A", string owner = "owner-A") =>
        handler.Add(HttpMethod.Get, root + "me", (r,b) => Reply(HttpStatusCode.OK,
            JsonSerializer.Serialize(new { account_id = account, id = owner })));
    void ListPage(int offset, string? next, params object[] rows) =>
        handler.Add(HttpMethod.Get, root + "me/playlists?limit=50&offset=" + offset, (r,b) =>
            Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { items = rows, next })));
    void Items(string id, bool contains, int offset = 0, string? next = null) =>
        handler.Add(HttpMethod.Get, PlaylistItems(id, offset), (r,b) =>
            Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                items = contains ? new[] { new { item = new { uri = linkedUri } } } : Array.Empty<object>(),
                next
            })));
    void Create(string id, string expectedName, string userKey) =>
        handler.Add(HttpMethod.Post, root + "me/playlists", (r,b) =>
        {
            using var json = JsonDocument.Parse(b);
            Check(json.RootElement.GetProperty("name").GetString() == expectedName &&
                !json.RootElement.GetProperty("public").GetBoolean() &&
                json.RootElement.GetProperty("description").GetString() == "BadWolfAudioBot Discord user: " + userKey,
                "create private playlist with caller display name and stable marker");
            return Reply(HttpStatusCode.Created, JsonSerializer.Serialize(new { id }));
        });
    void Add(string id) =>
        handler.Add(HttpMethod.Post, PlaylistWrite(id), (r,b) =>
        {
            using var json = JsonDocument.Parse(b);
            Check(json.RootElement.GetProperty("uris")[0].GetString() == linkedUri, "add exact current catalog track URI");
            return Reply(HttpStatusCode.Created);
        });
    void Remove(string id) =>
        handler.Add(HttpMethod.Delete, PlaylistWrite(id), (r,b) =>
        {
            using var json = JsonDocument.Parse(b);
            Check(json.RootElement.GetProperty("items")[0].GetProperty("uri").GetString() == linkedUri,
                "remove only requested track URI using current /items endpoint");
            return Reply(HttpStatusCode.OK);
        });
    Task<string> Change(DiscordRequestIdentity user, bool add, Action? check = null) =>
        api.ChangePersonalPlaylistAsync(store, user, playing.Track!, add, check ?? (() => { }), default);

    Profile(); ListPage(0, null);
    Check((await Change(caller, false)).Contains("No playlist exists"), "unlike never creates a missing playlist");

    Profile(); ListPage(0, null, Row(p3, "Alice", owner: "not-owner"));
    Create(p1, "Alice", caller.UserKey); Items(p1, false); Add(p1);
    Check((await Change(caller, true)).Contains("Added to playlist 'Alice'"), "like creates the correct owned playlist");
    Check(new DiscordMusicStore(store.DatabasePath).GetPlaylistBindings("account-A")[caller.UserKey] == p1,
        "playlist identity survives database reopening");

    Profile(); ListPage(0, "next", Row(p3, "Alice", owner: "not-owner"));
    ListPage(50, null, Row(p1, "Alice", "BadWolfAudioBot Discord user: 44"));
    Items(p1, false, 0, "next"); Items(p1, true, 50);
    Check((await Change(caller with { DisplayName = "Renamed" }, true)).Contains("Already in playlist"),
        "pagination, duplicate prevention and nickname changes retain the same playlist");

    Profile(); ListPage(0, null, Row(p1, "Alice", "BadWolfAudioBot Discord user: 44"));
    Create(p2, "Alice", other.UserKey); Items(p2, false); Add(p2);
    Check((await Change(other, true)).Contains("Added") &&
        store.GetPlaylistBindings("account-A")[other.UserKey] == p2, "same display name cannot modify another user's playlist");

    Profile(); ListPage(0, null, Row(p1, "Alice"), Row(p2, "Alice"));
    Items(p1, true); Remove(p1);
    Check((await Change(caller, false)).Contains("Removed from playlist 'Alice'"),
        "unlike removes current track from mapped playlist only");
    Profile(); ListPage(0, null, Row(p1, "Alice"), Row(p2, "Alice")); Items(p1, false);
    Check((await Change(caller, false)).Contains("Not in playlist"), "repeat unlike does not issue another write");

    var third = caller with { UserId = 46, DisplayName = "Charlie" };
    Profile(); ListPage(0, null, Row(p3, "Charlie"));
    Items(p3, false); Add(p3);
    Check((await Change(third, true)).Contains("Added") && store.GetPlaylistBindings("account-A")[third.UserKey] == p3,
        "adopt a unique, owned, unclaimed existing playlist without creating a duplicate");

    Profile("account-B", "owner-B");
    ListPage(0, null, Row(p1, "Alice"), Row(p4, "Alice", owner: "owner-B"));
    Items(p4, true); Remove(p4);
    Check((await Change(caller, false)).Contains("Removed") &&
        store.GetPlaylistBindings("account-B")[caller.UserKey] == p4 &&
        store.GetPlaylistBindings("account-A")[caller.UserKey] == p1, "bindings are scoped to immutable Spotify account IDs");

    bool allowed = true;
    Profile(); ListPage(0, null, Row(p1, "Alice"));
    handler.Add(HttpMethod.Get, PlaylistItems(p1), (r,b) =>
    {
        allowed = false;
        return Reply(HttpStatusCode.OK, """{"items":[],"next":null}""");
    });
    try
    {
        await Change(caller, true, () => { if (!allowed) throw new SpotifyException("Permission revoked"); });
        throw new Exception("Revoked permission accepted");
    }
    catch (SpotifyException ex) { Check(ex.Message.Contains("Permission revoked"), "permission revocation during playlist lookup prevents write"); }

    Profile(); handler.Add(HttpMethod.Get, root + "me/playlists?limit=50&offset=0", (r,b) => Reply(HttpStatusCode.Forbidden));
    try { await Change(caller, true); throw new Exception("Missing playlist permission accepted"); }
    catch (SpotifyException ex) { Check(ex.Message.Contains("playlist-modify-private"), "playlist permission failure requests renewed OAuth consent"); }
    Check(handler.Remaining == 0, "playlist requests never use the Liked Songs endpoint");

    Task<SpotifyPlaylist?> Personal(DiscordRequestIdentity user) =>
        api.ResolvePersonalPlaylistAsync(store, user, () => { }, default);
    Task<SpotifyPlaylist?> Named(string name) =>
        api.ResolveNamedPlaylistAsync(name, () => { }, default);
    void SearchPlaylists(string query, params object?[] rows) =>
        handler.Add(HttpMethod.Get, root + "search?type=playlist,album&limit=10&q=" + Uri.EscapeDataString(query),
            (r,b) => Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                playlists = new { items = rows, next = (string?)null },
                albums = new { items = Array.Empty<object>(), next = (string?)null }
            })));
    void PlayContext(string id, string type = "playlist") =>
        handler.Add(HttpMethod.Put, root + "me/player/play?device_id=device1", (r,b) =>
        {
            using var json = JsonDocument.Parse(b);
            var body = json.RootElement;
            Check(body.GetProperty("context_uri").GetString() == $"spotify:{type}:" + id &&
                body.GetProperty("offset").GetProperty("position").GetInt32() == 0 &&
                body.GetProperty("position_ms").GetInt32() == 0 && !body.TryGetProperty("uris", out _),
                "play full playlist context from the beginning, not an enumerated list of tracks");
            return Reply(HttpStatusCode.NoContent);
        });

    Profile(); ListPage(0, null, Row(p1, "Alice"), Row(p2, "Alice"));
    var ownPlaylist = await Personal(caller with { DisplayName = "Renamed" });
    Check(ownPlaylist?.Id == p1, "own playlist playback uses the stable bound user ID after rename");
    PlayContext(p1); await api.PlayPlaylistAsync(ownPlaylist!, "device1", default);
    Profile(); ListPage(0, null, Row(p1, "Alice"), Row(p2, "Alice"));
    var mentionedPlaylist = await Personal(other);
    Check(mentionedPlaylist?.Id == p2, "mentioned user with identical display name resolves their own binding");
    PlayContext(p2); await api.PlayPlaylistAsync(mentionedPlaylist!, "device1", default);
    Profile(); ListPage(0, null, Row(p1, "Alice"), Row(p2, "Alice"));
    Check(await Personal(caller with { UserId = 999 }) is null,
        "missing personal playlist never creates a playlist or falls back to another member");

    ListPage(0, "next", Row(p1, "Classic Rock Live"));
    ListPage(50, null, Row(p4, "Classic Rock", owner: "public-owner"));
    var followed = await Named("  classic rock  ");
    Check(followed?.Id == p4 && followed.OwnerId == "public-owner", "exact library name wins over partial match, including followed playlists");
    PlayContext(p4); await api.PlayPlaylistAsync(followed!, "device1", default);

    ListPage(0, null);
    SearchPlaylists("Public Rock", null, Row(p3, "Public Rock Live", owner: "public-owner"),
        Row(p4, "Public Rock", owner: "public-owner"));
    var publicPlaylist = await Named("Public Rock");
    Check(publicPlaylist?.Id == p4, "public catalog search ignores null results and prefers an exact name");
    PlayContext(p4); await api.PlayPlaylistAsync(publicPlaylist!, "device1", default);

    ListPage(0, null, Row(p1, "Rock Mix"), Row(p2, "Rock Mix"));
    try { await Named("Rock Mix"); throw new Exception("Ambiguous name accepted"); }
    catch (SpotifyPlaylistChoiceException ex)
    {
        Check(ex.Candidates.Select(p => p.Id).SequenceEqual(new[] { p1, p2 }) &&
            ex.Message.Contains("1. Rock Mix") && ex.Message.Contains("2. Rock Mix") &&
            ex.Message.Contains("Several matching playlists") &&
            ex.Message.Contains("https://open.spotify.com/playlist/" + p1) &&
            ex.Message.Contains("https://open.spotify.com/playlist/" + p2), "ambiguous library name returns exact links instead of guessing");
    }

    ListPage(0, null);
    SearchPlaylists("No Match", Row(p4, "Unrelated"));
    Check(await Named("No Match") is null, "unrelated catalog result is not played");

    object Album(string id, string name, string artist, string date = "1979-11-30") =>
        new { id, name, artists = new[] { new { name = artist } }, total_tracks = 26, release_date = date };
    void SearchContexts(string query, object?[] playlists, object?[] albums, bool albumOnly = false) =>
        handler.Add(HttpMethod.Get, root + "search?type=" + (albumOnly ? "album" : "playlist,album") +
            "&limit=10&q=" + Uri.EscapeDataString(query), (r,b) => Reply(HttpStatusCode.OK,
                JsonSerializer.Serialize(new
                {
                    playlists = new { items = playlists },
                    albums = new { items = albums }
                })));

    ListPage(0, null);
    SearchContexts("The Wall", [Row(p3, "The Wall tribute")], [null, Album(p4, "The Wall", "Pink Floyd")]);
    var album = await Named("The Wall");
    Check(album?.Kind == SpotifyContextKind.Album && album.OwnerName == "Pink Floyd" &&
        album.TotalItems == 26 && album.Link == "https://open.spotify.com/album/" + p4,
        "an exact album match wins over an unrelated partial playlist name");
    PlayContext(p4, "album"); await api.PlayPlaylistAsync(album!, "device1", default);

    ListPage(0, null);
    SearchContexts("The Wall", [Row(p4, "The Wall")], [Album(p4, "The Wall", "Pink Floyd")]);
    try { await Named("The Wall"); throw new Exception("Mixed result was selected automatically"); }
    catch (SpotifyPlaylistChoiceException ex)
    {
        Check(ex.Candidates.Count == 2 && ex.Candidates[0].Kind == SpotifyContextKind.Playlist &&
            ex.Candidates[1].Kind == SpotifyContextKind.Album &&
            ex.Message.Contains("[playlist]") && ex.Message.Contains("[album]") &&
            ex.Message.Contains("Pink Floyd (1979)") &&
            ex.Message.Contains("https://open.spotify.com/album/" + p4),
            "mixed playlist and album matches preserve typed IDs, artist, year and exact links");
    }

    SearchContexts("album:The Wall artist:Pink Floyd", [], [
        Album(p1, "The Wall", "Other Artist"), Album(p4, "The Wall", "Pink Floyd")], albumOnly: true);
    var artistAlbum = await Named("album: Pink Floyd - The Wall");
    Check(artistAlbum?.Uri == "spotify:album:" + p4, "explicit album search disambiguates by artist");
    ListPage(0, null);
    SearchContexts("Pink Floyd - The Wall", [], [
        Album(p1, "The Wall", "Other Artist"), Album(p4, "The Wall", "Pink Floyd")]);
    Check((await Named("Pink Floyd - The Wall"))?.Uri == "spotify:album:" + p4,
        "artist and album title also work without the explicit album prefix");
    SearchContexts("The Wall", [], [Album(p1, "The Wall", "Other Artist"), Album(p4, "The Wall", "Pink Floyd")], albumOnly: true);
    try { await Named("album:The Wall"); throw new Exception("Ambiguous album was selected automatically"); }
    catch (SpotifyPlaylistChoiceException ex)
    {
        Check(ex.Candidates.All(x => x.Kind == SpotifyContextKind.Album) &&
            ex.Message.Contains("Several matching albums"), "multiple album editions return choices");
    }

    string albumLink = "https://open.spotify.com/intl-it/album/" + p4 + "?si=example";
    Check(SpotifyTrackLink.TryGetAlbumId(albumLink, out var fromAlbumLink) && fromAlbumLink == p4 &&
        SpotifyTrackLink.TryGetAlbumId("spotify:album:" + p4, out var fromAlbumUri) && fromAlbumUri == p4 &&
        !SpotifyTrackLink.TryGetTrackId(albumLink, out _) &&
        !SpotifyTrackLink.TryGetPlaylistId(albumLink, out _) &&
        !SpotifyTrackLink.TryGetAlbumId("https://open.spotify.com.evil.example/album/" + p4, out _),
        "album links are validated without confusing Telegram track or playlist links");
    handler.Add(HttpMethod.Get, root + "albums/" + p4, (r,b) =>
        Reply(HttpStatusCode.OK, JsonSerializer.Serialize(Album(p4, "The Wall", "Pink Floyd"))));
    var linkedAlbum = await Named(albumLink);
    Check(linkedAlbum?.Uri == "spotify:album:" + p4, "direct album link bypasses search");
    PlayContext(p4, "album"); await api.PlayPlaylistAsync(linkedAlbum!, "device1", default);
    try
    {
        await api.PlayPlaylistAsync(linkedAlbum! with { TotalItems = 0 }, "device1", default);
        throw new Exception("Empty album accepted");
    }
    catch (SpotifyException ex) { Check(ex.Message.Contains("is empty"), "empty album does not start playback"); }
    Check(handler.Remaining == 0, "album resolution and playback do not read tracks or modify playlists");

    string playlistLink = "https://open.spotify.com/intl-it/playlist/" + p3 + "?si=example";
    Check(SpotifyTrackLink.TryGetPlaylistId(playlistLink, out var fromPlaylistLink) && fromPlaylistLink == p3 &&
        SpotifyTrackLink.TryGetPlaylistId("spotify:playlist:" + p3, out var fromPlaylistUri) && fromPlaylistUri == p3 &&
        !SpotifyTrackLink.TryGetPlaylistId("https://open.spotify.com/track/" + p3, out _) &&
        !SpotifyTrackLink.TryGetPlaylistId("https://open.spotify.com.evil.example/playlist/" + p3, out _),
        "playlist links/URIs are validated and isolated from track links");
    handler.Add(HttpMethod.Get, root + "playlists/" + p3, (r,b) =>
        Reply(HttpStatusCode.OK, JsonSerializer.Serialize(Row(p3, "Linked playlist", owner: "public-owner"))));
    var linkedPlaylist = await Named(playlistLink);
    Check(linkedPlaylist?.Id == p3, "direct playlist link resolves exact ID without search");
    PlayContext(p3); await api.PlayPlaylistAsync(linkedPlaylist!, "device1", default);
    try
    {
        await api.PlayPlaylistAsync(linkedPlaylist! with { TotalItems = 0 }, "device1", default);
        throw new Exception("Empty playlist accepted");
    }
    catch (SpotifyException ex) { Check(ex.Message.Contains("is empty"), "empty playlist is rejected before playback"); }
    try
    {
        await api.PlayPlaylistAsync(linkedPlaylist!, "device1", default,
            () => throw new SpotifyException("Permission revoked"));
        throw new Exception("Revoked playlist playback accepted");
    }
    catch (SpotifyException ex) { Check(ex.Message.Contains("Permission revoked"), "playlist playback rechecks permission immediately before API write"); }
    Check(handler.Remaining == 0, "playlist playback never enumerates public playlist contents or modifies playlists");

    // Reproduce the distinct HTTP 403 stages of /playlist without exposing
    // arbitrary response content or trying a different playlist/device.
    handler.Add(HttpMethod.Get, root + "me/playlists?limit=50&offset=0", (r,b) =>
        Reply(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Insufficient client scope"}}"""));
    try { await Named("Best Ukranian Music"); throw new Exception("Missing library scope accepted"); }
    catch (SpotifyException ex)
    {
        Check(ex.StatusCode == HttpStatusCode.Forbidden && ex.Message.Contains("GET /v1/me/playlists") &&
            ex.Message.Contains("playlist-read-private") && ex.Message.Contains("Forget account"),
            "playlist library 403 identifies missing consent and renewal steps");
    }

    ListPage(0, null);
    handler.Add(HttpMethod.Get, root + "search?type=playlist,album&limit=10&q=Public%20Rock", (r,b) =>
        Reply(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"private response contents"}}"""));
    try { await Named("Public Rock"); throw new Exception("Forbidden search accepted"); }
    catch (SpotifyException ex)
    {
        Check(ex.Message.Contains("GET /v1/search") && ex.Message.Contains("catalog search") &&
            !ex.Message.Contains("private response contents"), "catalog 403 identifies its stage without echoing raw response");
    }

    handler.Add(HttpMethod.Get, root + "playlists/" + p3, (r,b) =>
        Reply(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Forbidden"}}"""));
    try { await Named(playlistLink); throw new Exception("Forbidden metadata accepted"); }
    catch (SpotifyException ex)
    {
        Check(ex.Message.Contains("GET /v1/playlists/{id}") && ex.Message.Contains("metadata") &&
            !ex.Message.Contains(p3), "playlist metadata refusal is distinct from item enumeration");
    }

    handler.Add(HttpMethod.Put, root + "me/player/play?device_id=device1", (r,b) =>
        Reply(HttpStatusCode.Forbidden, """{"error":{"status":403,"reason":"RESTRICTION_VIOLATED","message":"private response contents"}}"""));
    try { await api.PlayPlaylistAsync(publicPlaylist!, "device1", default); throw new Exception("Forbidden playback accepted"); }
    catch (SpotifyException ex)
    {
        Check(ex.StatusCode == HttpStatusCode.Forbidden && ex.Message.Contains("PUT /v1/me/player/play") &&
            ex.Message.Contains("playback or content restriction") && !ex.Message.Contains("private response contents"),
            "playlist playback restriction is distinguished from search or library errors");
    }
    Check(handler.Remaining == 0, "403 responses do not trigger alternative playback or retries");

    // Exercise the migration on a database with the original 0.4.0 development schema.
    string legacyPath = Path.Combine(musicDirectory, "legacy.db");
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyPath, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE play_requests (
                interaction_id TEXT PRIMARY KEY NOT NULL, requested_at_utc TEXT NOT NULL, completed_at_utc TEXT,
                guild_id TEXT NOT NULL, channel_id TEXT NOT NULL, user_id TEXT NOT NULL, username TEXT NOT NULL,
                display_name TEXT NOT NULL, query TEXT NOT NULL, track_uri TEXT, track_name TEXT, artists TEXT, status TEXT NOT NULL
            );
            INSERT INTO play_requests(interaction_id, requested_at_utc, guild_id, channel_id, user_id,
                username, display_name, query, track_uri, status)
            VALUES ('1','2026-01-01T00:00:00Z','2','3','44','alice','Alice','old song','spotify:track:old','accepted');
            CREATE TABLE playlist_bindings (
                spotify_account_id TEXT NOT NULL, discord_user_id TEXT NOT NULL, playlist_id TEXT NOT NULL,
                PRIMARY KEY (spotify_account_id, discord_user_id), UNIQUE (spotify_account_id, playlist_id)
            );
            INSERT INTO playlist_bindings VALUES ('account-A','44','1111111111111111111111');
            """;
        cmd.ExecuteNonQuery();
    }
    var migrated = new DiscordMusicStore(legacyPath);
    Check(migrated.BeginRequest(other, "<@44>", "playlist"), "legacy database migrates in place");
    migrated.CompleteRequest(other.InteractionId, new PlayRequestOutcome { Playlist = ownPlaylist, Status = "accepted" });
    Check(migrated.GetPlaylistBindings("account-A")[caller.UserKey] == p1, "migration preserves existing playlist bindings");
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyPath, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT request_kind, track_uri, playlist_uri, playlist_name, query FROM play_requests ORDER BY interaction_id";
        using var rows = cmd.ExecuteReader();
        Check(rows.Read() && rows.GetString(0) == "track" && rows.GetString(1) == "spotify:track:old" && rows.IsDBNull(2),
            "legacy track history remains intact and typed");
        Check(rows.Read() && rows.GetString(0) == "playlist" && rows.IsDBNull(1) &&
            rows.GetString(2) == "spotify:playlist:" + p1 && rows.GetString(3) == "Alice" &&
            rows.GetString(4) == "<@44>" && !rows.Read(), "playlist launch history records context URI and original mention, not a fabricated song");
    }
}
finally { if (Directory.Exists(musicDirectory)) Directory.Delete(musicDirectory, true); }
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
    Reply(HttpStatusCode.OK, """{"is_playing":true,"device":{"id":"other-device"},"item":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}}"""));
try { await api.GetPlaybackAsync(default, "device1"); throw new Exception("Wrong device accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("another Spotify Connect device"), "do not like track from another device"); }
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
    Reply(HttpStatusCode.OK, """{"is_playing":true,"device":{"id":"other-device"},"item":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}}"""));
Check((await api.GetPlaybackAsync(default, "device1", ignoreOtherDevice: true)).Track is null,
    "passive presence never publishes another device's track");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) => Reply(HttpStatusCode.NoContent));
Check((await api.GetPlaybackAsync(default, "device1")).Track is null, "no current track is safe");
Check(handler.Remaining == 0, "track and playlist requests use expected endpoints only");

var restored = new SpotifyApi(http, "test-client", saved, token => saved = token, diagnosticMessages.Add);
handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (r,b) =>
{
    Check(b.Contains("grant_type=refresh_token") && b.Contains("refresh_token=refresh1") &&
          b.Contains("client_id=test-client") && !b.Contains("client_secret"), "restore session with refresh token");
    return Reply(HttpStatusCode.OK, """{"access_token":"access2","refresh_token":"refresh2","expires_in":3600}""");
});
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
{
    Check(r.Headers.Authorization?.Parameter == "access2", "use refreshed access token");
    return Reply(HttpStatusCode.NoContent);
});
Check((await restored.GetPlaybackAsync(default)).Track is null && saved == "refresh2", "persist rotated refresh token");
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) => Reply(HttpStatusCode.Unauthorized));
handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (r,b) =>
    Reply(HttpStatusCode.OK, """{"access_token":"access3","expires_in":3600}"""));
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
{
    Check(r.Headers.Authorization?.Parameter == "access3", "retry unauthorized request once with refreshed token");
    return Reply(HttpStatusCode.OK, """{"is_playing":true,"item":{"uri":"spotify:track:first","name":"First","artists":[{"name":"Artist"}]}}""");
});
var state = await restored.GetPlaybackAsync(default);
Check(state.Playing && state.Track?.Name == "First" && saved == "refresh2", "refresh without rotation preserves refresh token");
handler.Add(HttpMethod.Post, "https://api.spotify.com/v1/me/player/next?device_id=device1", (r,b) => Reply(HttpStatusCode.NoContent));
await restored.ControlAsync(PlaybackCommand.Next, "device1", default);
int transportChecks = 0;
handler.Add(HttpMethod.Post, "https://api.spotify.com/v1/me/player/next?device_id=device1", (r,b) => Reply(HttpStatusCode.Unauthorized));
handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (r,b) =>
    Reply(HttpStatusCode.OK, """{"access_token":"access4","expires_in":3600}"""));
try
{
    await restored.ControlAsync(PlaybackCommand.Next, "device1", default, () =>
    {
        if (++transportChecks == 2) throw new SpotifyException("Permission revoked");
    });
    throw new Exception("Stale transport command retried");
}
catch (SpotifyException ex)
{
    Check(ex.Message.Contains("Permission revoked") && transportChecks == 2,
        "transport checks access again after OAuth refresh before retrying HTTP write");
}
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player", (r,b) =>
    Reply(HttpStatusCode.TooManyRequests, """{"error":{"reason":"QUOTA_EXCEEDED"}}"""));
try { await restored.GetPlaybackAsync(default); throw new Exception("Rate limit not reported"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("quota exceeded") && ex.StatusCode == HttpStatusCode.TooManyRequests &&
    ex.RetryAfter >= TimeSpan.FromMinutes(10), "no automatic retries on quota limit; expose monitor backoff"); }
var expired = new SpotifyApi(http, "test-client", "expired-refresh", token => saved = token);
handler.Add(HttpMethod.Post, "https://accounts.spotify.com/api/token", (r,b) =>
    Reply(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
try { await expired.GetDevicesAsync(default); throw new Exception("Expired grant accepted"); }
catch (SpotifyException ex) { Check(ex.Message.Contains("expired") && !expired.HasSession && saved is null, "expired grant requires authorization again"); }
Check(handler.Remaining == 0, "all expected HTTP requests consumed");
messages = string.Join("\n", diagnosticMessages);
Check(messages.Contains("HTTP 401") && messages.Contains("attempt=2") &&
    messages.Contains("HTTP 429") && messages.Contains("quota exceeded") &&
    messages.Contains("OAuth granted scopes: not included"), "log retry, quota and omitted scopes");
Check(!new[] { "Song & Artist", "Song%20%26%20Artist", "access2", "refresh2", "access3" }.Any(messages.Contains),
    "HTTP diagnostics exclude search parameters and refreshed credentials");

// Reloaded Connect sessions may have a different device ID.
var oldEdge = new SpotifyDevice("old-edge", "Web Player (Microsoft Edge)", false, "computer");
var newEdge = new SpotifyDevice("new-edge", oldEdge.Name, false, "computer");
var phone = new SpotifyDevice("phone", "Phone", true, "smartphone");
Check(SpotifyDeviceSelection.Resolve([newEdge, phone], oldEdge) == newEdge, "restore unique browser after ID rotation, even inactive");
Check(SpotifyDeviceSelection.Resolve([oldEdge, newEdge], oldEdge) == oldEdge, "keep still-valid exact ID");
Check(SpotifyDeviceSelection.Resolve([newEdge, newEdge with { Id = "ambiguous-edge" }, phone], oldEdge) is null,
    "do not guess between duplicate browser names");
Check(SpotifyDeviceSelection.Resolve([phone], oldEdge) is null, "never substitute unrelated active device");
Check(SpotifyDeviceSelection.Resolve([newEdge], null) == newEdge, "single inactive device selected by default");
Check(SpotifyDeviceSelection.Resolve([newEdge, phone], null) == phone, "unique active device selected by default");
Check(SpotifyDeviceSelection.Resolve([], oldEdge) is null, "empty list retains no visible selection");

List<SpotifyDevice>? recoveredList = null;
SpotifyDevice? recoveredSelection = null;
void ApplyRecovered(List<SpotifyDevice> list, SpotifyDevice? selection)
{
    recoveredList = list;
    recoveredSelection = selection;
}
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=old-edge", (r,b) => Reply(HttpStatusCode.NotFound));
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", (r,b) =>
    Reply(HttpStatusCode.OK, """{"devices":[{"id":"old-edge","name":"Web Player (Microsoft Edge)","type":"computer"},{"id":"new-edge","name":"Web Player (Microsoft Edge)","type":"computer"}]}"""));
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=new-edge", (r,b) => Reply(HttpStatusCode.NoContent));
var recovered = await api.ExecuteWithDeviceRecoveryAsync(oldEdge,
    (device, ct) => api.PlayAsync(track!, device.Id, ct), ApplyRecovered, default);
Check(recovered.Id == "new-edge" && recoveredSelection == recovered &&
    recoveredList!.All(x => x.Id != "old-edge"), "404 refreshes once and retries matching new device ID");
handler.Add(HttpMethod.Post, "https://api.spotify.com/v1/me/player/next?device_id=old-edge", (r,b) => Reply(HttpStatusCode.NotFound));
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", (r,b) =>
    Reply(HttpStatusCode.OK, """{"devices":[{"id":"phone","name":"Phone","type":"smartphone","is_active":true}]}"""));
try
{
    await api.ExecuteWithDeviceRecoveryAsync(oldEdge,
        (device, ct) => api.ControlAsync(PlaybackCommand.Next, device.Id, ct), ApplyRecovered, default);
    throw new Exception("Unrelated replacement accepted");
}
catch (SpotifyException ex) { Check(ex.StatusCode == HttpStatusCode.NotFound && recoveredSelection is null, "404 does not redirect command to unrelated device"); }
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/pause?device_id=old-edge", (r,b) => Reply(HttpStatusCode.TooManyRequests));
try
{
    await api.ExecuteWithDeviceRecoveryAsync(oldEdge,
        (device, ct) => api.ControlAsync(PlaybackCommand.Pause, device.Id, ct), ApplyRecovered, default);
    throw new Exception("Rate limit not reported");
}
catch (SpotifyException ex) { Check(ex.Message.Contains("rate limit"), "rate limit does not trigger discovery or replay"); }
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=old-edge", (r,b) => Reply(HttpStatusCode.NotFound));
handler.Add(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", (r,b) =>
    Reply(HttpStatusCode.OK, """{"devices":[{"id":"new-edge","name":"Web Player (Microsoft Edge)","type":"computer"}]}"""));
handler.Add(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play?device_id=new-edge", (r,b) => Reply(HttpStatusCode.NotFound));
try
{
    await api.ExecuteWithDeviceRecoveryAsync(oldEdge,
        (device, ct) => api.ControlAsync(PlaybackCommand.Resume, device.Id, ct), ApplyRecovered, default);
    throw new Exception("Second 404 swallowed");
}
catch (SpotifyException ex) { Check(ex.StatusCode == HttpStatusCode.NotFound && recoveredSelection is null && recoveredList!.Count == 0,
    "second 404 clears stale selection without further retries"); }
Check(handler.Remaining == 0, "bounded recovery request sequences");

if (OperatingSystem.IsWindows())
{
    string dir = Path.Combine(Path.GetTempPath(), "BadWolfSpotifyController.Tests", Guid.NewGuid().ToString("N"));
    try
    {
        string path = Path.Combine(dir, "settings.json");
        var store = new SettingsStore(path);
        string fake = "not-a-real-spotify-token-" + Guid.NewGuid().ToString("N");
        store.Save(new ControllerSettings { ClientId = "test-client", ProtectedRefreshToken = SettingsStore.Protect(fake), DarkTheme = true,
            PreferredDeviceId = "old-edge", PreferredDeviceName = "Web Player (Microsoft Edge)", PreferredDeviceType = "computer" });
        Check(!File.ReadAllText(path).Contains(fake, StringComparison.Ordinal), "refresh token encrypted at rest");
        var loaded = store.Load();
        Check(SettingsStore.Unprotect(loaded.ProtectedRefreshToken) == fake && loaded.DarkTheme, "restore DPAPI credential and theme");
        Check(loaded.PreferredDeviceId == "old-edge" && loaded.PreferredDeviceName == "Web Player (Microsoft Edge)" &&
            loaded.PreferredDeviceType == "computer", "remember Connect device identity");
        store.Save(loaded with { ProtectedRefreshToken = null, PreferredDeviceId = null, PreferredDeviceName = null, PreferredDeviceType = null });
        Check(SettingsStore.Unprotect(store.Load().ProtectedRefreshToken) is null, "forget saved Spotify credential");
    }
    finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
}
await TelegramTests.RunAsync();
Console.WriteLine("All Spotify controller tests passed.");

internal sealed class QueueHandler : HttpMessageHandler
{
    private readonly Queue<(HttpMethod Method, string Url, Func<HttpRequestMessage,string,HttpResponseMessage> Respond)> requests = new();
    public int Remaining => requests.Count;
    public void Add(HttpMethod method, string url, Func<HttpRequestMessage,string,HttpResponseMessage> respond) =>
        requests.Enqueue((method, url, respond));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (requests.Count == 0) throw new Exception("Unexpected API request");
        var expected = requests.Dequeue();
        if (expected.Method != request.Method || expected.Url != request.RequestUri?.AbsoluteUri)
            throw new Exception("Unexpected API endpoint or method");
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        return expected.Respond(request, body);
    }
}
