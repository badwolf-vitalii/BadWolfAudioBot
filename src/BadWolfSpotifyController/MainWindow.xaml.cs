using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace BadWolfSpotifyController;

public partial class MainWindow : Window
{
    private readonly SettingsStore store = new();
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };
    private readonly CancellationTokenSource shutdown = new();
    private ControllerSettings settings = new();
    private SpotifyApi? api;
    private bool busy, closing, darkTheme;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        try { settings = store.Load(); }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            StatusText.Text = "Could not read local settings. Connect Spotify again.";
        }
        ApplyTheme(settings.DarkTheme);
        ClientIdBox.Text = settings.ClientId ?? "";
        try
        {
            string? refresh = SettingsStore.Unprotect(settings.ProtectedRefreshToken);
            if (!string.IsNullOrEmpty(refresh) && IsClientId(ClientIdBox.Text))
                api = CreateApi(ClientIdBox.Text, refresh);
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            StatusText.Text = "The saved authorization cannot be decrypted. Connect Spotify again.";
        }
        SourceInitialized += (_, _) => UpdateTitleBar();
        UpdateControls();
    }

    private SpotifyApi CreateApi(string clientId, string? refresh) =>
        new(http, clientId, refresh, token =>
        {
            Save(settings with
            {
                ClientId = clientId,
                ProtectedRefreshToken = token is null ? null : SettingsStore.Protect(token),
                DarkTheme = darkTheme
            });
        });

    private static bool IsClientId(string value) =>
        value.Length == 32 && value.All(Uri.IsHexDigit);

    private static bool IsSettingsError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException;

    private void Save(ControllerSettings next)
    {
        try { store.Save(next); settings = next; }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            throw new SpotifyException("Could not save local Spotify preferences or authorization.");
        }
    }

    private void ApplyTheme(bool dark)
    {
        darkTheme = dark;
        Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/BadWolfSpotifyController;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative)
        };
        ThemeToggle.Content = dark ? "☀ Light" : "☾ Dark";
        UpdateTitleBar();
    }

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

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!darkTheme);
        try { Save(settings with { DarkTheme = darkTheme }); }
        catch (SpotifyException ex) { StatusText.Text = ex.Message; }
    }

    private void UpdateControls()
    {
        if (ConnectButton is null || SearchBox is null || PlayButton is null || Transport is null) return;
        bool signedIn = api?.HasSession == true;
        bool ready = !busy && !closing;
        bool device = DeviceBox.SelectedItem is SpotifyDevice;
        AccountState.Text = signedIn ? "AUTHORIZED" : "NOT CONNECTED";
        AccountState.SetResourceReference(TextBlock.ForegroundProperty, signedIn ? "SuccessBrush" : "MutedBrush");
        ClientIdBox.IsReadOnly = signedIn || !ready;
        ConnectButton.IsEnabled = ready && !signedIn;
        ForgetButton.IsEnabled = ready && (signedIn || settings.ProtectedRefreshToken is not null);
        DeviceBox.IsEnabled = ready && signedIn;
        RefreshButton.IsEnabled = ready && signedIn;
        SearchBox.IsEnabled = ready && signedIn;
        PlayButton.IsEnabled = ready && signedIn && device && !string.IsNullOrWhiteSpace(SearchBox.Text);
        Transport.IsEnabled = ready && signedIn && device;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (busy || closing) return;
        busy = true;
        UpdateControls();
        try { await action(shutdown.Token); }
        catch (SpotifyException ex) { if (!closing) StatusText.Text = ex.Message; }
        catch (HttpRequestException) { if (!closing) StatusText.Text = "Could not reach Spotify. Check the network and try again."; }
        catch (OperationCanceledException) { if (!closing) StatusText.Text = "Spotify request timed out or was cancelled."; }
        catch (Exception) { if (!closing) StatusText.Text = "Spotify operation failed. Check the application settings and try again."; }
        finally
        {
            busy = false;
            if (!closing)
            {
                if (api?.HasSession != true) DeviceBox.ItemsSource = null;
                UpdateControls();
            }
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (api?.HasSession == true)
            await RunAsync(RefreshCoreAsync);
        if (!closing && SearchBox.IsEnabled) SearchBox.Focus();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(async ct =>
        {
            string id = ClientIdBox.Text.Trim();
            if (!IsClientId(id)) throw new SpotifyException("Enter the 32-character Client ID from your Spotify Developer Dashboard.");
            ClientIdBox.Text = id;
            StatusText.Text = "Authorize in your browser. Waiting for the Spotify callback…";
            var candidate = CreateApi(id, null);
            var grant = await SpotifyOAuth.AuthorizeAsync(id, ct);
            await candidate.ExchangeCodeAsync(grant, ct);
            api = candidate;
            await RefreshCoreAsync(ct);
        });
        if (!closing && SearchBox.IsEnabled) SearchBox.Focus();
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (busy || closing) return;
        try
        {
            if (api is not null) api.Forget();
            else Save(settings with { ProtectedRefreshToken = null });
            api = null;
            DeviceBox.ItemsSource = null;
            TrackText.Text = "No track information";
            TrackStatus.Text = "Connect Spotify to get started.";
            StatusText.Text = "Saved authorization removed. Browser login is unchanged.";
        }
        catch (SpotifyException ex) { StatusText.Text = ex.Message; }
        UpdateControls();
    }

    private void OpenSpotify_Click(object sender, RoutedEventArgs e)
    {
        try { SpotifyOAuth.OpenBrowser("https://open.spotify.com/"); }
        catch { StatusText.Text = "Could not open the default browser."; }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshCoreAsync);

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        StatusText.Text = "Refreshing Spotify devices…";
        string? selected = (DeviceBox.SelectedItem as SpotifyDevice)?.Id;
        var devices = await current.GetDevicesAsync(ct);
        if (closing) return;
        DeviceBox.ItemsSource = devices;
        DeviceBox.SelectedItem = devices.FirstOrDefault(x => x.Id == selected) ?? devices.FirstOrDefault(x => x.Active);
        var playback = await current.GetPlaybackAsync(ct);
        if (closing) return;
        TrackText.Text = playback.Track?.Label ?? "No track information";
        TrackStatus.Text = playback.Track is null ? "No current music track." : playback.Playing ? "Now playing" : "Paused";
        StatusText.Text = devices.Count == 0
            ? "No controllable Spotify device. Open Spotify Web or the desktop player, then refresh."
            : DeviceBox.SelectedItem is null ? "Select the Spotify device you want to control." : "Ready. Search for a track or use the playback controls.";
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e) => UpdateControls();
    private void Search_Changed(object sender, TextChangedEventArgs e) => UpdateControls();

    private async void Play_Click(object sender, RoutedEventArgs e) => await SearchAndPlayAsync();

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAndPlayAsync();
    }

    private Task SearchAndPlayAsync() => RunAsync(async ct =>
    {
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        string query = SearchBox.Text.Trim();
        if (query.Length == 0) return;
        if (DeviceBox.SelectedItem is not SpotifyDevice device)
            throw new SpotifyException("Choose a Spotify device before playing.");
        StatusText.Text = "Searching Spotify…";
        var track = await current.SearchFirstAsync(query, ct);
        if (track is null)
        {
            StatusText.Text = "No tracks found.";
            return;
        }
        await current.PlayAsync(track, device.Id, ct);
        if (closing) return;
        TrackText.Text = track.Label;
        TrackStatus.Text = "Playback requested on " + device.Name + ".";
        StatusText.Text = "Spotify accepted the play command.";
    });

    private async void Transport_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !Enum.TryParse<PlaybackCommand>(button.Tag as string, out var command)) return;
        await RunAsync(async ct =>
        {
            if (api is null || DeviceBox.SelectedItem is not SpotifyDevice device)
                throw new SpotifyException("Choose a Spotify device first.");
            await api.ControlAsync(command, device.Id, ct);
            if (closing) return;
            TrackStatus.Text = command + " requested on " + device.Name + ".";
            StatusText.Text = "Spotify accepted the playback command. Refresh to see the current track.";
        });
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        closing = true;
        shutdown.Cancel();
        http.Dispose();
    }
}
