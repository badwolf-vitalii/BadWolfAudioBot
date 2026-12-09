using Discord;

namespace BadWolfAudioBot;

// Each message revision is a one-use capability. A completed button action
// replaces it with a new revision, preventing double skips and stale replays.
internal sealed class TransportControlRegistry
{
    private const string Prefix = "bwtransport:";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const int Capacity = 128;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new();
    private readonly TimeProvider clock;

    private static readonly (string Label, string Id, ChatPlaybackAction Action, ButtonStyle Style, string Emoji, int Row)[] Buttons =
    [
        ("Prev", "prev", ChatPlaybackAction.Previous, ButtonStyle.Secondary, "⏮️", 0),
        ("Next", "next", ChatPlaybackAction.Next, ButtonStyle.Secondary, "⏭️", 0),
        ("Play", "play", ChatPlaybackAction.Resume, ButtonStyle.Success, "▶️", 0),
        ("Pause", "pause", ChatPlaybackAction.Pause, ButtonStyle.Secondary, "⏸️", 0),
        ("Like", "like", ChatPlaybackAction.Like, ButtonStyle.Success, "❤️", 1),
        ("Unlike", "unlike", ChatPlaybackAction.Unlike, ButtonStyle.Secondary, "💔", 1)
    ];

    private sealed record Entry(ulong UserId, ulong GuildId, DateTimeOffset ExpiresAt,
        TransportControlOffer Offer);

    internal TransportControlRegistry(TimeProvider? clock = null) =>
        this.clock = clock ?? TimeProvider.System;

    internal static bool IsControlButton(string? customId) =>
        customId?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static bool IsButtonAction(ChatPlaybackAction action) => Buttons.Any(b => b.Action == action);

    internal static string ButtonId(string key, string action) => Prefix + key + ":" + action;

    internal static MessageComponent BuildButtons(string key)
    {
        var builder = new ComponentBuilder();
        foreach (var button in Buttons)
            builder.WithButton(button.Label, ButtonId(key, button.Id), button.Style, new Emoji(button.Emoji), row: button.Row);
        return builder.Build();
    }

    internal string Create(ulong userId, ulong guildId, TransportControlOffer offer)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in entries.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray())
                entries.Remove(key);
            if (entries.Count >= Capacity)
                entries.Remove(entries.MinBy(x => x.Value.ExpiresAt).Key);
            string id = Guid.NewGuid().ToString("N");
            entries.Add(id, new(userId, guildId, now + Lifetime, offer));
            return id;
        }
    }

    internal bool TryTake(string customId, ulong userId, ulong? guildId,
        out ChatPlaybackRequest? request, out string error)
    {
        request = null;
        error = "These playback controls have expired or were already updated. Use a playback command again.";
        if (!IsControlButton(customId)) return false;
        string[] fields = customId.Split(':');
        if (fields.Length != 3 || !Guid.TryParseExact(fields[1], "N", out _)) return false;
        var button = Buttons.FirstOrDefault(b => b.Id == fields[2]);
        if (button.Id is null) return false;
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
                error = "Only the user who requested these playback controls can use them.";
                return false;
            }
            entries.Remove(fields[1]);
            request = new(button.Action, Transport: entry.Offer);
            error = "";
            return true;
        }
    }

    internal void Remove(string key) { lock (gate) entries.Remove(key); }
    internal void Clear() { lock (gate) entries.Clear(); }
}
