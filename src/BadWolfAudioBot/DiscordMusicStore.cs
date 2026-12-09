using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using BadWolfAudioBot.Spotify;

namespace BadWolfAudioBot;

// Discord snowflakes are stored as decimal TEXT to preserve the full unsigned
// 64-bit identifier range; names are historical snapshots, not identity keys.
internal sealed record DiscordRequestIdentity(ulong InteractionId, ulong GuildId, ulong ChannelId,
    ulong UserId, string Username, string DisplayName)
{
    internal string UserKey => UserId.ToString(CultureInfo.InvariantCulture);
}

internal sealed class PlayRequestOutcome
{
    internal string Status { get; set; } = "rejected";
    internal SpotifyTrack? Track { get; set; }
    internal SpotifyPlaylist? Playlist { get; set; }
    internal string? CollectionName { get; set; }
}

internal sealed class DiscordMusicStore(string? databasePath = null)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BadWolfAudioBot", "music.db");

    internal string DatabasePath { get; } = databasePath ?? DefaultPath;

    internal static bool IsStorageError(Exception ex) =>
        ex is SqliteException or IOException or UnauthorizedAccessException;

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        try
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS play_requests (
                    interaction_id TEXT PRIMARY KEY NOT NULL,
                    requested_at_utc TEXT NOT NULL,
                    completed_at_utc TEXT,
                    guild_id TEXT NOT NULL,
                    channel_id TEXT NOT NULL,
                    user_id TEXT NOT NULL,
                    username TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    query TEXT NOT NULL,
                    track_uri TEXT,
                    track_name TEXT,
                    artists TEXT,
                    request_kind TEXT NOT NULL DEFAULT 'track',
                    playlist_uri TEXT,
                    playlist_name TEXT,
                    status TEXT NOT NULL CHECK (status IN
                        ('pending','accepted','not_found','rejected','failed','cancelled'))
                );
                CREATE INDEX IF NOT EXISTS ix_play_requests_user_time ON play_requests(user_id, requested_at_utc);
                CREATE INDEX IF NOT EXISTS ix_play_requests_guild_time ON play_requests(guild_id, requested_at_utc);
                CREATE TABLE IF NOT EXISTS playlist_bindings (
                    spotify_account_id TEXT NOT NULL,
                    discord_user_id TEXT NOT NULL,
                    playlist_id TEXT NOT NULL,
                    PRIMARY KEY (spotify_account_id, discord_user_id),
                    UNIQUE (spotify_account_id, playlist_id)
                );
                """;
            command.ExecuteNonQuery();
            // Upgrade existing 0.4.0 development databases without losing
            // history or playlist bindings. A transaction makes this atomic.
            command.CommandText = "PRAGMA table_info(play_requests);";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var rows = command.ExecuteReader())
                while (rows.Read()) columns.Add(rows.GetString(1));
            foreach (var (column, definition) in new[]
            {
                ("request_kind", "TEXT NOT NULL DEFAULT 'track'"),
                ("playlist_uri", "TEXT"),
                ("playlist_name", "TEXT")
            })
            {
                if (columns.Contains(column)) continue;
                command.CommandText = $"ALTER TABLE play_requests ADD COLUMN {column} {definition};";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static string Id(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    internal bool BeginRequest(DiscordRequestIdentity request, string query, string requestKind = "track")
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO play_requests(interaction_id, requested_at_utc, guild_id, channel_id,
                user_id, username, display_name, query, request_kind, status)
            VALUES ($id, $utc, $guild, $channel, $user, $username, $display, $query, $kind, 'pending')
            ON CONFLICT(interaction_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", Id(request.InteractionId));
        command.Parameters.AddWithValue("$utc", UtcNow());
        command.Parameters.AddWithValue("$guild", Id(request.GuildId));
        command.Parameters.AddWithValue("$channel", Id(request.ChannelId));
        command.Parameters.AddWithValue("$user", request.UserKey);
        command.Parameters.AddWithValue("$username", request.Username);
        command.Parameters.AddWithValue("$display", request.DisplayName);
        command.Parameters.AddWithValue("$query", query);
        command.Parameters.AddWithValue("$kind", requestKind);
        return command.ExecuteNonQuery() == 1;
    }

    internal void CompleteRequest(ulong interactionId, PlayRequestOutcome outcome)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE play_requests SET completed_at_utc = $utc, track_uri = $uri,
                track_name = $name, artists = $artists, status = $status,
                playlist_uri = $playlistUri, playlist_name = $playlistName
            WHERE interaction_id = $id AND status = 'pending';
            """;
        command.Parameters.AddWithValue("$id", Id(interactionId));
        command.Parameters.AddWithValue("$utc", UtcNow());
        command.Parameters.AddWithValue("$uri", (object?)outcome.Track?.Uri ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)outcome.Track?.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$artists", (object?)outcome.Track?.Artists ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", outcome.Status);
        command.Parameters.AddWithValue("$playlistUri", (object?)outcome.Playlist?.Uri ?? DBNull.Value);
        command.Parameters.AddWithValue("$playlistName", (object?)(outcome.Playlist?.Name ?? outcome.CollectionName) ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    internal Dictionary<string, string> GetPlaylistBindings(string accountId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT discord_user_id, playlist_id FROM playlist_bindings WHERE spotify_account_id = $account;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    internal void BindPlaylist(string accountId, string userKey, string playlistId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playlist_bindings(spotify_account_id, discord_user_id, playlist_id)
            VALUES ($account, $user, $playlist)
            ON CONFLICT(spotify_account_id, discord_user_id)
            DO UPDATE SET playlist_id = excluded.playlist_id;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$user", userKey);
        command.Parameters.AddWithValue("$playlist", playlistId);
        command.ExecuteNonQuery();
    }
}
