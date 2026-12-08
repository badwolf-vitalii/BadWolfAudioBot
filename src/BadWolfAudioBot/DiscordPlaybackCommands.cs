using Discord;
using Discord.WebSocket;

namespace BadWolfAudioBot;

internal enum ChatPlaybackAction { Play, Stop, Pause, Resume, Next, Previous }

internal sealed record ChatPlaybackRequest(ChatPlaybackAction Action, string? Song = null);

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
        ("play", "Search Spotify and play the first matching track", ChatPlaybackAction.Play),
        ("stop", "Stop playback (pause without disconnecting the bot)", ChatPlaybackAction.Stop),
        ("pause", "Pause the current track", ChatPlaybackAction.Pause),
        ("resume", "Resume the current track", ChatPlaybackAction.Resume),
        ("next", "Skip to the next track", ChatPlaybackAction.Next),
        ("prev", "Go to the previous track", ChatPlaybackAction.Previous)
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
            builder.AddOption("song", ApplicationCommandOptionType.String, "Song title and optional artist",
                isRequired: true, minLength: 1, maxLength: 500);
        return builder;
    }).ToArray();

    internal static bool TryParse(string name, string? song, out ChatPlaybackRequest? request)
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
            else request = new(definition.Action);
            return true;
        }
        return false;
    }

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
            string result;
            if (disposed) result = "The desktop controller is disconnecting.";
            else if (!TryParse(interaction.Data.Name, song, out var request))
                result = "Enter a non-empty song title of at most 500 characters.";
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
