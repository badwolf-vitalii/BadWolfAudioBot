using Discord;
using Discord.WebSocket;
using BadWolfAudioBot.Spotify;

namespace BadWolfAudioBot;

internal enum ChatPlaybackAction { Play, Pause, Resume, Next, Previous, Volume, VolumeUp, VolumeDown, Like, Unlike, NowPlaying, Playlist, Shuffle, Repeat }

internal sealed record ChatPlaybackRequest(ChatPlaybackAction Action, string? Song = null, int? Level = null,
    ulong? PlaylistUserId = null, string? PlaylistName = null, string? Mode = null,
    PlaylistSelection? Selection = null, TransportControlOffer? Transport = null);

internal sealed record ChatPlaybackReply(string Text, PlaylistChoiceOffer? Offer = null,
    TransportControlOffer? Transport = null)
{
    public static implicit operator ChatPlaybackReply(string text) => new(text);
}

internal sealed record PlaylistChoiceOffer(IReadOnlyList<SpotifyPlaylist> Candidates, Func<bool> IsCurrent);
internal sealed record PlaylistSelection(SpotifyPlaylist Playlist, Func<bool> IsCurrent);
internal sealed record TransportControlOffer(Func<bool> IsCurrent);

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
        ("play", "Resume playback or play a Spotify track by name or link", ChatPlaybackAction.Play),
        ("playlist", "Play personal playlists, Liked Songs, or Spotify playlists and albums by name or link", ChatPlaybackAction.Playlist),
        ("like", "Add the current track to your personal playlist on the controller account", ChatPlaybackAction.Like),
        ("unlike", "Remove the current track from your personal playlist", ChatPlaybackAction.Unlike),
        ("nowplaying", "Show the current Spotify track, progress, shuffle and repeat", ChatPlaybackAction.NowPlaying),
        ("shuffle", "Toggle shuffle or select on/off/status", ChatPlaybackAction.Shuffle),
        ("repeat", "Cycle repeat or select off/context/track/status", ChatPlaybackAction.Repeat),
        ("pause", "Pause the current track", ChatPlaybackAction.Pause),
        ("next", "Skip to the next track", ChatPlaybackAction.Next),
        ("prev", "Go to the previous track", ChatPlaybackAction.Previous),
        ("volume", "Show or set Discord streaming volume", ChatPlaybackAction.Volume),
        ("volumeup", "Increase Discord streaming volume by 10 percentage points", ChatPlaybackAction.VolumeUp),
        ("volumedown", "Decrease Discord streaming volume by 10 percentage points", ChatPlaybackAction.VolumeDown)
    ];

    private static readonly (string Name, ChatPlaybackAction Action)[] ContextDefinitions =
    [
        ("Play / Resume", ChatPlaybackAction.Resume),
        ("Pause", ChatPlaybackAction.Pause),
        ("Next", ChatPlaybackAction.Next),
        ("Previous", ChatPlaybackAction.Previous),
        ("Toggle Shuffle", ChatPlaybackAction.Shuffle),
        ("Cycle Repeat", ChatPlaybackAction.Repeat),
        ("Playback status", ChatPlaybackAction.NowPlaying)
    ];

    private readonly DiscordSocketClient socket;
    private readonly Func<SocketInteraction, ChatPlaybackRequest, Task<ChatPlaybackReply>> execute;
    private readonly PlaylistChoiceRegistry choices = new();
    private readonly TransportControlRegistry transport = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<ulong, Task> registrations = new();
    private bool disposed;

    internal DiscordPlaybackCommands(DiscordSocketClient socket,
        Func<SocketInteraction, ChatPlaybackRequest, Task<ChatPlaybackReply>> execute)
    {
        this.socket = socket;
        this.execute = execute;
        socket.SlashCommandExecuted += OnSlashCommand;
        socket.UserCommandExecuted += OnUserCommand;
        socket.ButtonExecuted += OnButton;
    }

    internal static SlashCommandBuilder[] BuildCommands() => Definitions.Select(definition =>
    {
        var builder = new SlashCommandBuilder().WithName(definition.Name).WithDescription(definition.Description);
        if (definition.Action == ChatPlaybackAction.Play)
            builder.AddOption("song", ApplicationCommandOptionType.String, "Song title, artist or Spotify track link/URI; omit to resume",
                isRequired: false, minLength: 1, maxLength: 500);
        if (definition.Action == ChatPlaybackAction.Playlist)
        {
            builder.AddOption("user", ApplicationCommandOptionType.User, "Discord member whose playlist to play; omit for your own", isRequired: false);
            builder.AddOption("name", ApplicationCommandOptionType.String, "Playlist/album name, album: Artist - Title, Liked Songs, or Spotify link/URI",
                isRequired: false, minLength: 1, maxLength: 250);
        }
        if (definition.Action == ChatPlaybackAction.Shuffle)
            builder.AddOption(new SlashCommandOptionBuilder().WithName("state")
                .WithDescription("On, off, or show status; omit to toggle").WithType(ApplicationCommandOptionType.String)
                .WithRequired(false).AddChoice("On", "on").AddChoice("Off", "off").AddChoice("Status", "status"));
        if (definition.Action == ChatPlaybackAction.Repeat)
            builder.AddOption(new SlashCommandOptionBuilder().WithName("mode")
                .WithDescription("Repeat mode; omit to cycle").WithType(ApplicationCommandOptionType.String)
                .WithRequired(false).AddChoice("Off", "off").AddChoice("Playlist / album", "context")
                .AddChoice("Track", "track").AddChoice("Status", "status"));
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
        string? playlistName, out ChatPlaybackRequest? request) =>
        TryParse(name, song, level, playlistUserId, playlistName, null, out request);

    internal static bool TryParse(string name, string? song, long? level, ulong? playlistUserId,
        string? playlistName, string? mode, out ChatPlaybackRequest? request)
    {
        request = null;
        foreach (var definition in Definitions)
        {
            if (definition.Name != name) continue;
            if (definition.Action == ChatPlaybackAction.Play)
            {
                // An omitted option resumes the existing playback context.
                // Keep explicit track requests and their history separate.
                if (song is null)
                    request = new(ChatPlaybackAction.Resume);
                else
                {
                    string query = song.Trim();
                    if (query.Length is 0 or > 500) return false;
                    request = new(ChatPlaybackAction.Play, query);
                }
            }
            else if (definition.Action == ChatPlaybackAction.Playlist)
            {
                string? query = playlistName?.Trim();
                if (playlistUserId == 0 || query is { Length: 0 or > 250 } ||
                    (playlistUserId.HasValue && query is not null)) return false;
                request = new(definition.Action, PlaylistUserId: playlistUserId, PlaylistName: query);
            }
            else if (definition.Action is ChatPlaybackAction.Shuffle or ChatPlaybackAction.Repeat)
            {
                if (definition.Action == ChatPlaybackAction.Shuffle && mode is not (null or "on" or "off" or "status") ||
                    definition.Action == ChatPlaybackAction.Repeat && mode is not (null or "off" or "context" or "track" or "status"))
                    return false;
                request = new(definition.Action, Mode: mode);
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

    internal static UserCommandBuilder[] BuildContextCommands() => ContextDefinitions
        .Select(x => new UserCommandBuilder().WithName(x.Name)).ToArray();

    // Discord displays user context commands for users generally, not just
    // this bot. Reject a command targeting another user or another bot.
    internal static bool TryParseContext(string name, ulong? botId, ulong targetId, out ChatPlaybackRequest? request)
    {
        request = null;
        if (!botId.HasValue || targetId != botId.Value) return false;
        foreach (var definition in ContextDefinitions)
        {
            if (definition.Name != name) continue;
            request = new(definition.Action);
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

    internal static bool IsRetiredCommand(string name, ApplicationCommandType type) =>
        type == ApplicationCommandType.Slash && name is ("stop" or "resume");

    private static async Task RegisterCoreAsync(SocketGuild guild, CancellationToken ct)
    {
        // Upserts do not remove obsolete commands. Remove only the retired
        // guild slash commands, leaving unrelated application commands intact.
        var existing = await guild.GetApplicationCommandsAsync(options: new RequestOptions { CancelToken = ct });
        foreach (var command in existing.Where(command => IsRetiredCommand(command.Name, command.Type)))
        {
            ct.ThrowIfCancellationRequested();
            await command.DeleteAsync(new RequestOptions { CancelToken = ct });
        }
        foreach (var builder in BuildCommands())
        {
            ct.ThrowIfCancellationRequested();
            await guild.CreateApplicationCommandAsync(builder.Build(), new RequestOptions { CancelToken = ct });
        }
        foreach (var builder in BuildContextCommands())
        {
            ct.ThrowIfCancellationRequested();
            await guild.CreateApplicationCommandAsync(builder.Build(), new RequestOptions { CancelToken = ct });
        }
    }

    private Task OnUserCommand(SocketUserCommand interaction)
    {
        if (disposed || !ContextDefinitions.Any(x => x.Name == interaction.CommandName)) return Task.CompletedTask;
        _ = HandleUserCommandAsync(interaction);
        return Task.CompletedTask;
    }

    private async Task HandleUserCommandAsync(SocketUserCommand interaction)
    {
        try
        {
            await interaction.DeferAsync(ephemeral: true);
            ChatPlaybackReply result;
            if (disposed) result = "The desktop controller is disconnecting.";
            else if (!TryParseContext(interaction.CommandName, socket.CurrentUser?.Id, interaction.Data.Member.Id, out var request))
                result = "Use this command on the BadWolfAudioBot user.";
            else result = await execute(interaction, request!);
            await ReplyAsync(interaction, result);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Discord commands", $"Context interaction failed: {ex.GetType().Name}.");
        }
    }

    private static string LimitReply(string text) => text.Length > 1800 ? text[..1800] + "…" : text;

    private async Task ReplyAsync(SocketInteraction interaction, ChatPlaybackReply result)
    {
        if (result.Offer is { } offer && interaction.GuildId is ulong guildId && !disposed)
        {
            string key = choices.Create(interaction.User.Id, guildId, offer);
            try
            {
                // Leave the Spotify links bare: Discord's full native previews
                // remain visible so listeners can inspect the songs.
                await interaction.FollowupAsync(LimitReply(result.Text), ephemeral: true,
                    allowedMentions: AllowedMentions.None,
                    components: PlaylistChoiceRegistry.BuildButtons(key, offer.Candidates.Count));
            }
            catch { choices.Remove(key); throw; }
        }
        else if (result.Transport is { } controls && interaction.GuildId is ulong transportGuild && !disposed)
        {
            string key = transport.Create(interaction.User.Id, transportGuild, controls);
            try
            {
                await interaction.FollowupAsync(LimitReply(result.Text), ephemeral: true,
                    allowedMentions: AllowedMentions.None, components: TransportControlRegistry.BuildButtons(key));
            }
            catch { transport.Remove(key); throw; }
        }
        else await interaction.FollowupAsync(LimitReply(result.Text), ephemeral: true,
            allowedMentions: AllowedMentions.None);
    }

    private Task OnButton(SocketMessageComponent interaction)
    {
        if (PlaylistChoiceRegistry.IsChoiceButton(interaction.Data.CustomId))
            _ = HandleButtonAsync(interaction);
        else if (TransportControlRegistry.IsControlButton(interaction.Data.CustomId))
            _ = HandleTransportButtonAsync(interaction);
        return Task.CompletedTask;
    }

    private async Task HandleButtonAsync(SocketMessageComponent interaction)
    {
        try
        {
            if (disposed)
            {
                await interaction.RespondAsync("The desktop controller is disconnecting.", ephemeral: true);
                return;
            }
            if (!choices.TryTake(interaction.Data.CustomId, interaction.User.Id,
                interaction.GuildId, out var selection, out string error))
            {
                await interaction.RespondAsync(error, ephemeral: true, allowedMentions: AllowedMentions.None);
                return;
            }

            // Type 6 acknowledgement updates the original ephemeral message.
            // The registry has already consumed the choice, so even
            // simultaneous clicks cannot replay it.
            await interaction.DeferAsync();
            string result;
            if (selection is null) result = "Playlist selection cancelled.";
            else if (disposed) result = "The desktop controller is disconnecting.";
            else result = (await execute(interaction, new ChatPlaybackRequest(ChatPlaybackAction.Playlist,
                PlaylistName: selection.Playlist.Link, Selection: selection))).Text;
            await interaction.ModifyOriginalResponseAsync(message =>
            {
                message.Content = LimitReply(result);
                message.Components = new ComponentBuilder().Build();
                message.AllowedMentions = AllowedMentions.None;
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Discord commands", $"Playlist selection failed: {ex.GetType().Name}.");
        }
    }

    private async Task HandleTransportButtonAsync(SocketMessageComponent interaction)
    {
        try
        {
            if (disposed)
            {
                await interaction.RespondAsync("The desktop controller is disconnecting.", ephemeral: true);
                return;
            }
            if (!transport.TryTake(interaction.Data.CustomId, interaction.User.Id, interaction.GuildId,
                out var request, out string error))
            {
                await interaction.RespondAsync(error, ephemeral: true, allowedMentions: AllowedMentions.None);
                return;
            }

            // Consume this revision before dispatching. Only one click can
            // execute, even if a stale component event is delivered twice.
            // Every completed action gets a new revision in the same message.
            await interaction.DeferAsync();
            ChatPlaybackReply result = disposed
                ? new("The desktop controller is disconnecting.")
                : await execute(interaction, request!);
            string? key = null;
            var components = new ComponentBuilder().Build();
            if (!disposed && result.Transport is { } controls && interaction.GuildId is ulong guildId)
            {
                key = transport.Create(interaction.User.Id, guildId, controls);
                components = TransportControlRegistry.BuildButtons(key);
            }
            try
            {
                await interaction.ModifyOriginalResponseAsync(message =>
                {
                    message.Content = LimitReply(result.Text);
                    message.Components = components;
                    message.AllowedMentions = AllowedMentions.None;
                });
            }
            catch
            {
                if (key is not null) transport.Remove(key);
                throw;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Discord commands", $"Transport interaction failed: {ex.GetType().Name}.");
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
            var songOption = interaction.Data.Options.FirstOrDefault(x => x.Name == "song");
            string? song = songOption?.Value as string;
            object? rawLevel = interaction.Data.Options.FirstOrDefault(x => x.Name == "level")?.Value;
            long? level = rawLevel switch { long value => value, int value => value, _ => null };
            object? rawUser = interaction.Data.Options.FirstOrDefault(x => x.Name == "user")?.Value;
            object? rawName = interaction.Data.Options.FirstOrDefault(x => x.Name == "name")?.Value;
            ulong? playlistUserId = (rawUser as IUser)?.Id;
            string? playlistName = rawName as string;
            object? rawMode = interaction.Data.Options.FirstOrDefault(x => x.Name ==
                (interaction.Data.Name == "shuffle" ? "state" : "mode"))?.Value;
            string? mode = rawMode as string;
            ChatPlaybackReply result;
            if (disposed) result = "The desktop controller is disconnecting.";
            else if ((songOption is not null && song is null) ||
                (rawLevel is not null && level is null) || (rawUser is not null && playlistUserId is null) ||
                (rawName is not null && playlistName is null) || (rawMode is not null && mode is null) ||
                !TryParse(interaction.Data.Name, song, level, playlistUserId, playlistName, mode, out var request))
                result = interaction.Data.Name == "playlist"
                    ? "Use /playlist without arguments, or specify either user or name (not both)."
                    : interaction.Data.Name is "shuffle" or "repeat"
                        ? "Choose a supported playback mode or omit the option to toggle/cycle."
                        : "Invalid command argument. Enter a song title or a volume between 0 and 100.";
            else result = await execute(interaction, request!);
            await ReplyAsync(interaction, result);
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
        socket.UserCommandExecuted -= OnUserCommand;
        socket.ButtonExecuted -= OnButton;
        choices.Clear();
        transport.Clear();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
