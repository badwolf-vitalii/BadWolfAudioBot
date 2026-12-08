using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Discord;
using Discord.WebSocket;

namespace BadWolfAudioBot;

public partial class MainWindow : Window
{
    private DiscordSocketClient? client;
    private CancellationTokenSource? streamStop;
    private AudioRelay? relay;
    private readonly CancellationTokenSource shutdown = new();
    private readonly DispatcherTimer meter = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Task operation = Task.CompletedTask;
    private bool busy, streaming, closing, allowClose;
    private ulong? activeChannelId;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        meter.Tick += (_, _) => LevelBar.Value = relay?.Peak ?? 0;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            WindowMode.IsEnabled = false;
            DeviceMode.IsChecked = true;
        }
        TokenBox.Password = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN") ?? "";
        RefreshSources();
        UpdateControls();
        meter.Start();
    }

    private void UpdateControls()
    {
        bool connected = client is not null;
        bool idle = !busy && streamStop is null && !closing;
        LoginButton.IsEnabled = idle;
        LoginButton.Content = connected ? "Disconnect bot" : "Connect bot";
        TokenBox.IsEnabled = idle && !connected;
        ServerBox.IsEnabled = ChannelBox.IsEnabled = RefreshChannelsButton.IsEnabled = idle && connected;
        DeviceMode.IsEnabled = SourceBox.IsEnabled = RefreshSourcesButton.IsEnabled = idle;
        WindowMode.IsEnabled = idle && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);
        StartButton.IsEnabled = idle && connected && client!.ConnectionState == ConnectionState.Connected;
        StopButton.IsEnabled = streamStop is { IsCancellationRequested: false } && !closing;
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (busy || streamStop is not null || closing) return;
        operation = ToggleConnectionAsync();
        await operation;
    }

    private async Task ToggleConnectionAsync()
    {
        busy = true;
        UpdateControls();
        string? token = null;
        try
        {
            if (client is not null)
            {
                await DisconnectAsync();
                StatusText.Text = "Bot disconnected.";
                return;
            }
            token = TokenBox.Password.Trim();
            if (token.Length == 0) { StatusText.Text = "Enter your Discord bot token."; return; }
            NativeVoiceDependencies.Validate(AppContext.BaseDirectory);
            DiagnosticLog.Write("Discord.Net", $"Native libdave SHA256: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "libdave.dll"))))}");
            DiagnosticLog.Write("Discord.Net", $"WebSocket: {typeof(DiscordSocketClient).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion}; DAVE: {typeof(Discord.LibDave.Dave).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion}");
            TokenBox.Clear();
            StatusText.Text = "Connecting to Discord…";
            var socket = new DiscordSocketClient(new DiscordSocketConfig
            {
                GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates,
                ConnectionTimeout = 30000,
                LogLevel = LogSeverity.Debug,
                UdpSocketProvider = () => new GuardedUdpSocket()
            });
            client = socket;
            socket.Log += entry =>
            {
                if (entry.Source.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) ||
                    entry.Source.StartsWith("Dave", StringComparison.OrdinalIgnoreCase) ||
                    entry.Severity <= LogSeverity.Warning)
                {
                    DiagnosticLog.Write(entry.Source, $"{entry.Severity}: {entry.Message}\n{entry.Exception}", token);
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
            socket.Disconnected += _ =>
            {
                Post(() =>
                {
                    if (client != socket || closing || busy) return;
                    streamStop?.Cancel();
                    UpdateControls();
                    StatusText.Text = "Discord gateway disconnected; streaming stopped.";
                });
                return Task.CompletedTask;
            };
            socket.UserVoiceStateUpdated += (user, before, after) =>
            {
                Post(() =>
                {
                    if (client != socket || !streaming || socket.CurrentUser?.Id != user.Id) return;
                    if (before.VoiceChannel?.Id == activeChannelId && after.VoiceChannel?.Id != activeChannelId)
                    {
                        streamStop?.Cancel();
                        StatusText.Text = "Bot left the selected voice channel. Stopping…";
                    }
                });
                return Task.CompletedTask;
            };
            await socket.LoginAsync(TokenType.Bot, token);
            await socket.StartAsync();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(35), shutdown.Token);
            RefreshServers();
            StatusText.Text = $"Connected as {socket.CurrentUser.Username}. Select a voice channel.";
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
        ServerBox.ItemsSource = null;
        ChannelBox.ItemsSource = null;
        if (socket is null) return;
        try { await socket.StopAsync(); }
        finally
        {
            try { await socket.LogoutAsync(); }
            finally { socket.Dispose(); }
        }
    }

    private void RefreshServers()
    {
        ulong? selected = (ServerBox.SelectedItem as SocketGuild)?.Id;
        var guilds = client?.Guilds.OrderBy(g => g.Name).ToList() ?? [];
        ServerBox.ItemsSource = guilds;
        ServerBox.SelectedItem = guilds.FirstOrDefault(g => g.Id == selected) ?? guilds.FirstOrDefault();
        RefreshChannels();
    }

    private void RefreshChannels()
    {
        ulong? selected = (ChannelBox.SelectedItem as SocketVoiceChannel)?.Id;
        var guild = ServerBox.SelectedItem as SocketGuild;
        var channels = guild?.VoiceChannels.Where(c => c is not SocketStageChannel).OrderBy(c => c.Position).ToList() ?? [];
        ChannelBox.ItemsSource = channels;
        ChannelBox.SelectedItem = channels.FirstOrDefault(c => c.Id == selected);
    }

    private void Server_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && ChannelBox is not null) RefreshChannels();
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
                : "Only the selected window's process and child processes are captured. Other windows or tabs in that process may also be heard.";
            var sources = deviceMode ? AudioSource.Devices() : AudioSource.Windows();
            SourceBox.ItemsSource = sources;
            SourceBox.SelectedItem = sources.FirstOrDefault(x => old is not null &&
                (x.IsDevice ? x.DeviceId == old.DeviceId : x.Window == old.Window && x.ProcessId == old.ProcessId && x.ProcessStartedUtc == old.ProcessStartedUtc));
            if (sources.Count == 0) StatusText.Text = "No sources found. Open an application or connect a playback device, then refresh.";
        }
        catch (Exception ex)
        {
            SourceBox.ItemsSource = null;
            StatusText.Text = $"Could not enumerate audio sources: {ex.Message}";
        }
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText is not null) VolumeText.Text = $"{e.NewValue:0}%";
        if (relay is not null) relay.Volume = e.NewValue / 100;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (busy || streamStop is not null || closing || client?.ConnectionState != ConnectionState.Connected) return;
        if (SourceBox.SelectedItem is not AudioSource source || ChannelBox.SelectedItem is not SocketVoiceChannel channel)
        {
            StatusText.Text = "Select an audio source and a voice channel first.";
            return;
        }
        if (source.IsDevice && MessageBox.Show(this,
            "All audio played on this device may be transmitted, including private calls and notifications. Start sharing it?",
            "Share playback device", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        operation = StreamAsync(source, channel);
        await operation;
    }

    private async Task StreamAsync(AudioSource source, SocketVoiceChannel channel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        streamStop = stop;
        relay = new AudioRelay { Volume = VolumeSlider.Value / 100 };
        activeChannelId = channel.Id;
        UpdateControls();
        StatusText.Text = $"Connecting to #{channel.Name}…";
        try
        {
            await relay.RunAsync(source, channel, () =>
            {
                streaming = true;
                StatusText.Text = $"LIVE • #{channel.Name} • {source.Label}";
            }, stop.Token);
            StatusText.Text = "Streaming stopped.";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Streaming", ex.ToString());
            StatusText.Text = $"Streaming failed: {ex.Message}\nLog: {DiagnosticLog.FilePath}";
        }
        finally
        {
            streaming = false;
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
        shutdown.Cancel();
        streamStop?.Cancel();
        UpdateControls();
        StatusText.Text = "Closing…";
        try { await operation; await DisconnectAsync(); }
        catch { }
        finally
        {
            meter.Stop(); shutdown.Dispose();
            allowClose = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }
}
