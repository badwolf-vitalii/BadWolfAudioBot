using System.IO;
using System.Diagnostics;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BadWolfAudioBot;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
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
            store.Save(new AppSettings { DarkTheme = true, ProtectedBotToken = SettingsStore.ProtectToken(dummy) });
            var app = new App();
            app.InitializeComponent();
            var spotifyStore = new BadWolfAudioBot.Spotify.SettingsStore(Path.Combine(directory, "spotify-settings.json"));
            const string clientId = "0123456789abcdef0123456789abcdef";
            spotifyStore.Save(new BadWolfAudioBot.Spotify.ControllerSettings { ClientId = clientId, DarkTheme = false });
            var window = new MainWindow(store, spotifyStore);
            var password = Find<PasswordBox>(window, "TokenBox");
            var toggle = Find<Button>(window, "ThemeToggle");
            var source = Find<ComboBox>(window, "SourceBox");
            var slider = Find<Slider>(window, "VolumeSlider");
            var level = Find<ProgressBar>(window, "LevelBar");

            Check(password.Password == dummy, "saved token loaded into password field");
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
            Check(ReferenceEquals(identity.Parent, headerTabs.Parent) &&
                ReferenceEquals(toggle.Parent, headerTabs.Parent), "identity, tabs and theme switch share one header row");
            Check(header.ActualHeight <= 48 && version.Text.StartsWith("v"), "compact header and version visible");
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(580, 600));
            root.Arrange(new Rect(0, 0, 580, 600));
            root.UpdateLayout();
            Check(headerTabs.ActualWidth >= 192 &&
                identity.TranslatePoint(new Point(identity.ActualWidth, 0), header).X <= headerTabs.TranslatePoint(new Point(), header).X &&
                headerTabs.TranslatePoint(new Point(headerTabs.ActualWidth, 0), header).X <= toggle.TranslatePoint(new Point(), header).X,
                "compact header fits the minimum window width without overlapping");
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
            Check(SettingsStore.ReadToken(store.Load()) == dummy, "theme switch preserves saved credential");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(store.Load().DarkTheme && ColorOf(password.Foreground) == Color.FromRgb(0xE8, 0xED, 0xF6),
                "dark theme reapplied to controls");
            var tabs = Find<TabControl>(window, "MainTabs");
            Check(tabs.Items.Count == 2 && ((TabItem)tabs.Items[0]).Header.Equals("Audio relay")
                && ((TabItem)tabs.Items[1]).Header.Equals("Spotify"), "one window with exactly two tabs");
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
            Check(browser.Source is null, "browser initializes lazily on a loaded window");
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
            Check(Find<Button>(window, "StopButton").Visibility == Visibility.Visible, "global stop control remains visible on Spotify tab");
            tabs.SelectedIndex = 0;
            ApplyLayout(window);
            Check(password.Password == dummy && slider.Value == 42, "audio tab state retained");
            tabs.SelectedIndex = 1;
            ApplyLayout(window);
            Check(ReferenceEquals(host.Content, spotify) && query.Text == "test query" && ReferenceEquals(browser, spotify.FindName("SpotifyBrowser")), "Spotify panel, browser and query retained across tabs");
            tabs.SelectedIndex = 0;
            ApplyLayout(window);
            spotify.CloseAsync().GetAwaiter().GetResult();

            Find<Button>(window, "ForgetTokenButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(password.Password.Length == 0 && SettingsStore.ReadToken(store.Load()) is null, "forget removes saved token and clears field");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISCORD_BOT_TOKEN", environmentToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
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
