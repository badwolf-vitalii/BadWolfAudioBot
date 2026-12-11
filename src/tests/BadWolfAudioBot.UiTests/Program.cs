using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BadWolfAudioBot;
using Microsoft.Data.Sqlite;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--startup-spotify")
        {
            RunStartupSpotifyTest();
            return;
        }
        if (args.Length == 1 && args[0] == "--diagnostic-browser")
        {
            RunDiagnosticBrowserTest();
            return;
        }
        string directory = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.UiTests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        var store = new SettingsStore(path);
        string? environmentToken = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN");
        Environment.SetEnvironmentVariable("DISCORD_BOT_TOKEN", null);
        const string dummy = "non-secret-ui-smoke-test-token";
        try
        {
            store.Save(new AppSettings { DarkTheme = true, ProtectedBotToken = SettingsStore.ProtectToken(dummy), VolumePercent = 24, LocalVolumePercent = 17, StreamBufferMs = 1000 });
            var app = new App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var spotifyStore = new BadWolfAudioBot.Spotify.SettingsStore(Path.Combine(directory, "spotify-settings.json"));
            const string clientId = "0123456789abcdef0123456789abcdef";
            spotifyStore.Save(new BadWolfAudioBot.Spotify.ControllerSettings { ClientId = clientId, DarkTheme = false });
            var window = new MainWindow(store, spotifyStore);
            Check(Find<CheckBox>(window, "DiscordCommandsEnabled").IsChecked == false,
                "remote playback permission is off at launch");
            CheckDiscordCommands();
            var password = Find<PasswordBox>(window, "TokenBox");
            var toggle = Find<Button>(window, "ThemeToggle");
            var source = Find<ComboBox>(window, "SourceBox");
            var slider = Find<Slider>(window, "VolumeSlider");
            var level = Find<ProgressBar>(window, "LevelBar");
            var quality = Find<ComboBox>(window, "StreamQualityBox");
            Check(quality.Items.Count == 4 && quality.SelectedIndex == 3 && quality.IsEnabled &&
                Find<TextBlock>(window, "StreamDiagnosticsText").Text.Contains("statistics"),
                "streaming profile and diagnostic panel load with saved preference");

            Check(typeof(MainWindow).Assembly.GetName().Version?.ToString(3) == "0.8.0",
                "application assembly version");
            Check(window.Icon is BitmapSource { PixelWidth: >= 16, PixelHeight: >= 16 },
                "custom WPF window icon loaded");
            using (var iconStream = Application.GetResourceStream(new Uri(
                "pack://application:,,,/BadWolfAudioBot;component/Assets/BadWolfAudioBot.ico"))?.Stream
                ?? throw new Exception("Missing embedded application icon"))
            using (var reader = new BinaryReader(iconStream))
            {
                Check(reader.ReadUInt16() == 0 && reader.ReadUInt16() == 1, "valid ICO resource");
                int count = reader.ReadUInt16();
                var sizes = new List<int>();
                for (int i = 0; i < count; i++)
                {
                    int width = reader.ReadByte();
                    int height = reader.ReadByte();
                    Check(width == height, "square icon frame");
                    sizes.Add(width == 0 ? 256 : width);
                    reader.ReadBytes(6);
                    uint length = reader.ReadUInt32(), offset = reader.ReadUInt32();
                    Check(length > 0 && (long)offset + length <= iconStream.Length, "valid ICO frame boundaries");
                }
                Check(sizes.SequenceEqual(new[] { 16, 24, 32, 48, 64, 128, 256 }), "all Windows icon sizes embedded");
            }
            Check(password.Password == dummy, "saved token loaded into password field");
            Check(slider.Value == 24 && Find<TextBlock>(window, "VolumeText").Text == "24%",
                "saved volume loaded into slider and label");
            var localSlider = Find<Slider>(window, "LocalVolumeSlider");
            Check(localSlider.Value == 17 && Find<TextBlock>(window, "LocalVolumeText").Text == "17%",
                "local monitoring gain loaded separately");
            Check(window.ApplyStreamVolumeCommand(new(ChatPlaybackAction.Volume, Level: 35)).Contains("35%") &&
                slider.Value == 35 && localSlider.Value == 17, "Discord volume updates only streaming slider");
            Check(window.ApplyStreamVolumeCommand(new(ChatPlaybackAction.Volume)).Contains("35%") && slider.Value == 35,
                "Discord volume query does not change gain");
            Check(window.ApplyStreamVolumeCommand(new(ChatPlaybackAction.VolumeUp)).Contains("45%") &&
                window.ApplyStreamVolumeCommand(new(ChatPlaybackAction.VolumeDown)).Contains("35%") &&
                localSlider.Value == 17, "Discord volume adjustments independent of local gain");
            slider.Value = 24;
            var cable = new AudioSource("Cable", "cable");
            var speakers = new AudioSource("Headphones", "headphones");
            Check(LocalAudioMonitor.IsValid(cable, speakers) &&
                !LocalAudioMonitor.IsValid(cable, cable) &&
                !LocalAudioMonitor.IsValid(cable, new AudioSource("Same", "CABLE")) &&
                !LocalAudioMonitor.IsValid(new AudioSource("Window", null), speakers) &&
                !LocalAudioMonitor.IsValid(cable, null), "local monitor rejects invalid or same endpoint");
            CheckSourceSelection();
            Check(ColorOf(window.Background) == Color.FromRgb(0x10, 0x17, 0x22), "saved dark theme loaded");
            Check(!Find<Button>(window, "StartButton").IsEnabled, "start disabled offline");
            Check(Find<Button>(window, "TestWindowAudioButton").IsEnabled ==
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348), "window audio diagnostic available on supported Windows");
            var diagnostic = new WebViewAudioDiagnosticWindow();
            var diagnosticBrowser = (Microsoft.Web.WebView2.Wpf.WebView2)diagnostic.FindName("TestBrowser");
            Check(diagnosticBrowser.CreationProperties.UserDataFolder == WebViewAudioDiagnosticWindow.TestProfilePath &&
                diagnosticBrowser.CreationProperties.UserDataFolder != BadWolfAudioBot.Spotify.SpotifyPanel.BrowserProfilePath,
                "diagnostic uses a separate browser profile");
            Check(diagnosticBrowser.Source is null && WebViewAudioDiagnosticWindow.LocalPage.Contains("440") &&
                !WebViewAudioDiagnosticWindow.LocalPage.Contains("https://"), "diagnostic is local and initializes lazily");
            var playTone = Find<Button>(diagnostic, "PlayToneButton");
            Check(playTone.Content.Equals("Play test tone") && playTone.Visibility == Visibility.Visible &&
                !playTone.IsEnabled, "native test button visible before browser initialization");
            diagnosticBrowser.Dispose();

            ApplyLayout(window);
            var headerTabs = Find<FrameworkElement>(window, "HeaderTabs");
            var identity = Find<FrameworkElement>(window, "AppIdentity");
            var header = Find<FrameworkElement>(window, "CompactHeader");
            var version = Find<TextBlock>(window, "VersionText");
            var start = Find<Button>(window, "StartButton");
            var stop = Find<Button>(window, "StopButton");
            var streamControls = Find<FrameworkElement>(window, "StreamControls");
            var root = (FrameworkElement)window.Content;
            void LayoutAt(double width)
            {
                root.Measure(new Size(width, 600));
                root.Arrange(new Rect(0, 0, width, 600));
                root.UpdateLayout();
            }
            Rect HeaderBounds(FrameworkElement element) =>
                new Rect(element.TranslatePoint(new Point(), header), new Size(element.ActualWidth, element.ActualHeight));
            void CheckHeaderBounds()
            {
                var elements = new FrameworkElement[] { identity, headerTabs, start, stop, toggle };
                var bounds = elements.Select(HeaderBounds).ToArray();
                var area = new Rect(0, 0, header.ActualWidth, header.ActualHeight);
                Check(bounds.All(b => b.Width > 0 && b.Height > 0 && area.Contains(b)),
                    "all header controls fit within the header");
                for (int i = 0; i < bounds.Length; i++)
                    for (int j = i + 1; j < bounds.Length; j++)
                    {
                        var intersection = Rect.Intersect(bounds[i], bounds[j]);
                        Check(intersection.IsEmpty || intersection.Width < 0.1 || intersection.Height < 0.1,
                            "header controls do not overlap");
                    }
            }
            LayoutAt(1000);
            Check(ReferenceEquals(start.Parent, streamControls) && ReferenceEquals(stop.Parent, streamControls),
                "streaming controls belong to the common header");
            Check(header.ActualHeight <= 48 && version.Text == "v0.8.0", "single compact header row at normal width");
            CheckHeaderBounds();
            LayoutAt(580);
            Check(headerTabs.ActualWidth >= 192 && header.ActualHeight > 48 &&
                HeaderBounds(start).Top >= HeaderBounds(headerTabs).Bottom - 0.1,
                "streaming controls wrap beneath tabs at minimum width");
            CheckHeaderBounds();
            LayoutAt(1000);
            Check(header.ActualHeight <= 48, "header returns to one row after enlarging the window");
            ApplyLayout(window);
            foreach (var control in new Control[] { password, source, slider, level, toggle })
                control.ApplyTemplate();
            Check(password.Template.FindName("PART_ContentHost", password) is not null, "password editor template");
            Check(source.Template.FindName("PART_Popup", source) is not null, "combo box template");
            Check(slider.Template.FindName("PART_Track", slider) is not null, "volume slider template");
            Check(level.Template.FindName("PART_Indicator", level) is not null, "level meter template");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(!store.Load().DarkTheme && ColorOf(window.Background) == Color.FromRgb(0xF3, 0xF5, 0xF9),
                "light theme applied and saved");
            Check(ColorOf(password.Foreground) == Color.FromRgb(0x18, 0x23, 0x38), "password text updates to light palette");
            Check(ColorOf(Find<CheckBox>(window, "DiscordCommandsEnabled").Foreground) == Color.FromRgb(0x18, 0x23, 0x38),
                "checkbox follows light theme");
            Check(SettingsStore.ReadToken(store.Load()) == dummy, "theme switch preserves saved credential");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(store.Load().DarkTheme && ColorOf(password.Foreground) == Color.FromRgb(0xE8, 0xED, 0xF6),
                "dark theme reapplied to controls");
            Check(ColorOf(Find<CheckBox>(window, "LocalMonitorEnabled").Foreground) == Color.FromRgb(0xE8, 0xED, 0xF6),
                "monitor checkbox follows dark theme");
            var tabs = Find<TabControl>(window, "MainTabs");
            Check(tabs.Items.Count == 3 && ((TabItem)tabs.Items[0]).Header.Equals("Audio relay")
                && ((TabItem)tabs.Items[1]).Header.Equals("Spotify") && ((TabItem)tabs.Items[2]).Header.Equals("Telegram"), "one window with three tabs");
            tabs.SelectedIndex = 2;
            ApplyLayout(window);
            Check(Find<ContentPresenter>(window, "TelegramContent").Visibility == Visibility.Visible &&
                Find<ContentPresenter>(window, "SpotifyContent").Visibility == Visibility.Hidden &&
                Find<ContentPresenter>(window, "AudioContent").Visibility == Visibility.Hidden &&
                Find<Button>(window, "TelegramStartButton").IsEnabled && !Find<Button>(window, "TelegramStopButton").IsEnabled &&
                Find<PasswordBox>(window, "TelegramTokenBox").Password.Length == 0,
                "Telegram tab is independently available and disabled by default");
            var host = Find<ContentControl>(window, "SpotifyHost");
            var spotify = host.Content as BadWolfAudioBot.Spotify.SpotifyPanel
                ?? throw new Exception("Spotify tab does not contain its controller");
            tabs.SelectedIndex = 1;
            ApplyLayout(window);
            var spotifyId = (TextBox)spotify.FindName("ClientIdBox");
            var query = (TextBox)spotify.FindName("SearchBox");
            var browser = spotify.FindName("SpotifyBrowser") as Microsoft.Web.WebView2.Wpf.WebView2
                ?? throw new Exception("Missing embedded Spotify WebView2");
            Check(browser.CreationProperties.UserDataFolder ==
                BadWolfAudioBot.Spotify.SpotifyPanel.BrowserProfilePath, "persistent embedded browser profile");
            Check(browser.Source is null, "browser initializes only on a loaded window");
            Check(query.IsEnabled && !((Button)spotify.FindName("PlayButton")).IsEnabled,
                "search remains editable without API authorization but execution is disabled");
            Check(BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(1200, 800) == 1 &&
                BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(1920, 384) == 0.60 &&
                BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(480, 800) == 0.50 &&
                BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(100, 100) == 0.25 &&
                BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(0, 0) == 1,
                "automatic web player zoom respects width, height, normal and minimum scale");
            var connectDevices = (ComboBox)spotify.FindName("DeviceBox");
            var oldEdge = new BadWolfAudioBot.Spotify.SpotifyDevice("old-edge", "Web Player (Microsoft Edge)", true, "computer");
            connectDevices.ItemsSource = new[] { oldEdge };
            connectDevices.SelectedItem = oldEdge;
            spotify.BeginBrowserNavigation(1);
            Check(query.IsEnabled && !((Button)spotify.FindName("PlayButton")).IsEnabled,
                "navigation leaves search editor enabled and blocks playback");
            Check(connectDevices.SelectedItem is null && connectDevices.Items.Count == 0,
                "top-level browser navigation clears cached Connect ID");
            spotify.BeginBrowserNavigation(2);
            Check(!spotify.CompleteBrowserNavigation(1, true),
                "overlapping older navigation cannot mark current page ready");
            Check(spotify.CompleteBrowserNavigation(2, true) &&
                !spotify.CompleteBrowserNavigation(2, true), "only latest navigation completion processed once");
            // No real Spotify authorization in UI tests; no HTTP requests are issued.
            ((Button)spotify.FindName("ForgetButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var apiSettings = (Expander)spotify.FindName("ApiSettings");
            var playbackToolbar = (Border)spotify.FindName("PlaybackToolbar");
            var transport = (Panel)spotify.FindName("Transport");
            Check(ReferenceEquals(playbackToolbar.Parent, apiSettings.Parent) &&
                ReferenceEquals(((FrameworkElement)transport.Parent).Parent, playbackToolbar) &&
                Grid.GetRow(playbackToolbar) < Grid.GetRow(apiSettings),
                "playback controls are outside and above collapsible API settings");
            Check(transport.Children.OfType<Button>().Select(b => (string)b.Tag)
                .SequenceEqual(new[] { "Previous", "Pause", "Resume", "Next" }),
                "all four playback commands remain available");
            apiSettings.IsExpanded = false;
            ApplyLayout(window);
            Check(transport.Visibility == Visibility.Visible && transport.ActualHeight > 0,
                "playback toolbar has layout space with settings collapsed");
            apiSettings.IsExpanded = true;
            ApplyLayout(window);
            Check(transport.Visibility == Visibility.Visible && transport.ActualHeight > 0,
                "playback toolbar has layout space with settings expanded");
            var accountCard = (Border)spotify.FindName("SpotifyAccountCard");
            var deviceCard = (Border)spotify.FindName("SpotifyDeviceCard");
            var apiColumns = (Grid)spotify.FindName("ApiSettingsColumns");
            var connectButton = (Button)spotify.FindName("ConnectButton");
            var forgetButton = (Button)spotify.FindName("ForgetButton");
            var refreshButton = (Button)spotify.FindName("RefreshButton");
            Check(ReferenceEquals(accountCard.Parent, apiColumns) && ReferenceEquals(deviceCard.Parent, apiColumns) &&
                Grid.GetColumn(accountCard) == 0 && Grid.GetColumn(deviceCard) == 2,
                "Spotify account and Connect device occupy separate columns");
            foreach (double width in new[] { 1000d, 750d, 580d })
            {
                LayoutAt(width);
                Point accountOrigin = accountCard.TranslatePoint(new Point(), apiColumns);
                Point deviceOrigin = deviceCard.TranslatePoint(new Point(), apiColumns);
                Check(accountCard.ActualWidth > deviceCard.ActualWidth && deviceCard.ActualWidth > 0 &&
                    Math.Abs(accountOrigin.Y - deviceOrigin.Y) < 1 &&
                    accountOrigin.X + accountCard.ActualWidth <= deviceOrigin.X &&
                    deviceOrigin.X + deviceCard.ActualWidth <= apiColumns.ActualWidth + 1,
                    "both API cards align side by side within the available width: " + width);
                bool FitsHorizontally(FrameworkElement element, Border card)
                {
                    Point position = element.TranslatePoint(new Point(), card);
                    return element.ActualWidth > 0 && position.X >= -1 &&
                        position.X + element.ActualWidth <= card.ActualWidth + 1;
                }
                Check(FitsHorizontally(spotifyId, accountCard) && FitsHorizontally(connectButton, accountCard) &&
                    FitsHorizontally(forgetButton, accountCard) && FitsHorizontally(connectDevices, deviceCard) &&
                    FitsHorizontally(refreshButton, deviceCard),
                    "all Spotify settings inputs and buttons fit their columns: " + width);
            }
            apiSettings.IsExpanded = false;
            ApplyLayout(window);
            Check(spotifyId.Text == clientId, "existing Spotify settings loaded inside main window");
            Check(ColorOf(spotifyId.Foreground) == Color.FromRgb(0xE8, 0xED, 0xF6), "Spotify uses main dark palette, not its old theme");
            query.Text = "test query";
            slider.Value = 42;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(ColorOf(spotifyId.Foreground) == Color.FromRgb(0x18, 0x23, 0x38), "Spotify follows global light theme");
            Check(spotifyStore.Load().ClientId == clientId, "theme change preserves Spotify settings");
            Check(start.Visibility == Visibility.Visible && stop.Visibility == Visibility.Visible &&
                start.ActualHeight > 0 && stop.ActualHeight > 0 && !start.IsEnabled && !stop.IsEnabled,
                "both global streaming controls remain visible and disabled offline on Spotify tab");
            tabs.SelectedIndex = 0;
            ApplyLayout(window);
            Check(password.Password == dummy && slider.Value == 42, "audio tab state retained");
            tabs.SelectedIndex = 1;
            ApplyLayout(window);
            Check(ReferenceEquals(host.Content, spotify) && query.Text == "test query" && ReferenceEquals(browser, spotify.FindName("SpotifyBrowser")), "Spotify panel, browser and query retained across tabs");
            tabs.SelectedIndex = 0;
            ApplyLayout(window);
            Find<CheckBox>(window, "DiscordCommandsEnabled").IsChecked = true;
            localSlider.Value = 23;
            quality.SelectedIndex = 1;
            CloseAndPump(window);
            Check(store.Load().StreamBufferMs == 250, "streaming profile saved on close");
            Check(store.Load().DiscordCommandsEnabled && store.Load().LocalVolumePercent == 23,
                "persist remote-command permission and local volume");
            Check(store.Load().VolumePercent == 42 && SettingsStore.ReadToken(store.Load()) == dummy &&
                !store.Load().DarkTheme, "closing saves final volume and preserves token and theme");

            var reopened = new MainWindow(store, spotifyStore);
            Check(Find<ComboBox>(reopened, "StreamQualityBox").SelectedIndex == 1,
                "restart restores streaming buffer profile");
            Check(Find<CheckBox>(reopened, "DiscordCommandsEnabled").IsChecked == true &&
                Find<Slider>(reopened, "LocalVolumeSlider").Value == 23,
                "restart restores remote-command permission and local gain");
            Check(Find<Slider>(reopened, "VolumeSlider").Value == 42 &&
                Find<TextBlock>(reopened, "VolumeText").Text == "42%", "restart restores final volume");
            Find<Slider>(reopened, "VolumeSlider").Value = 0;
            Find<Button>(reopened, "ForgetTokenButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Find<PasswordBox>(reopened, "TokenBox").Password.Length == 0 &&
                SettingsStore.ReadToken(store.Load()) is null &&
                Find<CheckBox>(reopened, "DiscordCommandsEnabled").IsChecked == false &&
                !store.Load().DiscordCommandsEnabled, "forget removes saved token and remote permission");
            CloseAndPump(reopened);
            var muted = new MainWindow(store, spotifyStore);
            Check(Find<Slider>(muted, "VolumeSlider").Value == 0 &&
                Find<TextBlock>(muted, "VolumeText").Text == "0%", "restart restores muted volume");
            CloseAndPump(muted);
            app.Shutdown();
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISCORD_BOT_TOKEN", environmentToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void CloseAndPump(MainWindow window)
    {
        bool closed = false;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => frame.Continue = false;
        window.Closed += (_, _) => { closed = true; frame.Continue = false; };
        try
        {
            timer.Start();
            window.Close();
            if (!closed) Dispatcher.PushFrame(frame);
            Check(closed, "window closes after saving preferences");
        }
        finally { timer.Stop(); }
    }

    private static void CheckSourceSelection()
    {
        var started = DateTime.UnixEpoch.AddDays(1);
        var other = new AudioSource("Another app", null, 20, (nint)200, started);
        var sameProcessOtherWindow = new AudioSource("Another window of this app", null, 10, (nint)101, started);
        var own = new AudioSource("BadWolfAudioBot", null, 10, (nint)100, started);
        var sameTitle = new AudioSource("BadWolfAudioBot", null, 30, (nint)300, started);
        var device = new AudioSource("Speakers", "endpoint-1");
        AudioSource[] windows = [other, sameProcessOtherWindow, sameTitle, own];
        Check(AudioSource.SelectAfterRefresh(windows, null, 10, (nint)100) == own,
            "default selects exact main window of current instance");
        Check(AudioSource.SelectAfterRefresh(windows, other, 10, (nint)100) == other,
            "refresh preserves manually selected window");
        Check(AudioSource.SelectAfterRefresh(windows, other with { ProcessStartedUtc = DateTime.UnixEpoch }, 10, (nint)100) == own,
            "stale window identity falls back to own window");
        Check(AudioSource.SelectAfterRefresh(windows, device, 10, (nint)100) == own,
            "switching to window mode defaults to own window");
        Check(AudioSource.SelectAfterRefresh([other, sameProcessOtherWindow, sameTitle], null, 10, (nint)100) is null,
            "no unrelated window automatically selected");
        Check(AudioSource.SelectAfterRefresh([device], own, 10, (nint)100) is null &&
            AudioSource.SelectAfterRefresh([device], device, 10, (nint)100) == device,
            "output device mode does not auto-select a new endpoint");
    }

    // Real main-window startup with a hidden WebView2 and fake personal API.
    // The local page and isolated profile do not contact Spotify.
    private static void CheckDiscordCommands()
    {
        var builders = DiscordPlaybackCommands.BuildCommands();
        Check(builders.Select(x => x.Name).SequenceEqual(new[] { "play", "playlist", "like", "unlike", "nowplaying", "shuffle", "repeat", "pause", "next", "prev", "volume", "volumeup", "volumedown" }),
            "all thirteen Discord slash commands");
        Check(!DiscordPlaybackCommands.TryParse("stop", null, out _) &&
            !DiscordPlaybackCommands.TryParse("resume", null, out _) &&
            DiscordPlaybackCommands.IsRetiredCommand("stop", Discord.ApplicationCommandType.Slash) &&
            DiscordPlaybackCommands.IsRetiredCommand("resume", Discord.ApplicationCommandType.Slash) &&
            !DiscordPlaybackCommands.IsRetiredCommand("stop", Discord.ApplicationCommandType.User) &&
            !DiscordPlaybackCommands.IsRetiredCommand("resume", Discord.ApplicationCommandType.User) &&
            !DiscordPlaybackCommands.IsRetiredCommand("Play / Resume", Discord.ApplicationCommandType.User) &&
            !DiscordPlaybackCommands.IsRetiredCommand("play", Discord.ApplicationCommandType.Slash) &&
            !DiscordPlaybackCommands.IsRetiredCommand("pause", Discord.ApplicationCommandType.Slash),
            "retire only obsolete stop and resume slash commands");
        Check(builders[0].Options.Count == 1 && builders[0].Options[0].Name == "song" &&
            builders[0].Options[0].IsRequired != true && builders[0].Options[0].MaxLength == 500,
            "optional song argument");
        var playlistOptions = builders.Single(b => b.Name == "playlist").Options;
        Check(playlistOptions.Count == 2 && playlistOptions[0].Name == "user" &&
            playlistOptions[0].Type == Discord.ApplicationCommandOptionType.User &&
            playlistOptions[0].IsRequired != true && playlistOptions[1].Name == "name" &&
            playlistOptions[1].Type == Discord.ApplicationCommandOptionType.String && playlistOptions[1].IsRequired != true,
            "playlist has native Discord member mention and optional name arguments");
        Check(DiscordPlaybackCommands.TryParse("playlist", null, out var own) &&
            own == new ChatPlaybackRequest(ChatPlaybackAction.Playlist), "parse own playlist");
        Check(DiscordPlaybackCommands.TryParse("playlist", null, null, 123, null, out var member) &&
            member == new ChatPlaybackRequest(ChatPlaybackAction.Playlist, PlaylistUserId: 123), "parse mentioned user playlist");
        Check(DiscordPlaybackCommands.TryParse("playlist", null, null, null, "  Rock Mix  ", out var named) &&
            named == new ChatPlaybackRequest(ChatPlaybackAction.Playlist, PlaylistName: "Rock Mix") &&
            !DiscordPlaybackCommands.TryParse("playlist", null, null, 123, "Rock Mix", out _) &&
            !DiscordPlaybackCommands.TryParse("playlist", null, null, null, " ", out _) &&
            !DiscordPlaybackCommands.TryParse("playlist", null, null, null, new string('x', 251), out _),
            "parse playlist name and reject conflicting or invalid arguments");
        var shuffleOptions = builders.Single(b => b.Name == "shuffle").Options;
        var repeatOptions = builders.Single(b => b.Name == "repeat").Options;
        Check(shuffleOptions.Count == 1 && shuffleOptions[0].Name == "state" && shuffleOptions[0].Choices.Count == 3 &&
            repeatOptions.Count == 1 && repeatOptions[0].Name == "mode" && repeatOptions[0].Choices.Count == 4,
            "shuffle and repeat offer native Discord mode choices");
        Check(DiscordPlaybackCommands.TryParse("shuffle", null, out var toggleShuffle) &&
            toggleShuffle == new ChatPlaybackRequest(ChatPlaybackAction.Shuffle), "parse shuffle toggle");
        Check(DiscordPlaybackCommands.TryParse("repeat", null, null, null, null, "context", out var repeatContext) &&
            repeatContext == new ChatPlaybackRequest(ChatPlaybackAction.Repeat, Mode: "context") &&
            !DiscordPlaybackCommands.TryParse("shuffle", null, null, null, null, "track", out _) &&
            !DiscordPlaybackCommands.TryParse("repeat", null, null, null, null, "on", out _),
            "parse explicit playback modes and reject invalid choices");
        var menus = DiscordPlaybackCommands.BuildContextCommands();
        Check(menus.Select(x => x.Name).SequenceEqual(new[] { "Play / Resume", "Pause", "Next", "Previous", "Toggle Shuffle", "Cycle Repeat", "Playback status" }),
            "register seven user context menu commands");
        foreach (var menu in menus) _ = menu.Build();
        foreach (var (name, action) in new[]
        {
            ("Play / Resume", ChatPlaybackAction.Resume), ("Pause", ChatPlaybackAction.Pause),
            ("Next", ChatPlaybackAction.Next), ("Previous", ChatPlaybackAction.Previous)
        })
        {
            Check(DiscordPlaybackCommands.TryParseContext(name, 10, 10, out var transport) &&
                transport == new ChatPlaybackRequest(action) &&
                !DiscordPlaybackCommands.TryParseContext(name, 10, 11, out _),
                "context transport maps only the bot target: " + name);
        }
        Check(DiscordPlaybackCommands.TryParseContext("Toggle Shuffle", 10, 10, out var menuShuffle) &&
            menuShuffle == new ChatPlaybackRequest(ChatPlaybackAction.Shuffle) &&
            DiscordPlaybackCommands.TryParseContext("Cycle Repeat", 10, 10, out var menuRepeat) &&
            menuRepeat == new ChatPlaybackRequest(ChatPlaybackAction.Repeat) &&
            DiscordPlaybackCommands.TryParseContext("Playback status", 10, 10, out var menuStatus) &&
            menuStatus == new ChatPlaybackRequest(ChatPlaybackAction.NowPlaying) &&
            !DiscordPlaybackCommands.TryParseContext("Toggle Shuffle", 10, 11, out _) &&
            !DiscordPlaybackCommands.TryParseContext("Toggle Shuffle", null, 10, out _),
            "context commands only target the connected bot and reuse playback actions");
        foreach (var builder in builders) _ = builder.Build();
        Check(DiscordPlaybackCommands.TryParse("like", null, out var like) &&
            like == new ChatPlaybackRequest(ChatPlaybackAction.Like), "parse like command");
        Check(DiscordPlaybackCommands.TryParse("unlike", null, out var unlike) &&
            unlike == new ChatPlaybackRequest(ChatPlaybackAction.Unlike), "parse unlike command");
        Check(DiscordPlaybackCommands.TryParse("nowplaying", null, out var now) &&
            now == new ChatPlaybackRequest(ChatPlaybackAction.NowPlaying), "parse nowplaying command");
        CheckNowPlayingPresentation();
        CheckPlaylistChoices();
        CheckTransportControls();
        Check(DiscordPlaybackCommands.TryParse("volume", null, 0, out var mute) && mute!.Level == 0 &&
            DiscordPlaybackCommands.TryParse("volume", null, 100, out var full) && full!.Level == 100 &&
            DiscordPlaybackCommands.TryParse("volume", null, out var query) && query!.Level is null &&
            !DiscordPlaybackCommands.TryParse("volume", null, -1, out _) &&
            !DiscordPlaybackCommands.TryParse("volume", null, 101, out _),
            "volume command validates range and supports query");
        Check(DiscordPlaybackCommands.ResolveVolume(new(ChatPlaybackAction.VolumeUp), 95) == 100 &&
            DiscordPlaybackCommands.ResolveVolume(new(ChatPlaybackAction.VolumeDown), 5) == 0,
            "relative volume commands clamp to valid limits");
        Check(DiscordPlaybackCommands.TryParse("play", null, out var resume) &&
            resume == new ChatPlaybackRequest(ChatPlaybackAction.Resume), "play without song resumes existing playback");
        Check(DiscordPlaybackCommands.TryParse("play", "https://open.spotify.com/track/0123456789ABCDEFGHIJKL", out var linked) &&
            linked == new ChatPlaybackRequest(ChatPlaybackAction.Play, "https://open.spotify.com/track/0123456789ABCDEFGHIJKL"),
            "play with a direct link remains a track request");
        Check(DiscordPlaybackCommands.TryParse("play", "  Artist - Track  ", out var play) &&
            play == new ChatPlaybackRequest(ChatPlaybackAction.Play, "Artist - Track"), "parse song request");
        Check(!DiscordPlaybackCommands.TryParse("play", "", out _) &&
            !DiscordPlaybackCommands.TryParse("play", "   ", out _) &&
            !DiscordPlaybackCommands.TryParse("play", new string('a', 501), out _) &&
            !DiscordPlaybackCommands.TryParse("unknown", null, out _), "reject invalid command input");
        Check(ChatPlaybackAccess.IsAllowed(true, true, 1, 1, 2, 2, 2, false), "same live channel permitted");
        Check(!ChatPlaybackAccess.IsAllowed(false, true, 1, 1, 2, 2, 2, false) &&
            !ChatPlaybackAccess.IsAllowed(true, false, 1, 1, 2, 2, 2, false) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, 3, 2, 2, 2, false) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, 1, 2, 2, 3, false) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, 1, 2, 3, 2, false) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, null, 2, 2, 2, false) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, 1, 2, 2, 2, true) &&
            !ChatPlaybackAccess.IsAllowed(true, true, 1, 1, null, null, null, false),
            "deny disabled, offline, different guild/channel, DM, bot and missing voice state");
    }

    private sealed class ChoiceClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void CheckTransportControls()
    {
        var clock = new ChoiceClock();
        var registry = new TransportControlRegistry(clock);
        bool current = true;
        var offer = new TransportControlOffer(() => current);
        var actions = new[]
        {
            ("prev", ChatPlaybackAction.Previous), ("next", ChatPlaybackAction.Next),
            ("play", ChatPlaybackAction.Resume), ("pause", ChatPlaybackAction.Pause),
            ("like", ChatPlaybackAction.Like), ("unlike", ChatPlaybackAction.Unlike)
        };
        var rows = TransportControlRegistry.BuildButtons(Guid.NewGuid().ToString("N")).Components
            .OfType<Discord.ActionRowComponent>().ToArray();
        Check(rows.Length == 2 &&
            rows[0].Components.OfType<Discord.ButtonComponent>().Select(b => b.Label)
                .SequenceEqual(new[] { "Prev", "Next", "Play", "Pause" }) &&
            rows[1].Components.OfType<Discord.ButtonComponent>().Select(b => b.Label)
                .SequenceEqual(new[] { "Like", "Unlike" }),
            "playback controls and personal playlist controls occupy two valid Discord action rows");
        foreach (var (id, action) in actions)
        {
            string key = registry.Create(30, 10, offer);
            _ = TransportControlRegistry.BuildButtons(key);
            string button = TransportControlRegistry.ButtonId(key, id);
            Check(TransportControlRegistry.IsControlButton(button) &&
                !PlaylistChoiceRegistry.IsChoiceButton(button) &&
                !registry.TryTake(button, 31, 10, out _, out _) &&
                !registry.TryTake(button, 30, 11, out _, out _) &&
                !registry.TryTake(TransportControlRegistry.ButtonId(key, "unknown"), 30, 10, out _, out _),
                "transport buttons reject other users, guilds and invalid actions: " + id);
            Check(registry.TryTake(button, 30, 10, out var request, out _) &&
                request?.Action == action && request.Song is null &&
                ReferenceEquals(request.Transport, offer) &&
                !registry.TryTake(button, 30, 10, out _, out _),
                "transport action maps to the existing playback command once: " + id);
        }

        string revision = registry.Create(30, 10, offer);
        Check(!registry.TryTake(TransportControlRegistry.ButtonId(revision, "stop"), 30, 10, out _, out _),
            "retired stop button cannot execute");
        int executed = 0;
        Parallel.For(0, 10, worker =>
        {
            if (registry.TryTake(TransportControlRegistry.ButtonId(revision, "next"), 30, 10, out _, out _))
                Interlocked.Increment(ref executed);
        });
        Check(executed == 1, "simultaneous transport clicks cannot skip twice");
        string refreshed = registry.Create(30, 10, offer);
        Check(registry.TryTake(TransportControlRegistry.ButtonId(refreshed, "next"), 30, 10, out var next, out _) &&
            next?.Transport?.IsCurrent() == true, "replacement controls allow subsequent clicks");
        current = false;
        Check(next!.Transport!.IsCurrent() == false, "transport session guard remains live");
        refreshed = registry.Create(30, 10, offer);
        clock.Now += TransportControlRegistry.Lifetime;
        Check(!registry.TryTake(TransportControlRegistry.ButtonId(refreshed, "play"), 30, 10, out _, out _),
            "idle transport controls expire");
        refreshed = registry.Create(30, 10, offer);
        registry.Clear();
        Check(!registry.TryTake(TransportControlRegistry.ButtonId(refreshed, "pause"), 30, 10, out _, out _),
            "disconnect clears transport controls");
    }

    private static void CheckPlaylistChoices()
    {
        var clock = new ChoiceClock();
        var registry = new PlaylistChoiceRegistry(clock);
        var candidates = Enumerable.Range(1, 5).Select(i =>
            new BadWolfAudioBot.Spotify.SpotifyPlaylist(new string((char)('0' + i), 22), $"Playlist {i}", null)).ToArray();
        bool current = true;
        var offer = new PlaylistChoiceOffer(candidates, () => current);
        string key = registry.Create(30, 10, offer);
        _ = PlaylistChoiceRegistry.BuildButtons(key, 2);
        _ = PlaylistChoiceRegistry.BuildButtons(key, 5);
        Check(PlaylistChoiceRegistry.IsChoiceButton(PlaylistChoiceRegistry.ButtonId(key, 0)) &&
            !PlaylistChoiceRegistry.IsChoiceButton("other-button"), "playlist buttons use isolated custom IDs");
        Check(!registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 1), 31, 10, out _, out _) &&
            !registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 1), 30, 11, out _, out _) &&
            !registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 5), 30, 10, out _, out _),
            "wrong caller, guild and invalid index cannot consume choice");
        Check(registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 1), 30, 10, out var selection, out _) &&
            selection?.Playlist.Id == candidates[1].Id && selection.IsCurrent(),
            "button selects the exact result in displayed order");
        current = false;
        Check(!selection!.IsCurrent() &&
            !registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 1), 30, 10, out _, out _),
            "session guard remains live and replay is rejected");
        key = registry.Create(30, 10, offer);
        Check(registry.TryTake(PlaylistChoiceRegistry.CancelId(key), 30, 10, out var cancelled, out _) &&
            cancelled is null && !registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 0), 30, 10, out _, out _),
            "cancel consumes choice without selecting a playlist");
        key = registry.Create(30, 10, offer);
        clock.Now += PlaylistChoiceRegistry.Lifetime;
        Check(!registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 0), 30, 10, out _, out _),
            "expired buttons never select a playlist");
        key = registry.Create(30, 10, offer);
        int selectedCount = 0;
        Parallel.For(0, 10, worker =>
        {
            if (registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 0), 30, 10, out _, out _))
                Interlocked.Increment(ref selectedCount);
        });
        Check(selectedCount == 1, "simultaneous button clicks select at most once");
        key = registry.Create(30, 10, offer);
        registry.Clear();
        Check(!registry.TryTake(PlaylistChoiceRegistry.ButtonId(key, 0), 30, 10, out _, out _),
            "controller disconnect clears outstanding offers");
    }

    private static void CheckNowPlayingPresentation()
    {
        var nicknames = new List<string?>();
        var activities = new List<string?>();
        bool permission = true, failRestore = false;
        var presentation = new DiscordNowPlaying("Original",
            (name, _) =>
            {
                if (failRestore && name == "Original") throw new InvalidOperationException();
                nicknames.Add(name); return Task.CompletedTask;
            },
            name => { activities.Add(name); return Task.CompletedTask; },
            () => permission, _ => { });
        var track = new BadWolfAudioBot.Spotify.SpotifyTrack("spotify:track:test", "Song", "Artist");
        var state = new BadWolfAudioBot.Spotify.SpotifyPlayback(track, true, 1000, 240000);
        void Publish(BadWolfAudioBot.Spotify.SpotifyPlayback value) =>
            presentation.PublishAsync(value, default).GetAwaiter().GetResult();
        Publish(state);
        Publish(state with { ProgressMs = 2000 });
        Check(nicknames.SequenceEqual(new[] { "Artist — Song" }) &&
            activities.SequenceEqual(new[] { "Artist — Song" }), "progress updates do not spam nickname or presence");
        Publish(state with { Playing = false });
        Check(nicknames.Count == 1 && activities.Last() == "Paused: Artist — Song", "pause changes only activity");
        Publish(state with { Track = track with { Name = "Next song" } });
        Check(nicknames.Last() == "Artist — Next song", "track change updates nickname");
        failRestore = true;
        presentation.RestoreAsync(default).GetAwaiter().GetResult();
        Check(presentation.NeedsRestore && activities.Last() is null, "failed nickname restoration remains pending");
        failRestore = false;
        presentation.RestoreAsync(default).GetAwaiter().GetResult();
        Check(!presentation.NeedsRestore && nicknames.Last() == "Original", "cleanup restores original nickname and clears activity");
        permission = false;
        Publish(state);
        Check(nicknames.Last() == "Original" && activities.Last() == "Artist — Song",
            "missing nickname permission does not prevent activity");
        presentation.RestoreAsync(default).GetAwaiter().GetResult();
        var withoutNickname = new DiscordNowPlaying(null,
            (name, _) => { nicknames.Add(name); return Task.CompletedTask; },
            _ => Task.CompletedTask, () => true, _ => { });
        withoutNickname.PublishAsync(state, default).GetAwaiter().GetResult();
        withoutNickname.RestoreAsync(default).GetAwaiter().GetResult();
        Check(nicknames.Last() is null, "cleanup removes temporary nickname if the bot had none");
        permission = true;
        Publish(state);
        Publish(BadWolfAudioBot.Spotify.SpotifyPlayback.Empty);
        Check(nicknames.Last() == "Original" && activities.Last() is null && !presentation.NeedsRestore,
            "no publishable track restores the original display");
        using var ended = new CancellationTokenSource();
        ended.Cancel();
        int before = nicknames.Count;
        presentation.PublishAsync(state, ended.Token).GetAwaiter().GetResult();
        Check(nicknames.Count == before && !presentation.NeedsRestore, "ended voice session never publishes metadata");
    }

    private static void RunStartupSpotifyTest()
    {
        string directory = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.UiTests", Guid.NewGuid().ToString("N"));
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var spotifyStore = new BadWolfAudioBot.Spotify.SettingsStore(Path.Combine(directory, "spotify-settings.json"));
        spotifyStore.Save(new BadWolfAudioBot.Spotify.ControllerSettings
        {
            ClientId = "0123456789abcdef0123456789abcdef",
            ProtectedRefreshToken = BadWolfAudioBot.Spotify.SettingsStore.Protect("fake-startup-refresh-token")
        });
        var handler = new StartupSpotifyHandler();
        var musicStore = new DiscordMusicStore(Path.Combine(directory, "music.db"));
        var spotify = new BadWolfAudioBot.Spotify.SpotifyPanel(spotifyStore, new HttpClient(handler),
            Path.Combine(directory, "browser-profile"), "about:blank", musicStore);
        var window = new MainWindow(new SettingsStore(Path.Combine(directory, "settings.json")), spotifyStore, spotify);
        var tabs = Find<TabControl>(window, "MainTabs");
        var browser = (Microsoft.Web.WebView2.Wpf.WebView2)spotify.FindName("SpotifyBrowser");
        var devices = (ComboBox)spotify.FindName("DeviceBox");
        var refresh = (Button)spotify.FindName("RefreshButton");
        try
        {
            window.Show();
            Check(tabs.SelectedIndex == 0 && !spotify.IsVisible, "starts on Audio relay without showing Spotify");
            PumpUntil(() => browser.CoreWebView2 is not null &&
                devices.SelectedItem is BadWolfAudioBot.Spotify.SpotifyDevice && refresh.IsEnabled,
                TimeSpan.FromSeconds(45), "hidden Spotify initialization and automatic discovery: " +
                    ((TextBlock)spotify.FindName("StatusText")).Text);
            Check(tabs.SelectedIndex == 0 && !spotify.IsVisible && spotify.IsLoaded,
                "hidden Spotify panel is attached and loaded at startup");
            Check(devices.SelectedItem is BadWolfAudioBot.Spotify.SpotifyDevice device && device.Id == "startup-edge",
                "automatically selects browser after delayed registration");
            Check(handler.Tokens == 1 && handler.Devices == 2 && handler.Playback == 1 && handler.Profiles == 1,
                "one initial refresh and one bounded delayed device discovery");
            var core = browser.CoreWebView2;
            tabs.SelectedIndex = 1;
            window.UpdateLayout();
            Check(spotify.IsVisible && browser.IsVisible, "Spotify becomes visible on selection");
            tabs.SelectedIndex = 0;
            window.UpdateLayout();
            Check(!spotify.IsVisible && ReferenceEquals(browser.CoreWebView2, core),
                "tab switching hides but retains the browser");
            var elapsed = Stopwatch.StartNew();
            PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(5),
                "dispatcher remains responsive after switching tabs");
            Check(handler.Tokens == 1 && handler.Devices == 2 && handler.Playback == 1 && handler.Profiles == 1,
                "switching tabs does not trigger duplicate refresh");

            // Verify on a real WebView2 HWND, without contacting Spotify.
            tabs.SelectedIndex = 1;
            window.UpdateLayout();
            var query = (TextBox)spotify.FindName("SearchBox");
            var play = (Button)spotify.FindName("PlayButton");
            var fit = (Button)spotify.FindName("FitButton");
            var zoomOut = (Button)spotify.FindName("ZoomOutButton");
            window.Width = 800;
            window.Height = 560;
            window.UpdateLayout();
            PumpUntil(() => Math.Abs(browser.ZoomFactor -
                    BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(browser.ActualWidth, browser.ActualHeight)) < 0.02,
                TimeSpan.FromSeconds(5), "real browser follows available viewport");
            double smallZoom = browser.ZoomFactor;
            Check(smallZoom < 1, "short window automatically zooms out");
            window.Height = 780;
            window.UpdateLayout();
            PumpUntil(() => browser.ZoomFactor > smallZoom + 0.05,
                TimeSpan.FromSeconds(5), "enlarging the window increases web zoom");
            zoomOut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            double manualZoom = browser.ZoomFactor;
            window.Height = 650;
            window.UpdateLayout();
            Check(Math.Abs(browser.ZoomFactor - manualZoom) < 0.02, "manual zoom survives window resize");
            fit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Math.Abs(browser.ZoomFactor -
                    BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(browser.ActualWidth, browser.ActualHeight)) < 0.02,
                TimeSpan.FromSeconds(5), "Fit restores responsive web zoom");
            var settingsExpander = (Expander)spotify.FindName("ApiSettings");
            settingsExpander.IsExpanded = true;
            window.UpdateLayout();
            PumpUntil(() => Math.Abs(browser.ZoomFactor -
                    BadWolfAudioBot.Spotify.SpotifyPanel.FitZoom(browser.ActualWidth, browser.ActualHeight)) < 0.02,
                TimeSpan.FromSeconds(5), "expanding settings refits the web player");
            Check(browser.ActualHeight > 0, "expanded API settings retain browser space");
            settingsExpander.IsExpanded = false;
            window.UpdateLayout();

            // Simulate the periodic read-only presence monitor while editing.
            window.Activate();
            query.Text = "draft search";
            query.Focus();
            query.Select(2, 4);
            bool hadKeyboardFocus = query.IsKeyboardFocused;
            int writesBeforeFocusTest = handler.Writes;
            bool observedBusy = false;
            handler.OnPlayback = () =>
            {
                observedBusy = true;
                Check(query.IsEnabled && !play.IsEnabled, "presence read leaves editor enabled, not execution");
                Check(!hadKeyboardFocus || query.IsKeyboardFocused, "presence read does not steal keyboard focus");
                Check(query.SelectionStart == 2 && query.SelectionLength == 4, "presence read preserves selection");
                query.Text = "draft search continued";
                Check(!play.IsEnabled, "editing during presence read does not enable execution");
                Check(spotify.SearchAndPlayAsync().IsCompleted, "Enter-equivalent command is blocked during background read");
            };
            var read = spotify.ReadPlaybackForPresenceAsync(default);
            PumpUntil(() => read.IsCompleted, TimeSpan.FromSeconds(10), "presence read finishes");
            read.GetAwaiter().GetResult();
            handler.OnPlayback = null;
            Check(observedBusy && query.IsEnabled && play.IsEnabled && handler.Writes == writesBeforeFocusTest &&
                query.Text == "draft search continued" && (!hadKeyboardFocus || query.IsKeyboardFocused),
                "typing and focus survive a background API read without starting playback");
            // Simulate the event on the dispatcher, with its synchronization
            // context installed, just as a real WebView2 callback runs.
            var navigation = window.Dispatcher.InvokeAsync(() =>
            {
                spotify.BeginBrowserNavigation(100000);
                Check(query.IsEnabled && !play.IsEnabled && spotify.SearchAndPlayAsync().IsCompleted &&
                    (!hadKeyboardFocus || query.IsKeyboardFocused), "navigation does not remove search focus or permit playback");
                Check(spotify.CompleteBrowserNavigation(100000, true), "simulated navigation completed");
            });
            PumpUntil(() => navigation.Task.IsCompleted, TimeSpan.FromSeconds(5), "navigation callback dispatched");
            navigation.Task.GetAwaiter().GetResult();
            PumpUntil(() => devices.SelectedItem is BadWolfAudioBot.Spotify.SpotifyDevice && refresh.IsEnabled,
                TimeSpan.FromSeconds(10), "device restored after navigation");
            tabs.SelectedIndex = 0;
            window.UpdateLayout();

            ulong requestId = 100;
            ChatPlaybackReply? lastReply = null;
            string Execute(ChatPlaybackAction action, string? song = null, Func<bool>? allowed = null,
                CancellationToken token = default, string? playlistName = null, ulong? playlistUserId = null, string? mode = null,
                PlaylistSelection? selection = null, TransportControlOffer? transportControl = null)
            {
                var identity = new DiscordRequestIdentity(++requestId, 10, 20, 30, "alice", "Alice");
                var member = playlistUserId is ulong target
                    ? identity with { UserId = target, Username = "bob", DisplayName = "Bob" } : null;
                var task = spotify.ExecuteChatCommandAsync(new(action, song, PlaylistUserId: playlistUserId,
                    PlaylistName: playlistName, Mode: mode, Selection: selection, Transport: transportControl),
                    allowed ?? (() => true), token, identity, member);
                PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(10), "Discord command completes: " + action);
                lastReply = task.GetAwaiter().GetResult();
                return lastReply.Text;
            }
            Check(Execute(ChatPlaybackAction.Play, "Artist - Track").Contains("Test track") &&
                handler.LastWrite == "play" && handler.LastBody.Contains("spotify:track:test"),
                "remote play searches and sends the first result to the selected device");
            Check(lastReply?.Transport?.IsCurrent() == true && lastReply.Offer is null,
                "play response includes live transport controls");
            foreach (var (action, endpoint) in new[]
            {
                (ChatPlaybackAction.Pause, "pause"),
                (ChatPlaybackAction.Resume, "play"), (ChatPlaybackAction.Next, "next"),
                (ChatPlaybackAction.Previous, "previous")
            })
            {
                string result = Execute(action);
                Check(handler.LastWrite == endpoint && !result.Contains("failed"),
                    "remote " + action + " uses the existing playback API");
                Check(lastReply?.Transport?.IsCurrent() == true && lastReply.Offer is null,
                    "transport reply includes the six reusable controls: " + action);
            }
            Check(DiscordPlaybackCommands.TryParse("play", null, out var resumeRequest) && resumeRequest is not null,
                "parse no-argument play for live controller");
            Check(Execute(ChatPlaybackAction.Pause).Contains("paused"), "pause before no-argument play");
            int beforeResume = handler.Writes;
            int searchesDuringResume = 0;
            handler.OnSearch = () => searchesDuringResume++;
            Check(Execute(resumeRequest!.Action, resumeRequest.Song).Contains("Playback resumed.") &&
                handler.LastWrite == "play" && handler.LastBody == "" && handler.Writes == beforeResume + 1 &&
                searchesDuringResume == 0 && lastReply?.Transport?.IsCurrent() == true,
                "no-argument play resumes current context without searching or changing track, with transport controls");
            Check(Execute(resumeRequest.Action, resumeRequest.Song, allowed: () => false).Contains("not available") &&
                handler.Writes == beforeResume + 1 && searchesDuringResume == 0,
                "no-argument play retains voice authorization checks");
            handler.OnSearch = null;
            using (var transportSession = new CancellationTokenSource())
            {
                Execute(ChatPlaybackAction.Next, token: transportSession.Token);
                var transportOffer = lastReply!.Transport!;
                var transportRegistry = new TransportControlRegistry();
                int beforeTransport = handler.Writes;
                string revision = transportRegistry.Create(30, 10, transportOffer);
                Check(transportRegistry.TryTake(TransportControlRegistry.ButtonId(revision, "play"), 30, 10, out var playButton, out _) &&
                    playButton is not null, "select Play from transport response");
                Check(Execute(playButton!.Action, token: transportSession.Token, transportControl: playButton.Transport)
                    .Contains("resumed") && handler.LastWrite == "play" && handler.Writes == beforeTransport + 1 &&
                    lastReply!.Transport?.IsCurrent() == true,
                    "Play button resumes without searching and refreshes the same panel");
                revision = transportRegistry.Create(30, 10, lastReply!.Transport!);
                Check(transportRegistry.TryTake(TransportControlRegistry.ButtonId(revision, "next"), 30, 10, out var nextButton, out _) &&
                    nextButton is not null, "select Next from refreshed panel");
                Check(Execute(nextButton!.Action, token: transportSession.Token, transportControl: nextButton.Transport)
                    .Contains("Next track requested") && handler.LastWrite == "next" && handler.Writes == beforeTransport + 2,
                    "Next button remains usable after Play");
                Check(Execute(ChatPlaybackAction.Pause, allowed: () => false, token: transportSession.Token,
                    transportControl: transportOffer).Contains("not available") && handler.Writes == beforeTransport + 2 &&
                    lastReply!.Transport is null, "transport button rechecks voice access and removes denied controls");
                transportSession.Cancel();
                Check(Execute(ChatPlaybackAction.Next, transportControl: transportOffer).Contains("expired") &&
                    handler.Writes == beforeTransport + 2 && lastReply!.Transport is null,
                    "controls from an ended stream cannot operate a new session");
            }
            Check(Execute(ChatPlaybackAction.Play, "https://open.spotify.com/track/0123456789ABCDEFGHIJKL?si=test").Contains("Linked track") &&
                handler.LastWrite == "play" && handler.LastBody.Contains("spotify:track:0123456789ABCDEFGHIJKL"),
                "remote play resolves direct track link");
            Check(lastReply?.Transport?.IsCurrent() == true, "direct-track play response includes controls");
            var personalControls = lastReply!.Transport!;
            var personalRegistry = new TransportControlRegistry();
            string ClickPersonalButton(string button, TransportControlOffer controls, Func<bool>? allowed = null)
            {
                string key = personalRegistry.Create(30, 10, controls);
                Check(personalRegistry.TryTake(TransportControlRegistry.ButtonId(key, button), 30, 10,
                    out var request, out _) && request is not null, "select " + button + " from playback message");
                return Execute(request!.Action, allowed: allowed, transportControl: request.Transport);
            }
            handler.CurrentTrack = true;
            int writesBeforeNowPlaying = handler.Writes;
            string nowPlaying = Execute(ChatPlaybackAction.NowPlaying);
            Check(nowPlaying.Contains("Linked track") && nowPlaying.Contains("01:37 / 04:32") &&
                handler.Writes == writesBeforeNowPlaying && handler.Likes == 0, "nowplaying reports actual progress without writing");
            Check(nowPlaying.Contains("Shuffle: Off | Repeat: Off"), "nowplaying includes actual shuffle and repeat");
            Check(Execute(ChatPlaybackAction.Shuffle).Contains("Shuffle: On") && handler.Shuffle &&
                handler.LastWrite == "shuffle", "remote shuffle toggles the selected playback device");
            Check(Execute(ChatPlaybackAction.Repeat).Contains("Repeat: Playlist / album") &&
                handler.Repeat == "context" && handler.LastWrite == "repeat", "remote repeat cycles to playlist");
            Check(Execute(ChatPlaybackAction.Repeat, mode: "track").Contains("Repeat: Track") &&
                handler.Repeat == "track", "remote repeat explicitly selects track");
            int modeWrites = handler.Writes;
            Check(Execute(ChatPlaybackAction.Shuffle, mode: "status").Contains("Shuffle: On | Repeat: Track") &&
                handler.Writes == modeWrites, "remote mode status is read only");
            Check(Execute(ChatPlaybackAction.Repeat, mode: "off", allowed: () => false).Contains("not available") &&
                handler.Writes == modeWrites, "unauthorized mode change sends nothing");
            Check(Execute(ChatPlaybackAction.Shuffle, mode: "off").Contains("Shuffle: Off") &&
                !handler.Shuffle, "remote shuffle explicitly disables shuffle");
            int beforeLike = handler.Writes;
            Check(ClickPersonalButton("like", personalControls).Contains("Added to playlist 'Alice': Linked track") &&
                handler.Likes == 1 && handler.Writes == beforeLike &&
                lastReply?.Transport?.IsCurrent() == true,
                "Like button adds actual current track to caller playlist without changing playback and retains controls");
            personalControls = lastReply!.Transport!;
            Check(ClickPersonalButton("like", personalControls).Contains("Already in playlist") &&
                handler.Likes == 1 && lastReply?.Transport?.IsCurrent() == true,
                "Like button does not duplicate a track and refreshes controls");
            Check(Execute(ChatPlaybackAction.Playlist).Contains("playlist 'Alice'") &&
                handler.LastWrite == "play" && handler.LastBody.Contains("spotify:playlist:1111111111111111111111"),
                "remote playlist plays the caller's full playlist context");
            Check(Execute(ChatPlaybackAction.Playlist, playlistUserId: 31).Contains("playlist 'Bob'") &&
                handler.LastBody.Contains("spotify:playlist:2222222222222222222222"),
                "remote playlist plays mentioned member's playlist using their stable identity");
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: "rock mix").Contains("playlist 'Rock Mix'") &&
                handler.LastBody.Contains("spotify:playlist:3333333333333333333333"),
                "remote playlist plays followed Spotify playlist by name");
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: "Public Rock").Contains("playlist 'Public Rock'") &&
                handler.LastBody.Contains("spotify:playlist:4444444444444444444444"),
                "remote playlist searches Spotify catalog when the name is absent from the library");
            int searchesBeforeLiked = handler.PlaylistSearches;
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: "lIkEd SoNgS").Contains("Liked Songs (2 playable tracks)") &&
                handler.LastWrite == "play" && handler.LastBody.Contains("spotify:track:0123456789ABCDEFGHIJKL") &&
                handler.LastBody.Contains("spotify:track:0123456789ABCDEFGHIJKM") &&
                !handler.LastBody.Contains("context_uri") && handler.PlaylistSearches == searchesBeforeLiked,
                "remote Liked Songs command reads account library instead of searching playlists");
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: "The Wall").Contains("album 'The Wall'") &&
                handler.LastBody.Contains("spotify:album:7777777777777777777777"),
                "remote playlist command resolves and plays an album as a full native context");
            using var choiceSession = new CancellationTokenSource();
            int beforeChoice = handler.Writes;
            string choicesText = Execute(ChatPlaybackAction.Playlist, playlistName: "Ambiguous Mix", token: choiceSession.Token);
            var offer = lastReply!.Offer;
            Check(offer is not null && offer.Candidates.Count == 2 && offer.IsCurrent() &&
                choicesText.Contains("1. Ambiguous Mix") &&
                choicesText.Contains("2. Ambiguous Mix") &&
                choicesText.Contains("https://open.spotify.com/playlist/5555555555555555555555") &&
                choicesText.Contains("https://open.spotify.com/album/6666666666666666666666") &&
                choicesText.Contains("[album]") && choicesText.Contains("Pink Floyd") &&
                handler.Writes == beforeChoice, "ambiguous result preserves links and returns structured choices without starting playback");
            int searchesBeforeClick = handler.PlaylistSearches;
            var registry = new PlaylistChoiceRegistry();
            string choiceKey = registry.Create(30, 10, offer!);
            Check(registry.TryTake(PlaylistChoiceRegistry.ButtonId(choiceKey, 1), 30, 10, out var chosen, out _) &&
                chosen is not null, "select second search result");
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: chosen!.Playlist.Link, selection: chosen,
                    token: choiceSession.Token).Contains("album 'Ambiguous Mix'") &&
                handler.LastBody.Contains("spotify:album:6666666666666666666666") &&
                handler.Writes == beforeChoice + 1 && handler.PlaylistSearches == searchesBeforeClick,
                "button plays selected full context without another catalog or metadata request");
            var deniedChoice = new PlaylistSelection(offer!.Candidates[0], offer.IsCurrent);
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: deniedChoice.Playlist.Link, selection: deniedChoice,
                    allowed: () => false, token: choiceSession.Token).Contains("not available") &&
                handler.Writes == beforeChoice + 1, "button rechecks current voice permissions");
            choiceSession.Cancel();
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: deniedChoice.Playlist.Link, selection: deniedChoice)
                    .Contains("expired") && handler.Writes == beforeChoice + 1,
                "choice from an ended session cannot start playback in a new session");
            int playlistWrites = handler.Writes;
            Check(Execute(ChatPlaybackAction.Playlist, playlistUserId: 99).Contains("No playlist exists") &&
                handler.Writes == playlistWrites, "missing member playlist does not start unrelated playback");
            Check(Execute(ChatPlaybackAction.Playlist, playlistName: "Public Rock", allowed: () => false).Contains("not available") &&
                handler.Writes == playlistWrites, "unauthorized playlist request cannot start playback");
            Check(Execute(ChatPlaybackAction.Like).Contains("Already in playlist") && handler.Likes == 1,
                "repeat like does not duplicate track");
            int beforeUnlike = handler.Writes;
            Check(ClickPersonalButton("unlike", personalControls, () => false).Contains("not available") &&
                handler.Unlikes == 0 && handler.Writes == beforeUnlike && lastReply?.Transport is null,
                "Unlike button rechecks voice permission before playlist mutation");
            Check(ClickPersonalButton("unlike", personalControls).Contains("Removed from playlist 'Alice': Linked track") &&
                handler.Unlikes == 1 && handler.Writes == beforeUnlike &&
                lastReply?.Transport?.IsCurrent() == true,
                "Unlike button removes actual current track from caller playlist without changing playback and retains controls");
            Check(Execute(ChatPlaybackAction.Unlike).Contains("Not in playlist") && handler.Unlikes == 1,
                "repeat unlike does not write again");
            handler.OnPlayback = () => handler.CurrentTrack = false;
            handler.CurrentTrack = false;
            Check(Execute(ChatPlaybackAction.Like).Contains("No current Spotify track") && handler.Likes == 1,
                "like without a current track makes no playlist write");
            handler.OnPlayback = null;
            handler.CurrentTrack = true;
            bool likeAllowed = true;
            handler.OnPlayback = () => likeAllowed = false;
            Check(Execute(ChatPlaybackAction.Like, allowed: () => likeAllowed).Contains("no longer allowed") &&
                handler.Likes == 1, "permission revocation during playback lookup prevents playlist write");
            handler.OnPlayback = null;
            int writes = handler.Writes;
            Check(Execute(ChatPlaybackAction.Play, "Artist - Track", () => false).Contains("not available") &&
                handler.Writes == writes, "denied remote command sends nothing");
            bool permission = true;
            handler.OnSearch = () => permission = false;
            Check(Execute(ChatPlaybackAction.Play, "Artist - Track", () => permission).Contains("no longer allowed") &&
                handler.Writes == writes, "revocation during search prevents playback");
            handler.OnSearch = null;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = musicStore.DatabasePath, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT status, COUNT(*) FROM play_requests WHERE request_kind = 'track' GROUP BY status";
                var counts = new Dictionary<string, long>();
                using (var rows = command.ExecuteReader())
                    while (rows.Read()) counts.Add(rows.GetString(0), rows.GetInt64(1));
                Check(counts.Count == 2 && counts["accepted"] == 2 && counts["failed"] == 1,
                    "live controller logs track requests; denied calls and no-argument play resumes excluded");
                command.CommandText = "SELECT status, COUNT(*) FROM play_requests WHERE request_kind = 'playlist' AND track_uri IS NULL GROUP BY status";
                counts.Clear();
                using (var rows = command.ExecuteReader())
                    while (rows.Read()) counts.Add(rows.GetString(0), rows.GetInt64(1));
                Check(counts.Count == 3 && counts["accepted"] == 7 && counts["not_found"] == 1 && counts["rejected"] == 1,
                    "live controller records playlist launches and failures separately from individual tracks");
            }
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Check(Execute(ChatPlaybackAction.Next, token: cancelled.Token).Contains("not available") &&
                handler.Writes == writes, "ended voice session prevents playback");

            // The chosen Connect device disappears while Spotify is still
            // authorized. Recovery must not choose an unrelated device or
            // replay playback, and must preserve the browser/profile.
            int recoveryWrites = handler.Writes;
            handler.DeviceResponse = """{"devices":[{"id":"unrelated-phone","name":"Phone","type":"smartphone","is_active":true}]}""";
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => devices.SelectedItem is null && refresh.IsEnabled, TimeSpan.FromSeconds(5),
                "missing selected Connect device clears the stale selection");
            int discovery = handler.Devices;
            handler.DeviceResponse = """{"devices":[{"id":"edge-a","name":"Web Player (Microsoft Edge)","type":"computer"},{"id":"edge-b","name":"Web Player (Microsoft Edge)","type":"computer"}]}""";
            PumpUntil(() => handler.Devices > discovery && refresh.IsEnabled, TimeSpan.FromSeconds(8),
                "automatic read-only recovery runs without another playback command");
            Check(devices.SelectedItem is null && handler.Writes == recoveryWrites,
                "ambiguous replacement devices are never selected automatically");
            handler.DeviceResponse = """{"devices":[{"id":"recovered-edge","name":"Web Player (Microsoft Edge)","type":"computer"},{"id":"unrelated-phone","name":"Phone","type":"smartphone","is_active":true}]}""";
            PumpUntil(() => devices.SelectedItem is BadWolfAudioBot.Spotify.SpotifyDevice recovered &&
                recovered.Id == "recovered-edge" && refresh.IsEnabled, TimeSpan.FromSeconds(12),
                "selected Spotify Web Player is automatically recovered after ID rotation");
            Check(handler.Writes == recoveryWrites && ReferenceEquals(browser.CoreWebView2, core) &&
                handler.Tokens == 1, "read-only recovery does not change playback, reload browser, or reauthorize");
        }
        finally
        {
            CloseAndPump(window);
            app.Shutdown();
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout, string description)
    {
        var frame = new DispatcherFrame();
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            if (condition() || elapsed.Elapsed >= timeout) frame.Continue = false;
        };
        try
        {
            if (!condition())
            {
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            Check(condition(), description);
        }
        finally { timer.Stop(); }
    }

    private sealed class StartupSpotifyHandler : HttpMessageHandler
    {
        internal int Tokens, Devices, Playback, Profiles, Writes, Likes, Unlikes, PlaylistSearches;
        internal bool CurrentTrack, PlaylistExists, PlaylistContainsTrack, Shuffle;
        internal string Repeat = "off";
        internal Action? OnPlayback;
        internal string LastWrite = "", LastBody = "";
        internal string? DeviceResponse;
        internal Action? OnSearch;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string url = request.RequestUri?.AbsoluteUri ?? "";
            HttpStatusCode status = HttpStatusCode.OK;
            string body;
            switch (url)
            {
                case "https://accounts.spotify.com/api/token" when request.Method == HttpMethod.Post:
                    Tokens++;
                    body = """{"access_token":"fake-access","expires_in":3600,"scope":"user-read-playback-state user-modify-playback-state"}""";
                    break;
                case "https://api.spotify.com/v1/me/player/devices" when request.Method == HttpMethod.Get:
                    Devices++;
                    body = DeviceResponse ?? (Devices == 1 ? """{"devices":[]}""" :
                        """{"devices":[{"id":"startup-edge","name":"Web Player (Microsoft Edge)","type":"computer","is_active":false}]}""");
                    break;
                case "https://api.spotify.com/v1/me/player" when request.Method == HttpMethod.Get:
                    Playback++;
                    OnPlayback?.Invoke();
                    if (CurrentTrack)
                        body = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            is_playing = true, progress_ms = 97000, device = new { id = "startup-edge" },
                            item = new { uri = "spotify:track:0123456789ABCDEFGHIJKL", name = "Linked track", duration_ms = 272000 },
                            shuffle_state = Shuffle, repeat_state = Repeat
                        });
                    else
                    {
                        status = HttpStatusCode.NoContent;
                        body = "";
                    }
                    break;
                case "https://api.spotify.com/v1/tracks/0123456789ABCDEFGHIJKL" when request.Method == HttpMethod.Get:
                    body = """{"uri":"spotify:track:0123456789ABCDEFGHIJKL","name":"Linked track"}""";
                    break;
                case "https://api.spotify.com/v1/me/tracks?limit=50&offset=0" when request.Method == HttpMethod.Get:
                    body = """{"items":[{"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}},{"track":{"uri":"spotify:track:0123456789ABCDEFGHIJKM"}}],"next":null}""";
                    break;
                case "https://api.spotify.com/v1/me/playlists?limit=50&offset=0" when request.Method == HttpMethod.Get:
                    body = PlaylistExists
                        ? """{"items":[{"id":"1111111111111111111111","name":"Alice","description":"BadWolfAudioBot Discord user: 30","owner":{"id":"owner"}},{"id":"2222222222222222222222","name":"Bob","description":"BadWolfAudioBot Discord user: 31","owner":{"id":"owner"}},{"id":"3333333333333333333333","name":"Rock Mix","owner":{"id":"public-owner"}}],"next":null}"""
                        : """{"items":[{"id":"2222222222222222222222","name":"Bob","description":"BadWolfAudioBot Discord user: 31","owner":{"id":"owner"}},{"id":"3333333333333333333333","name":"Rock Mix","owner":{"id":"public-owner"}}],"next":null}""";
                    break;
                case "https://api.spotify.com/v1/me/playlists" when request.Method == HttpMethod.Post:
                    PlaylistExists = true;
                    status = HttpStatusCode.Created;
                    body = """{"id":"1111111111111111111111"}""";
                    break;
                case "https://api.spotify.com/v1/playlists/1111111111111111111111/items?limit=50&offset=0" when request.Method == HttpMethod.Get:
                    body = PlaylistContainsTrack
                        ? """{"items":[{"item":{"uri":"spotify:track:0123456789ABCDEFGHIJKL"}}],"next":null}"""
                        : """{"items":[],"next":null}""";
                    break;
                case "https://api.spotify.com/v1/playlists/1111111111111111111111/items" when request.Method == HttpMethod.Post:
                    Likes++;
                    PlaylistContainsTrack = true;
                    status = HttpStatusCode.Created;
                    body = "";
                    break;
                case "https://api.spotify.com/v1/playlists/1111111111111111111111/items" when request.Method == HttpMethod.Delete:
                    Unlikes++;
                    PlaylistContainsTrack = false;
                    body = "";
                    break;
                case "https://api.spotify.com/v1/me" when request.Method == HttpMethod.Get:
                    Profiles++;
                    body = """{"display_name":"Test account","account_id":"account","id":"owner"}""";
                    break;
                default:
                    if (request.Method == HttpMethod.Get && url.StartsWith("https://api.spotify.com/v1/search?type=playlist,album&", StringComparison.Ordinal))
                    {
                        PlaylistSearches++;
                        body = url.Contains("Ambiguous%20Mix", StringComparison.Ordinal)
                            ? """{"playlists":{"items":[{"id":"5555555555555555555555","name":"Ambiguous Mix","owner":{"id":"public-owner","display_name":"First"}}],"next":null},"albums":{"items":[{"id":"6666666666666666666666","name":"Ambiguous Mix","artists":[{"name":"Pink Floyd"}],"total_tracks":12,"release_date":"1979"}],"next":null}}"""
                            : url.Contains("The%20Wall", StringComparison.Ordinal)
                                ? """{"playlists":{"items":[],"next":null},"albums":{"items":[{"id":"7777777777777777777777","name":"The Wall","artists":[{"name":"Pink Floyd"}],"total_tracks":26}],"next":null}}"""
                                : """{"playlists":{"items":[{"id":"4444444444444444444444","name":"Public Rock","owner":{"id":"public-owner"}}],"next":null},"albums":{"items":[],"next":null}}""";
                    }
                    else if (request.Method == HttpMethod.Get && url.StartsWith("https://api.spotify.com/v1/search?", StringComparison.Ordinal))
                    {
                        OnSearch?.Invoke();
                        body = """{"tracks":{"items":[{"uri":"spotify:track:test","name":"Test track","artists":[{"name":"Test artist"}]}]}}""";
                    }
                    else if (request.Method == HttpMethod.Put &&
                        url.StartsWith("https://api.spotify.com/v1/me/player/shuffle?state=", StringComparison.Ordinal) &&
                        url.EndsWith("&device_id=startup-edge", StringComparison.Ordinal))
                    {
                        Shuffle = url.Contains("state=true", StringComparison.Ordinal);
                        LastWrite = "shuffle"; Writes++;
                        status = HttpStatusCode.NoContent; body = "";
                    }
                    else if (request.Method == HttpMethod.Put &&
                        url.StartsWith("https://api.spotify.com/v1/me/player/repeat?state=", StringComparison.Ordinal) &&
                        url.EndsWith("&device_id=startup-edge", StringComparison.Ordinal))
                    {
                        Repeat = request.RequestUri!.Query.Split('&')[0]["?state=".Length..];
                        LastWrite = "repeat"; Writes++;
                        status = HttpStatusCode.NoContent; body = "";
                    }
                    else if ((request.Method == HttpMethod.Put || request.Method == HttpMethod.Post) &&
                        url.StartsWith("https://api.spotify.com/v1/me/player/", StringComparison.Ordinal) &&
                        url.EndsWith("?device_id=startup-edge", StringComparison.Ordinal))
                    {
                        Writes++;
                        LastWrite = request.RequestUri!.AbsolutePath.Split('/').Last();
                        LastBody = request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult() ?? "";
                        status = HttpStatusCode.NoContent;
                        body = "";
                    }
                    else throw new InvalidOperationException("Unexpected startup API request: " + request.Method);
                    break;
            }
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    // Real WebView2 navigation regression, independent of Spotify, Discord and
    // audio hardware. The ordinary UI suite does not initialize the runtime.
    private static void RunDiagnosticBrowserTest()
    {
        string profile = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.UiTests", Guid.NewGuid().ToString("N"));
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var dialog = new WebViewAudioDiagnosticWindow(profile);
        var button = Find<Button>(dialog, "PlayToneButton");
        var result = Find<TextBlock>(dialog, "ResultText");
        var frame = new DispatcherFrame();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (button.IsEnabled || elapsed.Elapsed >= TimeSpan.FromSeconds(30))
                frame.Continue = false;
        };
        try
        {
            dialog.Show();
            timer.Start();
            Dispatcher.PushFrame(frame);
            Check(button.IsVisible && button.IsEnabled, "real local browser page loaded: " + result.Text);
            Check(result.Text.StartsWith("Ready.", StringComparison.Ordinal), "readiness shown after browser controls verified");
            using var owner = Process.GetCurrentProcess();
            var view = (Microsoft.Web.WebView2.Wpf.WebView2)dialog.FindName("TestBrowser");
            int browserPid = checked((int)view.CoreWebView2.BrowserProcessId);
            var hostSource = new AudioSource("test", null, owner.Id, new WindowInteropHelper(dialog).Handle,
                owner.StartTime.ToUniversalTime());
            var browserSource = hostSource.WithCaptureRoot(browserPid);
            Check(hostSource.IsSameWindow() && hostSource.TargetProcessId == owner.Id, "ordinary window retains host process");
            Check(browserPid != owner.Id && browserSource.TargetProcessId == browserPid &&
                browserSource.ProcessId == owner.Id && browserSource.IsSameWindow(), "browser audio root and window owner are independently validated");
            Check(!(browserSource with { CaptureRootStartedUtc = DateTime.UnixEpoch }).IsSameWindow(),
                "reject stale audio process identity");
            Check(new AudioSource("device", "device-id").IsSameWindow(), "device source is unchanged");
        }
        finally
        {
            timer.Stop();
            dialog.Close();
            app.Shutdown();
            try { if (Directory.Exists(profile)) Directory.Delete(profile, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static T Find<T>(Window window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ??
        (window is MainWindow && window.FindName("MainTabs") is TabControl tabs
            ? tabs.Template.FindName(name, tabs) as T : null)
        ?? throw new Exception($"Missing UI element: {name}");

    private static void ApplyLayout(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(750, 580));
        root.Arrange(new Rect(0, 0, 750, 580));
        root.UpdateLayout();
    }

    private static Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }
}
