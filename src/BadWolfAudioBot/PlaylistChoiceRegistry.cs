using Discord;
using BadWolfAudioBot.Spotify;

namespace BadWolfAudioBot;

// Opaque, bounded, one-use capabilities tied to the requester and server.
// The Spotify/voice session guard is evaluated by the playback dispatcher,
// never on a gateway event thread.
internal sealed class PlaylistChoiceRegistry
{
    private const string Prefix = "bwplaylist:";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int Capacity = 128;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new();
    private readonly TimeProvider clock;

    private sealed record Entry(ulong UserId, ulong GuildId, DateTimeOffset ExpiresAt,
        PlaylistChoiceOffer Offer);

    internal PlaylistChoiceRegistry(TimeProvider? clock = null) =>
        this.clock = clock ?? TimeProvider.System;

    internal static bool IsChoiceButton(string? customId) =>
        customId?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static string ButtonId(string key, int index) => $"{Prefix}{key}:{index}";
    internal static string CancelId(string key) => Prefix + key + ":cancel";

    internal static MessageComponent BuildButtons(string key, int count)
    {
        if (count is < 2 or > 5) throw new ArgumentOutOfRangeException(nameof(count));
        var builder = new ComponentBuilder();
        for (int i = 0; i < count; i++)
            builder.WithButton($"Play #{i + 1}", ButtonId(key, i), ButtonStyle.Success, row: i / 5);
        builder.WithButton("Cancel", CancelId(key), ButtonStyle.Secondary, row: count / 5);
        return builder.Build();
    }

    internal string Create(ulong userId, ulong guildId, PlaylistChoiceOffer offer)
    {
        if (offer.Candidates.Count is < 2 or > 5) throw new ArgumentOutOfRangeException(nameof(offer));
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in entries.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray())
                entries.Remove(key);
            if (entries.Count >= Capacity)
                entries.Remove(entries.MinBy(x => x.Value.ExpiresAt).Key);
            string id = Guid.NewGuid().ToString("N");
            entries.Add(id, new(userId, guildId, now + Lifetime,
                offer with { Candidates = offer.Candidates.ToArray() }));
            return id;
        }
    }

    // Reject malformed IDs and wrong users without consuming a valid choice.
    // Cancel and select both consume the entire offer atomically.
    internal bool TryTake(string customId, ulong userId, ulong? guildId,
        out PlaylistSelection? selection, out string error)
    {
        selection = null;
        error = "This playlist selection has expired or was already used. Run /playlist again.";
        if (!IsChoiceButton(customId)) return false;
        string[] fields = customId.Split(':');
        if (fields.Length != 3 || !Guid.TryParseExact(fields[1], "N", out _)) return false;
        lock (gate)
        {
            if (!entries.TryGetValue(fields[1], out var entry)) return false;
            if (entry.ExpiresAt <= clock.GetUtcNow())
            {
                entries.Remove(fields[1]);
                return false;
            }
            if (entry.UserId != userId || entry.GuildId != guildId)
            {
                error = "Only the user who requested these playlists can select one.";
                return false;
            }
            if (fields[2] != "cancel")
            {
                if (!int.TryParse(fields[2], out int index) || index < 0 ||
                    index >= entry.Offer.Candidates.Count) return false;
                selection = new(entry.Offer.Candidates[index], entry.Offer.IsCurrent);
            }
            entries.Remove(fields[1]);
            error = "";
            return true;
        }
    }

    internal void Remove(string key) { lock (gate) entries.Remove(key); }
    internal void Clear() { lock (gate) entries.Clear(); }
}
