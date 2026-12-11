using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Discord;
using Discord.WebSocket;

namespace BadWolfAudioBot;

public partial class MainWindow : Window
{
    private readonly SettingsStore settingsStore;
    private readonly Spotify.SpotifyPanel spotifyPanel;
    private AppSettings settings = new();
    private bool darkTheme;
    private DiscordSocketClient? client;
    private VoiceUdpMonitor? voiceUdpMonitor;
    private DiscordPlaybackCommands? playbackCommands;
    private readonly Dictionary<ulong, DiscordNowPlaying> nowPlayingSessions = new();
    private CancellationTokenSource? streamStop;
    private RelayAttempt? streamAttempt;
    private bool recovering, relayCleanupFailed;
    private string? gatewayRecoveryFatal;
    private AudioRelay? relay;
    private StreamDiagnostics? lastDiagnostics;
    private readonly CancellationTokenSource shutdown = new();
    private readonly DispatcherTimer meter = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Task operation = Task.CompletedTask;
    private bool busy, streaming, closing, allowClose;
    private ulong? activeChannelId, preferredServerId, preferredChannelId;
    private bool updatingDiscordSelections;
    private string? preferredCaptureDeviceId, preferredLocalOutputId;

    private TextBlock VersionText => (TextBlock)MainTabs.Template.FindName("VersionText", MainTabs);
    private Button ThemeToggle => (Button)MainTabs.Template.FindName("ThemeToggle", MainTabs);
    private Button StartButton => (Button)MainTabs.Template.FindName("StartButton", MainTabs);
    private Button StopButton => (Button)MainTabs.Template.FindName("StopButton", MainTabs);

    public MainWindow() : this(new SettingsStore()) { }

    internal MainWindow(SettingsStore settingsStore, Spotify.SettingsStore? spotifyStore = null,
        Spotify.SpotifyPanel? spotifyPanelOverride = null)
    {
        this.settingsStore = settingsStore;
        InitializeComponent();
        MainTabs.ApplyTemplate();
        VersionText.Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        meter.Tick += (_, _) =>
        {
            LevelBar.Value = relay?.Peak ?? 0;
            if (relay?.Diagnostics is { } snapshot && !ReferenceEquals(snapshot, lastDiagnostics))
            {
                lastDiagnostics = snapshot;
                StreamDiagnosticsText.Text = snapshot.ToDisplayString();
            }
        };
        LoadPreferences();
        spotifyPanel = spotifyPanelOverride ?? new Spotify.SpotifyPanel(spotifyStore ?? new Spotify.SettingsStore());
        SpotifyHost.Content = spotifyPanel;
        LoadTelegramPreferences();
        UpdateControls();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            WindowMode.IsEnabled = false;
            DeviceMode.IsChecked = true;
        }
        RefreshSources();
        UpdateControls();
        meter.Start();
        StartSavedTelegram();
    }

    private void LoadPreferences()
    {
        try { settings = settingsStore.Load(); }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            DiagnosticLog.Write("Settings", $"Could not load preferences: {ex.GetType().Name}");
            StatusText.Text = "Could not load saved preferences.";
        }
        ApplyTheme(settings.DarkTheme);
        VolumeSlider.Value = settings.VolumePercent;
        VolumeText.Text = $"{VolumeSlider.Value:0}%";
        StreamQualityBox.SelectedIndex = settings.StreamBufferMs switch
        {
            100 => 0, 250 => 1, 1000 => 3, _ => 2
        };
        preferredServerId = settings.DiscordServerId;
        preferredChannelId = settings.DiscordVoiceChannelId;
        DiscordCommandsEnabled.IsChecked = settings.DiscordCommandsEnabled;
        preferredCaptureDeviceId = settings.CaptureDeviceId;
        preferredLocalOutputId = settings.LocalOutputDeviceId;
        LocalVolumeSlider.Value = settings.LocalVolumePercent;
        LocalVolumeText.Text = $"{LocalVolumeSlider.Value:0}%";
        LocalMonitorEnabled.IsChecked = settings.LocalMonitorEnabled;
        if (settings.DeviceCaptureMode) DeviceMode.IsChecked = true;
        try
        {
            // Explicit environment configuration takes priority over a saved token.
            TokenBox.Password = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN") ??
                SettingsStore.ReadToken(settings) ?? "";
            UpdateTokenHint();
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            DiagnosticLog.Write("Settings", $"Could not decrypt saved token: {ex.GetType().Name}");
            TokenHint.Text = "Saved token cannot be decrypted. Enter it again.";
        }
    }

    private static bool IsSettingsError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException;

    private bool TrySaveSettings(AppSettings next)
    {
        try
        {
            settingsStore.Save(next);
            settings = next;
            return true;
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            DiagnosticLog.Write("Settings", $"Could not save preferences: {ex.GetType().Name}");
            return false;
        }
    }

    private void UpdateTokenHint()
    {
        TokenHint.Text = string.IsNullOrEmpty(settings.ProtectedBotToken)
            ? "Saved securely after the first successful connection."
            : "Token stored encrypted for this Windows account.";
    }

    private bool RememberToken(string token)
    {
        try
        {
            // Reuse the existing protected value if the successful token is unchanged.
            string? existing = null;
            try { existing = SettingsStore.ReadToken(settings); }
            catch (Exception ex) when (IsSettingsError(ex)) { }
            var next = settings with
            {
                DarkTheme = darkTheme,
                ProtectedBotToken = string.Equals(existing, token, StringComparison.Ordinal)
                    ? settings.ProtectedBotToken : SettingsStore.ProtectToken(token)
            };
            bool saved = TrySaveSettings(next);
            if (saved) UpdateTokenHint();
            return saved;
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            DiagnosticLog.Write("Settings", $"Could not protect token: {ex.GetType().Name}");
            return false;
        }
    }

    private void ForgetToken_Click(object sender, RoutedEventArgs e)
    {
        if (busy || client is not null || streamStop is not null || closing) return;
        if (!TrySaveSettings(settings with
        {
            DarkTheme = darkTheme, ProtectedBotToken = null, DiscordServerId = null,
            DiscordVoiceChannelId = null, DiscordCommandsEnabled = false
        }))
        {
            StatusText.Text = "Could not remove the saved token.";
            return;
        }
        preferredServerId = preferredChannelId = null;
        DiscordCommandsEnabled.IsChecked = false;
        TokenBox.Clear();
        UpdateTokenHint();
        StatusText.Text = "Saved bot token removed.";
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!darkTheme);
        if (!TrySaveSettings(settings with { DarkTheme = darkTheme }))
            StatusText.Text = "Theme changed, but the preference could not be saved.";
    }

    private void ApplyTheme(bool dark)
    {
        darkTheme = dark;
        ThemeManager.Apply(dark);
        ThemeToggle.Content = dark ? "☀ Light" : "☾ Dark";
        UpdateTitleBar();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e) => UpdateTitleBar();

    private void UpdateTitleBar()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        int enabled = darkTheme ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
            _ = DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private void UpdateConnectionBadge()
    {
        bool online = client?.ConnectionState == ConnectionState.Connected;
        string label, foreground, background;
        if (streamStop?.IsCancellationRequested == true || closing)
            (label, foreground, background) = ("STOPPING", "WarningBrush", "ReviewBadgeBrush");
        else if (relayCleanupFailed || gatewayRecoveryFatal is not null)
            (label, foreground, background) = ("FAILED", "WarningBrush", "ReviewBadgeBrush");
        else if (recovering || streamStop is not null && !online)
            (label, foreground, background) = ("RECOVERING", "WarningBrush", "ReviewBadgeBrush");
        else if (streaming && online)
            (label, foreground, background) = ("LIVE", "SuccessBrush", "AddedBadgeBrush");
        else if (streamStop is not null || busy)
            (label, foreground, background) = ("WORKING", "WarningBrush", "ReviewBadgeBrush");
        else if (online)
            (label, foreground, background) = ("CONNECTED", "SuccessBrush", "AddedBadgeBrush");
        else if (client is not null)
            (label, foreground, background) = ("RECONNECTING", "WarningBrush", "ReviewBadgeBrush");
        else
            (label, foreground, background) = ("OFFLINE", "MutedBrush", "NeutralBadgeBrush");
        ConnectionStateText.Text = label;
        ConnectionStateText.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, foreground);
        ConnectionBadge.SetResourceReference(Border.BackgroundProperty, background);
    }

    private void UpdateControls()
    {
        bool connected = client is not null;
        bool idle = !busy && streamStop is null && !closing;
        LoginButton.IsEnabled = !busy && !closing && (connected || streamStop is null);
        LoginButton.Content = connected ? "Disconnect bot" : "Connect bot";
        TokenBox.IsEnabled = ForgetTokenButton.IsEnabled = idle && !connected;
        ServerBox.IsEnabled = ChannelBox.IsEnabled = RefreshChannelsButton.IsEnabled = idle && connected;
        DeviceMode.IsEnabled = SourceBox.IsEnabled = RefreshSourcesButton.IsEnabled = idle;
        StreamQualityBox.IsEnabled = idle;
        WindowMode.IsEnabled = TestWindowAudioButton.IsEnabled = idle && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);
        StartButton.IsEnabled = idle && connected && !relayCleanupFailed && gatewayRecoveryFatal is null &&
            client!.ConnectionState == ConnectionState.Connected;
        StopButton.IsEnabled = streamStop is { IsCancellationRequested: false } && !closing;
        UpdateConnectionBadge();
        UpdateMonitorControls();
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (busy || closing || client is null && streamStop is not null) return;
        Task previous = operation;
        operation = ToggleConnectionAsync(previous);
        await operation;
    }

    private async Task ToggleConnectionAsync(Task previous)
    {
        busy = true;
        UpdateControls();
        string? token = null;
        try
        {
            if (client is not null)
            {
                // Invalidate the streaming intent before awaiting its teardown.
                // This also cancels a pending backoff or gateway wait.
                streamStop?.Cancel();
                UpdateControls();
                await previous;
                await DisconnectAsync();
                relayCleanupFailed = false;
                gatewayRecoveryFatal = null;
                StatusText.Text = "Bot disconnected.";
                return;
            }
            gatewayRecoveryFatal = null;
            token = TokenBox.Password.Trim();
            if (token.Length == 0) { StatusText.Text = "Enter your Discord bot token."; return; }
            NativeVoiceDependencies.Validate(AppContext.BaseDirectory);
            DiagnosticLog.Write("Discord.Net", $"Native libdave SHA256: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "libdave.dll"))))}");
            DiagnosticLog.Write("Discord.Net", $"WebSocket: {typeof(DiscordSocketClient).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion}; DAVE: {typeof(Discord.LibDave.Dave).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion}");
            StatusText.Text = "Connecting to Discord…";
            var networkMonitor = new VoiceUdpMonitor();
            var malformedFrames = new MalformedFrameLogLimiter();
            var socket = new DiscordSocketClient(new DiscordSocketConfig
            {
                GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates,
                ConnectionTimeout = 30000,
                LogLevel = LogSeverity.Debug,
                UdpSocketProvider = networkMonitor.CreateSocket
            });
            client = socket;
            voiceUdpMonitor = networkMonitor;
            playbackCommands = new DiscordPlaybackCommands(socket, (interaction, request) =>
                Dispatcher.InvokeAsync(new Func<Task<ChatPlaybackReply>>(() =>
                    ExecuteDiscordPlaybackAsync(socket, interaction, request))).Task.Unwrap());
            socket.Log += entry =>
            {
                if (entry.Source.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) ||
                    entry.Source.StartsWith("Dave", StringComparison.OrdinalIgnoreCase) ||
                    entry.Severity <= LogSeverity.Warning)
                {
                    string? message = malformedFrames.Summarize(entry.Source, entry.Message ?? "",
                        entry.Severity == LogSeverity.Debug, entry.Exception is not null);
                    if (message is not null)
                        DiagnosticLog.Write(entry.Source, $"{entry.Severity}: {message}\n{entry.Exception}", token);
                }
                return Task.CompletedTask;
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            socket.Ready += () =>
            {
                ready.TrySetResult();
                Post(() =>
                {
                    if (client != socket || closing || busy || streamStop is not null) return;
                    RefreshServers(); UpdateControls();
                    StatusText.Text = $"Connected as {socket.CurrentUser.Username}.";
                });
                return Task.CompletedTask;
            };
            socket.Connected += () =>
            {
                Post(() =>
                {
                    if (client != socket || closing || busy) return;
                    UpdateControls();
                    if (streamStop is null && gatewayRecoveryFatal is null) StatusText.Text = "Discord gateway connected.";
                });
                return Task.CompletedTask;
            };
            socket.Disconnected += ex =>
            {
                var affected = Volatile.Read(ref streamAttempt);
                Post(() =>
                {
                    if (client != socket || closing || busy) return;
                    if (DiscordRecoveryFaults.FatalGateway(ex))
                    {
                        gatewayRecoveryFatal = $"Discord gateway refused the connection (close {DiscordRecoveryFaults.CloseCode(ex)}). Check the bot token, intents and configuration, then reconnect.";
                        streaming = recovering = false;
                        streamStop?.Cancel();
                        DiagnosticLog.Write("Recovery", gatewayRecoveryFatal);
                        StatusText.Text = gatewayRecoveryFatal;
                        UpdateControls();
                        return;
                    }
                    if (streamStop is { IsCancellationRequested: false })
                    {
                        if (affected is not null && ReferenceEquals(streamAttempt, affected))
                            InterruptStreamAttempt(affected, "Discord gateway disconnected: " + (ex?.GetType().Name ?? "connection closed"));
                        else if (!streaming)
                            UpdateControls();
                    }
                    else if (streamStop is null)
                    {
                        UpdateControls();
                        StatusText.Text = "Discord gateway reconnecting.";
                    }
                });
                return Task.CompletedTask;
            };
            socket.UserVoiceStateUpdated += (user, before, after) =>
            {
                var affected = Volatile.Read(ref streamAttempt);
                Post(() =>
                {
                    if (client != socket || !streaming || affected is null ||
                        !ReferenceEquals(streamAttempt, affected) || affected.Token.IsCancellationRequested ||
                        socket.CurrentUser?.Id != user.Id || streamStop?.IsCancellationRequested != false) return;
                    if (before.VoiceChannel?.Id != activeChannelId || after.VoiceChannel?.Id == activeChannelId) return;
                    // Respect an external move to a different channel rather
                    // than fighting the operator/moderator. A lost voice state
                    // during a connection failure is recoverable.
                    if (after.VoiceChannel is not null && socket.ConnectionState == ConnectionState.Connected)
                    {
                        streamStop.Cancel();
                        streaming = false;
                        StatusText.Text = "Bot was moved to a different voice channel. Stopping.";
                        UpdateControls();
                    }
                    else InterruptStreamAttempt(affected, "Bot lost its selected voice channel.");
                });
                return Task.CompletedTask;
            };
            await socket.LoginAsync(TokenType.Bot, token);
            await socket.StartAsync();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(35), shutdown.Token);
            RefreshServers();
            bool saved = RememberToken(token);
            StatusText.Text = $"Connected as {socket.CurrentUser.Username}. Select a voice channel." +
                (saved ? "" : " The bot token could not be saved.");
        }
        catch (Exception ex)
        {
            try { await DisconnectAsync(); } catch { }
            string message = ex.Message;
            if (!string.IsNullOrEmpty(token)) message = message.Replace(token, "[redacted]", StringComparison.Ordinal);
            StatusText.Text = $"Discord connection failed: {message}";
        }
        finally { busy = false; UpdateControls(); }
    }

    private void Post(Action action)
    {
        if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(action);
    }

    private async Task DisconnectAsync()
    {
        var socket = client;
        client = null;
        playbackCommands?.Dispose();
        playbackCommands = null;
        DiscordCommandsStatus.Text = "Connect the bot to register slash commands.";
        updatingDiscordSelections = true;
        try
        {
            ServerBox.ItemsSource = null;
            ChannelBox.ItemsSource = null;
        }
        finally { updatingDiscordSelections = false; }
        if (socket is null) return;
        await RestoreNowPlayingAsync();
        nowPlayingSessions.Clear();
        try { await socket.StopAsync(); }
        finally
        {
            try { await socket.LogoutAsync(); }
            finally { socket.Dispose(); }
        }
    }

    private void RefreshServers()
    {
        var guilds = client?.Guilds.OrderBy(g => g.Name).ToList() ?? [];
        updatingDiscordSelections = true;
        try
        {
            ServerBox.ItemsSource = guilds;
            ServerBox.SelectedItem = preferredServerId.HasValue
                ? guilds.FirstOrDefault(g => g.Id == preferredServerId)
                : guilds.FirstOrDefault();
            if (ServerBox.SelectedItem is SocketGuild guild)
                preferredServerId = guild.Id;
            RefreshChannels();
        }
        finally { updatingDiscordSelections = false; }
        _ = RegisterPlaybackCommandsAsync();
    }

    private async Task RegisterPlaybackCommandsAsync()
    {
        var commands = playbackCommands;
        if (closing || commands is null || client?.ConnectionState != ConnectionState.Connected ||
            ServerBox.SelectedItem is not SocketGuild guild) return;
        bool IsCurrent() => !closing && ReferenceEquals(commands, playbackCommands) &&
            (ServerBox.SelectedItem as SocketGuild)?.Id == guild.Id;
        DiscordCommandsStatus.Text = "Registering Discord playback commands…";
        try
        {
            await commands.EnsureRegisteredAsync(guild);
            if (IsCurrent())
                DiscordCommandsStatus.Text = "Commands ready: /play, /playlist, /like, /unlike, /nowplaying, /shuffle, /repeat, /pause, /next, /prev, /volume, /volumeup, /volumedown. Enable above and join the bot's live voice channel. Right-click the bot > Apps for playback modes.";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Discord commands", $"Registration failed: {ex.GetType().Name}.");
            if (IsCurrent())
                DiscordCommandsStatus.Text = "Could not register commands. Check the applications.commands scope, then refresh servers.";
        }
    }

    private Task<ChatPlaybackReply> ExecuteDiscordPlaybackAsync(DiscordSocketClient socket,
        SocketInteraction interaction, ChatPlaybackRequest request)
    {
        // Re-evaluate the live voice session before each outgoing playback command,
        // including the retry after Spotify device ID rotation.
        bool Allowed()
        {
            if (closing || !ReferenceEquals(client, socket) ||
                socket.ConnectionState != ConnectionState.Connected ||
                interaction.GuildId is not ulong guildId) return false;
            var guild = socket.GetGuild(guildId);
            var caller = guild?.GetUser(interaction.User.Id);
            return ChatPlaybackAccess.IsAllowed(DiscordCommandsEnabled.IsChecked == true,
                streaming && streamStop is { IsCancellationRequested: false } &&
                streamAttempt is { Token.IsCancellationRequested: false },
                (ServerBox.SelectedItem as SocketGuild)?.Id, guildId, activeChannelId,
                guild?.CurrentUser?.VoiceChannel?.Id, caller?.VoiceChannel?.Id, caller?.IsBot != false);
        }

        if (!Allowed() || streamAttempt is null)
            return Task.FromResult<ChatPlaybackReply>("Playback commands must be enabled in BadWolfAudioBot. Join the bot's active voice channel first.");
        // Volume is relay-local and does not require Spotify authorization.
        // The dispatcher serializes updates with the desktop slider.
        if (DiscordPlaybackCommands.IsVolumeCommand(request.Action))
            return Task.FromResult<ChatPlaybackReply>(ApplyStreamVolumeCommand(request));
        var caller = socket.GetGuild(interaction.GuildId!.Value)?.GetUser(interaction.User.Id);
        if (caller is null || activeChannelId is not ulong channelId)
            return Task.FromResult<ChatPlaybackReply>("Playback commands are not available in this voice session.");
        var identity = new DiscordRequestIdentity(interaction.Id, interaction.GuildId.Value, channelId,
            caller.Id, caller.Username, caller.DisplayName);
        DiscordRequestIdentity? playlistOwner = null;
        if (request.Action == ChatPlaybackAction.Playlist && request.PlaylistUserId is ulong targetId)
        {
            // Discord resolves the native User option; do not guess based on a
            // nickname or require the target to be in the active voice channel.
            var target = (interaction as SocketSlashCommand)?.Data.Options.FirstOrDefault(x => x.Name == "user")?.Value as IUser;
            if (target is null || target.Id != targetId || target.IsBot)
                return Task.FromResult<ChatPlaybackReply>("Select a Discord member using the user option.");
            var guildUser = socket.GetGuild(interaction.GuildId.Value)?.GetUser(targetId) ?? target as SocketGuildUser;
            playlistOwner = identity with { UserId = targetId, Username = target.Username,
                DisplayName = guildUser?.DisplayName ?? target.Username };
        }
        return spotifyPanel.ExecuteChatCommandAsync(request, Allowed, streamAttempt.Token, identity, playlistOwner);
    }

    internal string ApplyStreamVolumeCommand(ChatPlaybackRequest request)
    {
        if (request.Action != ChatPlaybackAction.Volume || request.Level.HasValue)
            VolumeSlider.Value = DiscordPlaybackCommands.ResolveVolume(request, VolumeSlider.Value);
        return $"Stream volume: {VolumeSlider.Value:0}%. Local volume unchanged.";
    }

    private void RefreshChannels()
    {
        var guild = ServerBox.SelectedItem as SocketGuild;
        var channels = guild?.VoiceChannels.Where(c => c is not SocketStageChannel).OrderBy(c => c.Position).ToList() ?? [];
        bool wasUpdating = updatingDiscordSelections;
        updatingDiscordSelections = true;
        try
        {
            ChannelBox.ItemsSource = channels;
            ChannelBox.SelectedItem = channels.FirstOrDefault(c => c.Id == preferredChannelId);
        }
        finally { updatingDiscordSelections = wasUpdating; }
    }

    private void Server_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingDiscordSelections && IsLoaded && ChannelBox is not null &&
            ServerBox.SelectedItem is SocketGuild guild)
        {
            if (preferredServerId != guild.Id)
            {
                preferredServerId = guild.Id;
                preferredChannelId = null;
            }
            RefreshChannels();
            _ = RegisterPlaybackCommandsAsync();
        }
    }

    private void Channel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingDiscordSelections && ChannelBox?.SelectedItem is SocketVoiceChannel channel &&
            ServerBox.SelectedItem is SocketGuild guild && channel.Guild.Id == guild.Id)
        {
            preferredServerId = guild.Id;
            preferredChannelId = channel.Id;
        }
    }

    private void RefreshChannels_Click(object sender, RoutedEventArgs e) => RefreshServers();
    private void SourceMode_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) RefreshSources(); }
    private void RefreshSources_Click(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        try
        {
            var old = SourceBox.SelectedItem as AudioSource;
            bool deviceMode = DeviceMode.IsChecked == true;
            SourceHint.Text = deviceMode
                ? "All sounds on this playback device are shared, including notifications and Discord calls. Avoid audio feedback."
                : "The selected window's audio process group is captured. For this app, the embedded browser's own process group is used. Other windows or tabs in a shared process may also be heard.";
            var sources = deviceMode ? AudioSource.Devices() : AudioSource.Windows();
            SourceBox.ItemsSource = sources;
            SourceBox.SelectedItem = deviceMode
                ? sources.FirstOrDefault(item => item.DeviceId == preferredCaptureDeviceId)
                : AudioSource.SelectAfterRefresh(sources, old, Environment.ProcessId, new WindowInteropHelper(this).Handle);
            if (deviceMode)
            {
                LocalOutputBox.ItemsSource = sources;
                LocalOutputBox.SelectedItem = sources.FirstOrDefault(item => item.DeviceId == preferredLocalOutputId);
            }
            UpdateMonitorControls();
            if (sources.Count == 0) StatusText.Text = "No sources found. Open an application or connect a playback device, then refresh.";
        }
        catch (Exception ex)
        {
            SourceBox.ItemsSource = null;
            LocalOutputBox.ItemsSource = null;
            UpdateMonitorControls();
            StatusText.Text = $"Could not enumerate audio sources: {ex.Message}";
        }
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SourceBox?.SelectedItem is AudioSource { IsDevice: true } source)
            preferredCaptureDeviceId = source.DeviceId;
        UpdateMonitorControls();
    }

    private void LocalOutput_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LocalOutputBox?.SelectedItem is AudioSource { IsDevice: true } output)
            preferredLocalOutputId = output.DeviceId;
        UpdateMonitorControls();
    }

    private void MonitorSettings_Changed(object sender, RoutedEventArgs e) => UpdateMonitorControls();

    private void UpdateMonitorControls()
    {
        if (LocalMonitorPanel is null || LocalOutputBox is null || LocalVolumeSlider is null ||
            LocalMonitorHint is null || DeviceMode is null || SourceBox is null || LocalMonitorEnabled is null) return;
        bool deviceMode = DeviceMode.IsChecked == true;
        bool enabled = LocalMonitorEnabled.IsChecked == true;
        bool idle = !busy && streamStop is null && !closing;
        LocalMonitorPanel.Visibility = deviceMode ? Visibility.Visible : Visibility.Collapsed;
        LocalMonitorEnabled.IsEnabled = deviceMode && idle;
        LocalOutputBox.IsEnabled = deviceMode && enabled && idle;
        LocalVolumeSlider.IsEnabled = deviceMode && enabled && !closing;
        var source = SourceBox.SelectedItem as AudioSource;
        var output = LocalOutputBox.SelectedItem as AudioSource;
        LocalMonitorHint.Text = enabled && !LocalAudioMonitor.IsValid(source, output)
            ? "Select two different playback endpoints: a dedicated capture cable and your local output."
            : "Route only the desired audio to the capture cable in Windows. Local monitoring runs during streaming; 0% is silent.";
    }

    private void LocalVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LocalVolumeText is not null) LocalVolumeText.Text = $"{e.NewValue:0}%";
        if (relay is not null) relay.LocalVolume = e.NewValue / 100;
    }

    private void TestWindowAudio_Click(object sender, RoutedEventArgs e)
    {
        if (busy || streamStop is not null || closing ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return;
        var dialog = new WebViewAudioDiagnosticWindow { Owner = this };
        dialog.ShowDialog();
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText is not null) VolumeText.Text = $"{e.NewValue:0}%";
        if (relay is not null) relay.Volume = e.NewValue / 100;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (busy || streamStop is not null || closing || relayCleanupFailed || gatewayRecoveryFatal is not null ||
            client?.ConnectionState != ConnectionState.Connected) return;
        if (SourceBox.SelectedItem is not AudioSource source || ChannelBox.SelectedItem is not SocketVoiceChannel channel)
        {
            StatusText.Text = "Select an audio source and a voice channel first.";
            return;
        }
        AudioSource? localOutput = null;
        if (source.IsDevice && LocalMonitorEnabled.IsChecked == true)
        {
            localOutput = LocalOutputBox.SelectedItem as AudioSource;
            if (!LocalAudioMonitor.IsValid(source, localOutput))
            {
                StatusText.Text = "Choose a local output device different from the capture device, or disable local monitoring.";
                return;
            }
        }
        if (source.IsDevice && MessageBox.Show(this,
            "All audio played on this device may be transmitted, including private calls and notifications. Start sharing it?",
            "Share playback device", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        // The confirmation dialog pumps the dispatcher; recheck intent after it closes.
        if (busy || closing || streamStop is not null || relayCleanupFailed || gatewayRecoveryFatal is not null ||
            client?.ConnectionState != ConnectionState.Connected) return;
        operation = StreamAsync(source, channel, localOutput);
        await operation;
    }

    private async Task MonitorNowPlayingAsync(DiscordNowPlaying presentation, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay = TimeSpan.FromSeconds(8);
            try
            {
                var state = await spotifyPanel.ReadPlaybackForPresenceAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (state is not null) await presentation.PublishAsync(state, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Metadata is optional: never interrupt the voice relay or
                // keep advertising a track whose current state is unknown.
                DiagnosticLog.Write("Now playing", $"Spotify status unavailable: {ex.GetType().Name}.");
                delay = ex is Spotify.SpotifyException { RetryAfter: TimeSpan retry }
                    ? (retry > TimeSpan.FromMinutes(1) ? retry : TimeSpan.FromMinutes(1))
                    : TimeSpan.FromSeconds(30);
                if (!ct.IsCancellationRequested)
                    await presentation.PublishAsync(Spotify.SpotifyPlayback.Empty, ct);
            }
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task RestoreNowPlayingAsync()
    {
        foreach (var pair in nowPlayingSessions.ToArray())
        {
            // Voice/shutdown cancellation must not cancel nickname cleanup.
            // Retain a failed restoration for another attempt before the next
            // stream or disconnect, preserving the original nickname.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await pair.Value.RestoreAsync(cleanup.Token);
            if (!pair.Value.NeedsRestore) nowPlayingSessions.Remove(pair.Key);
        }
    }

    private int SelectedStreamBufferMs => StreamQualityBox.SelectedIndex switch
    {
        0 => 100, 1 => 250, 3 => 1000, _ => StreamBufferProfile.DefaultMs
    };

    private void InterruptStreamAttempt(RelayAttempt attempt, string reason)
    {
        if (!ReferenceEquals(streamAttempt, attempt) || attempt.Token.IsCancellationRequested) return;
        recovering = true;
        streaming = false;
        attempt.Interrupt(reason);
        DiagnosticLog.Write("Recovery", reason);
        StatusText.Text = "Connection lost. Recovering the audio relay…";
        UpdateControls();
    }

    private AudioSource ResolveRecoverySource(AudioSource original)
    {
        if (original.IsDevice)
        {
            if (!AudioSource.Devices().Any(x => x.DeviceId == original.DeviceId))
                throw new RelayRecoveryException("Selected capture endpoint is unavailable.");
            return original;
        }
        // Never substitute a process with a similar name/title or reused PID.
        if (!original.IsSameWindow())
            throw new InvalidOperationException("The selected window or process closed. Select a source and start again.");
        if (original.ProcessId == Environment.ProcessId && original.Window == new WindowInteropHelper(this).Handle)
        {
            if (spotifyPanel.GetEmbeddedBrowserProcessId() is not int browserPid)
                throw new RelayRecoveryException("The embedded browser audio process is unavailable.");
            try { return original.WithCaptureRoot(browserPid); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { throw new RelayRecoveryException("The embedded browser audio process is restarting.", ex); }
        }
        return original;
    }

    private async Task StreamAsync(AudioSource source, SocketVoiceChannel channel, AudioSource? localOutput)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        streamStop = stop;
        var socket = client!;
        ulong guildId = channel.Guild.Id, channelId = channel.Id;
        int bufferMs = SelectedStreamBufferMs;
        recovering = false;
        lastDiagnostics = null;
        StreamDiagnosticsText.Text = "Waiting for audio capture…";
        activeChannelId = channelId;
        UpdateControls();
        try
        {
            await StreamRecovery.RunAsync(async attempt =>
            {
                Volatile.Write(ref streamAttempt, attempt);
                AudioRelay? activeRelay = null;
                AudioSource? capture = null;
                Task metadata = Task.CompletedTask;
                try
                {
                    attempt.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(client, socket))
                        throw new InvalidOperationException("The Discord bot connection changed. Start streaming again.");
                    // Discord.Net owns gateway reconnect/resume; never invoke
                    // Login/Start or join a voice channel while it is offline.
                    if (socket.ConnectionState != ConnectionState.Connected)
                        throw new RelayRecoveryException("Waiting for Discord gateway to reconnect.");
                    var guild = socket.GetGuild(guildId);
                    var target = guild?.GetVoiceChannel(channelId);
                    if (target is null || target is SocketStageChannel || guild?.CurrentUser is null)
                        throw new RelayRecoveryException("Original Discord voice channel is not available.");
                    var permissions = guild.CurrentUser.GetPermissions(target);
                    if (!permissions.Connect || !permissions.Speak)
                        throw new InvalidOperationException("Discord Connect or Speak permission is missing for the selected channel.");

                    capture = ResolveRecoverySource(source);
                    activeRelay = relay = new AudioRelay
                    {
                        Volume = VolumeSlider.Value / 100,
                        LocalVolume = LocalVolumeSlider.Value / 100,
                        BufferTargetMs = bufferMs,
                        NetworkMonitor = voiceUdpMonitor
                    };
                    LocalMonitorStatus.Text = localOutput is null ? "" : "Starting local monitor…";
                    StatusText.Text = (recovering ? "Recovering " : "Connecting to ") + "#" + target.Name + "…";
                    UpdateControls();
                    await RestoreNowPlayingAsync();
                    attempt.Token.ThrowIfCancellationRequested();
                    await activeRelay.RunAsync(capture, target, () =>
                    {
                        attempt.MarkLive();
                        recovering = false;
                        streaming = true;
                        UpdateControls();
                        StatusText.Text = $"LIVE • #{target.Name} • {source.Label}";
                        DiagnosticLog.Write("Recovery", $"Audio relay live in channel {channelId}.");
                        if (!nowPlayingSessions.TryGetValue(guildId, out var presentation))
                        {
                            presentation = new DiscordNowPlaying(socket, guild);
                            nowPlayingSessions.Add(guildId, presentation);
                        }
                        metadata = MonitorNowPlayingAsync(presentation, attempt.Token);
                    }, attempt.Token, localOutput, message => Post(() =>
                    {
                        if (!closing && ReferenceEquals(relay, activeRelay))
                            LocalMonitorStatus.Text = message;
                    }), stopping: () =>
                    {
                        // Revoke voice-session commands before disposing the
                        // sender, rather than after slow transport cleanup.
                        streaming = false;
                        attempt.End();
                        if (!stop.IsCancellationRequested)
                        {
                            recovering = true;
                            StatusText.Text = "Audio relay ended; completing teardown before recovery…";
                        }
                        UpdateControls();
                    });
                }
                catch (Exception ex) when (ex is not RelayCleanupException && !stop.IsCancellationRequested &&
                    (attempt.Interruption is not null || socket.ConnectionState != ConnectionState.Connected))
                {
                    throw new RelayRecoveryException(attempt.Interruption ?? "Discord gateway disconnected during the voice attempt.", ex);
                }
                catch (Exception ex) when (ex is not RelayCleanupException &&
                    capture is { IsDevice: false, CaptureRootId: > 0 } &&
                    source.ProcessId == Environment.ProcessId && source.IsSameWindow() && !capture.IsSameWindow() &&
                    !stop.IsCancellationRequested)
                {
                    throw new RelayRecoveryException("Embedded browser audio process was replaced.", ex);
                }
                finally
                {
                    streaming = false;
                    attempt.End();
                    Volatile.Write(ref streamAttempt, null);
                    UpdateControls();
                    try { await metadata; }
                    catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested) { }
                    catch (Exception ex) { DiagnosticLog.Write("Now playing", $"Monitor stopped: {ex.GetType().Name}."); }
                    if (socket.ConnectionState == ConnectionState.Connected)
                        await RestoreNowPlayingAsync();
                    relay = null;
                    LevelBar.Value = 0;
                    if (activeRelay?.Diagnostics is { } snapshot)
                    {
                        lastDiagnostics = snapshot;
                        StreamDiagnosticsText.Text = "Last session · " + snapshot.ToDisplayString();
                    }
                    LocalMonitorStatus.Text = localOutput is null ? "" : "Local monitoring stopped.";
                }
            }, (number, delay, reason) =>
            {
                recovering = true;
                string message = $"Recovery attempt {number}: {reason} Retrying in {delay.TotalSeconds:0}s.";
                StatusText.Text = message;
                DiagnosticLog.Write("Recovery", message);
                UpdateControls();
            }, stop.Token);
            StatusText.Text = gatewayRecoveryFatal ?? "Streaming stopped.";
            DiagnosticLog.Write("Recovery", "Streaming intent cancelled; no further recovery.");
        }
        catch (Exception ex)
        {
            if (ex is RelayCleanupException) relayCleanupFailed = true;
            DiagnosticLog.Write("Streaming", ex.ToString(), TokenBox.Password);
            string message = TokenBox.Password.Length == 0 ? ex.Message :
                ex.Message.Replace(TokenBox.Password, "[redacted]", StringComparison.Ordinal);
            StatusText.Text = $"Streaming failed: {message}\nLog: {DiagnosticLog.FilePath}";
        }
        finally
        {
            streaming = recovering = false;
            activeChannelId = null;
            relay = null;
            streamStop = null;
            LevelBar.Value = 0;
            UpdateControls();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        streamStop?.Cancel();
        StatusText.Text = "Stopping…";
        UpdateControls();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        VolumeSlider.IsEnabled = false;
        LocalVolumeSlider.IsEnabled = false;
        // Save both gains and explicitly chosen endpoint IDs, preserving the
        // existing theme and encrypted token. Unavailable devices never fall
        // back silently to a different endpoint.
        var next = settings with
        {
            VolumePercent = VolumeSlider.Value,
            LocalVolumePercent = LocalVolumeSlider.Value,
            StreamBufferMs = SelectedStreamBufferMs,
            DeviceCaptureMode = DeviceMode.IsChecked == true,
            CaptureDeviceId = preferredCaptureDeviceId,
            LocalMonitorEnabled = LocalMonitorEnabled.IsChecked == true,
            LocalOutputDeviceId = preferredLocalOutputId,
            DiscordServerId = preferredServerId,
            DiscordVoiceChannelId = preferredChannelId,
            DiscordCommandsEnabled = DiscordCommandsEnabled.IsChecked == true
        };
        if (next != settings) TrySaveSettings(next);
        shutdown.Cancel();
        streamStop?.Cancel();
        UpdateControls();
        StatusText.Text = "Closing…";
        Task telegramClose = StopTelegramAsync();
        Task spotifyClose = spotifyPanel.CloseAsync();
        try { await operation; await DisconnectAsync(); }
        catch { }
        finally
        {
            try { await telegramClose; } catch { }
            try { await spotifyClose; } catch { }
            meter.Stop(); shutdown.Dispose();
            allowClose = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }
}
