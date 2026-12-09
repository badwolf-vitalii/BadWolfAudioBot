using Discord;
using Discord.WebSocket;
using BadWolfAudioBot.Spotify;

namespace BadWolfAudioBot;

// One live voice session, one guild nickname. Only changes the bot's own
// nickname; the standard gateway activity is global to the bot.
internal sealed class DiscordNowPlaying
{
    private readonly string? originalNickname;
    private readonly Func<string?, CancellationToken, Task> setNickname;
    private readonly Func<string?, Task> setActivity;
    private readonly Func<bool> canChangeNickname;
    private readonly Action<string> log;
    private string? requestedNickname, requestedActivity;
    private bool nicknameDirty, activityDirty, permissionWarning;

    internal DiscordNowPlaying(DiscordSocketClient socket, SocketGuild guild)
        : this(guild.CurrentUser?.Nickname,
            (name, ct) => guild.ModifyCurrentUserAsync(p => p.Nickname = name!,
                new RequestOptions { CancelToken = ct, Timeout = 5000 }),
            name => socket.SetGameAsync(name!, type: ActivityType.Listening),
            () => guild.CurrentUser?.GuildPermissions.ChangeNickname == true,
            message => DiagnosticLog.Write("Now playing", message)) { }

    internal DiscordNowPlaying(string? originalNickname,
        Func<string?, CancellationToken, Task> setNickname, Func<string?, Task> setActivity,
        Func<bool> canChangeNickname, Action<string> log)
    {
        this.originalNickname = originalNickname;
        requestedNickname = originalNickname;
        this.setNickname = setNickname;
        this.setActivity = setActivity;
        this.canChangeNickname = canChangeNickname;
        this.log = log;
    }

    internal bool NeedsRestore => nicknameDirty || activityDirty;

    internal async Task PublishAsync(SpotifyPlayback state, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        if (state.Track is null)
        {
            await RestoreAsync(ct);
            return;
        }

        string? nickname = state.Nickname;
        if (nickname != requestedNickname)
        {
            if (!canChangeNickname())
            {
                if (!permissionWarning)
                {
                    log("Change Nickname permission is missing; activity and /nowplaying remain available.");
                    permissionWarning = true;
                }
            }
            else
            {
                permissionWarning = false;
                requestedNickname = nickname; // Do not hammer Discord after an unsuccessful write.
                nicknameDirty = true; // A cancelled or timed-out request may still have been applied.
                try
                {
                    await setNickname(nickname, ct);
                    nicknameDirty = nickname != originalNickname;
                }
                catch (Exception ex) { log($"Nickname update failed: {ex.GetType().Name}."); }
            }
        }

        string? activity = state.Activity;
        if (!ct.IsCancellationRequested && activity != requestedActivity)
        {
            requestedActivity = activity;
            activityDirty = true;
            try { await setActivity(activity); }
            catch (Exception ex) { log($"Activity update failed: {ex.GetType().Name}."); }
        }
    }

    internal async Task RestoreAsync(CancellationToken ct)
    {
        if (activityDirty)
        {
            try
            {
                await setActivity(null);
                requestedActivity = null;
                activityDirty = false;
            }
            catch (Exception ex) { log($"Activity cleanup failed: {ex.GetType().Name}."); }
        }
        if (nicknameDirty && !ct.IsCancellationRequested)
        {
            try
            {
                await setNickname(originalNickname, ct);
                requestedNickname = originalNickname;
                nicknameDirty = false;
            }
            catch (Exception ex) { log($"Original nickname could not be restored: {ex.GetType().Name}."); }
        }
    }
}
