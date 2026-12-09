using Discord;
using Discord.WebSocket;

namespace BadWolfAudioBot;

internal enum ChatPlaybackAction { Play, Stop, Pause, Resume, Next, Previous, Volume, VolumeUp, VolumeDown, Like, Unlike, NowPlaying, Playlist }

internal sealed record ChatPlaybackRequest(ChatPlaybackAction Action, string? Song = null, int? Level = null,
    ulong? PlaylistUserId = null, string? PlaylistName = null);

internal static class ChatPlaybackAccess
{
    internal static bool IsAllowed(bool enabled, bool live, ulong? selectedGuild, ulong? invokingGuild,
        ulong? activeChannel, ulong? botChannel, ulong? userChannel, bool userIsBot)
        => enabled && live && !userIsBot && selectedGuild.HasValue && selectedGuild == invokingGuild &&
           activeChannel.HasValue && activeChannel == botChannel && activeChannel == userChannel;
}

// Guild-scoped interactions control the existing personal playback session.
// No message-content intent, new Spotify credentials or voice connection changes.
internal sealed class DiscordPlaybackCommands : IDisposable
{
    private static readonly (string Name, string Description, ChatPlaybackAction Action)[] Definitions =
    [
        ("play", "Play a Spotify track link or search for the first matching track", ChatPlaybackAction.Play),
        ("playlist", "Play your playlist, a Discord member’s playlist or a Spotify playlist by name or link", ChatPlaybackAction.Playlist),
        ("like", "Add the current track to your personal playlist on the controller account", ChatPlaybackAction.Like),
        ("unlike", "Remove the current track from your personal playlist", ChatPlaybackAction.Unlike),
        ("nowplaying", "Show the current Spotify track and playback progress", ChatPlaybackAction.NowPlaying),
        ("stop", "Stop playback (pause without disconnecting the bot)", ChatPlaybackAction.Stop),
        ("pause", "Pause the current track", ChatPlaybackAction.Pause),
        ("resume", "Resume the current track", ChatPlaybackAction.Resume),
        ("next", "Skip to the next track", ChatPlaybackAction.Next),
        ("prev", "Go to the previous track", ChatPlaybackAction.Previous),
        ("volume", "Show or set Discord streaming volume", ChatPlaybackAction.Volume),
        ("volumeup", "Increase Discord streaming volume by 10 percentage points", ChatPlaybackAction.VolumeUp),
        ("volumedown", "Decrease Discord streaming volume by 10 percentage points", ChatPlaybackAction.VolumeDown)
    ];

    private readonly DiscordSocketClient socket;
    private readonly Func<SocketSlashCommand, ChatPlaybackRequest, Task<string>> execute;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<ulong, Task> registrations = new();
    private bool disposed;

    internal DiscordPlaybackCommands(DiscordSocketClient socket,
        Func<SocketSlashCommand, ChatPlaybackRequest, Task<string>> execute)
    {
        this.socket = socket;
        this.execute = execute;
        socket.SlashCommandExecuted += OnSlashCommand;
    }

    internal static SlashCommandBuilder[] BuildCommands() => Definitions.Select(definition =>
    {
        var builder = new SlashCommandBuilder().WithName(definition.Name).WithDescription(definition.Description);
        if (definition.Action == ChatPlaybackAction.Play)
            builder.AddOption("song", ApplicationCommandOptionType.String, "Song title, artist, Spotify track link or track URI",
                isRequired: true, minLength: 1, maxLength: 500);
        if (definition.Action == ChatPlaybackAction.Playlist)
        {
            builder.AddOption("user", ApplicationCommandOptionType.User, "Discord member whose playlist to play; omit for your own", isRequired: false);
            builder.AddOption("name", ApplicationCommandOptionType.String, "Spotify playlist name or direct playlist link/URI",
                isRequired: false, minLength: 1, maxLength: 250);
        }
        if (definition.Action == ChatPlaybackAction.Volume)
            builder.AddOption("level", ApplicationCommandOptionType.Integer, "Stream volume (0-100); omit to show it",
                isRequired: false, minValue: 0, maxValue: 100);
        return builder;
    }).ToArray();

    internal static bool TryParse(string name, string? song, out ChatPlaybackRequest? request) =>
        TryParse(name, song, null, out request);

    internal static bool TryParse(string name, string? song, long? level, out ChatPlaybackRequest? request) =>
        TryParse(name, song, level, null, null, out request);

    internal static bool TryParse(string name, string? song, long? level, ulong? playlistUserId,
        string? playlistName, out ChatPlaybackRequest? request)
    {
        request = null;
        foreach (var definition in Definitions)
        {
            if (definition.Name != name) continue;
            if (definition.Action == ChatPlaybackAction.Play)
            {
                string query = song?.Trim() ?? "";
                if (query.Length is 0 or > 500) return false;
                request = new(definition.Action, query);
            }
            else if (definition.Action == ChatPlaybackAction.Playlist)
            {
                string? query = playlistName?.Trim();
                if (playlistUserId == 0 || query is { Length: 0 or > 250 } ||
                    (playlistUserId.HasValue && query is not null)) return false;
                request = new(definition.Action, PlaylistUserId: playlistUserId, PlaylistName: query);
            }
            else if (definition.Action == ChatPlaybackAction.Volume)
            {
                if (level is < 0 or > 100) return false;
                request = new(definition.Action, Level: (int?)level);
            }
            else request = new(definition.Action);
            return true;
        }
        return false;
    }

    internal static bool IsVolumeCommand(ChatPlaybackAction action) =>
        action is ChatPlaybackAction.Volume or ChatPlaybackAction.VolumeUp or ChatPlaybackAction.VolumeDown;

    internal static double ResolveVolume(ChatPlaybackRequest request, double current) =>
        Math.Clamp(request.Action switch
        {
            ChatPlaybackAction.Volume => (double?)request.Level ?? current,
            ChatPlaybackAction.VolumeUp => current + 10,
            ChatPlaybackAction.VolumeDown => current - 10,
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        }, 0, 100);

    // Called on the WPF dispatcher; coalesce repeated server selection events.
    // Individual upserts do not delete any other application commands.
    internal async Task EnsureRegisteredAsync(SocketGuild guild)
    {
        if (disposed) return;
        if (!registrations.TryGetValue(guild.Id, out var registration))
        {
            registration = RegisterCoreAsync(guild, lifetime.Token);
            registrations[guild.Id] = registration;
        }
        try { await registration; }
        catch
        {
            if (registrations.TryGetValue(guild.Id, out var current) && ReferenceEquals(current, registration))
                registrations.Remove(guild.Id);
            throw;
        }
    }

    private static async Task RegisterCoreAsync(SocketGuild guild, CancellationToken ct)
    {
        foreach (var builder in BuildCommands())
        {
            ct.ThrowIfCancellationRequested();
            await guild.CreateApplicationCommandAsync(builder.Build(), new RequestOptions { CancelToken = ct });
        }
    }

    private Task OnSlashCommand(SocketSlashCommand interaction)
    {
        if (disposed || !Definitions.Any(x => x.Name == interaction.Data.Name)) return Task.CompletedTask;
        // Acknowledge asynchronously; Spotify HTTP calls must not hold the gateway event loop.
        _ = HandleAsync(interaction);
        return Task.CompletedTask;
    }

    private async Task HandleAsync(SocketSlashCommand interaction)
    {
        try
        {
            await interaction.DeferAsync(ephemeral: true);
            string? song = interaction.Data.Options.FirstOrDefault(x => x.Name == "song")?.Value as string;
            object? rawLevel = interaction.Data.Options.FirstOrDefault(x => x.Name == "level")?.Value;
            long? level = rawLevel switch { long value => value, int value => value, _ => null };
            object? rawUser = interaction.Data.Options.FirstOrDefault(x => x.Name == "user")?.Value;
            object? rawName = interaction.Data.Options.FirstOrDefault(x => x.Name == "name")?.Value;
            ulong? playlistUserId = (rawUser as IUser)?.Id;
            string? playlistName = rawName as string;
            string result;
            if (disposed) result = "The desktop controller is disconnecting.";
            else if ((rawLevel is not null && level is null) || (rawUser is not null && playlistUserId is null) ||
                (rawName is not null && playlistName is null) ||
                !TryParse(interaction.Data.Name, song, level, playlistUserId, playlistName, out var request))
                result = interaction.Data.Name == "playlist"
                    ? "Use /playlist without arguments, or specify either user or name (not both)."
                    : "Invalid command argument. Enter a song title or a volume between 0 and 100.";
            else result = await execute(interaction, request!);
            if (result.Length > 1800) result = result[..1800] + "…";
            await interaction.FollowupAsync(result, ephemeral: true, allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            // Never log interaction tokens, request contents or user-supplied titles.
            DiagnosticLog.Write("Discord commands", $"Interaction failed: {ex.GetType().Name}.");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        socket.SlashCommandExecuted -= OnSlashCommand;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
