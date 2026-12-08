using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BadWolfAudioBot.Spotify;

public partial class SpotifyPanel : UserControl
{
    private readonly SettingsStore store;
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };
    private readonly CancellationTokenSource shutdown = new();
    private ControllerSettings settings = new();
    private SpotifyApi? api;
    private SpotifyApi? identifiedApi;
    private bool busy, closing, initialized;
    private Task operation = Task.CompletedTask;
    private Task? closeTask;
    private Task? browserInitialization;
    internal static string BrowserProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BadWolfAudioBot", "BrowserProfile");

    public SpotifyPanel() : this(new SettingsStore()) { }

    internal SpotifyPanel(SettingsStore store)
    {
        this.store = store;
        InitializeComponent();
        // Keep browser cookies, storage and sign-in across application restarts.
        // No Source is assigned until initialization on a real, loaded window.
        SpotifyBrowser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = BrowserProfilePath
        };
        try { settings = store.Load(); }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            StatusText.Text = "Could not read local settings. Connect Spotify again.";
        }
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
        UpdateControls();
    }

    private SpotifyApi CreateApi(string clientId, string? refresh) =>
        new(http, clientId, refresh, token =>
        {
            Save(settings with
            {
                ClientId = clientId,
                ProtectedRefreshToken = token is null ? null : SettingsStore.Protect(token)
            });
        }, message => DiagnosticLog.Write("Spotify API", message));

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

    private void UpdateControls()
    {
        if (ConnectButton is null || SearchBox is null || PlayButton is null || Transport is null || DeviceBox is null) return;
        bool signedIn = api?.HasSession == true;
        bool ready = !busy && !closing;
        bool device = DeviceBox.SelectedItem is SpotifyDevice;
        AccountState.Text = signedIn ? "AUTHORIZED" : "NOT CONNECTED";
        if (!signedIn && ApiAccountText is not null)
        {
            ApiAccountText.Text = "API account: not connected";
            identifiedApi = null;
        }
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

    private Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (busy || closing) return Task.CompletedTask;
        return operation = RunCoreAsync(action);
    }

    private async Task RunCoreAsync(Func<CancellationToken, Task> action)
    {
        busy = true;
        UpdateControls();
        try { await action(shutdown.Token); }
        catch (SpotifyException ex) { DiagnosticLog.Write("Spotify API", ex.Message); if (!closing) StatusText.Text = ex.Message; }
        catch (HttpRequestException) { DiagnosticLog.Write("Spotify API", "Network request failed."); if (!closing) StatusText.Text = "Could not reach Spotify. Check the network and try again."; }
        catch (OperationCanceledException) { if (!closing) { DiagnosticLog.Write("Spotify API", "Request timed out or was cancelled."); StatusText.Text = "Spotify request timed out or was cancelled."; } }
        catch (Exception ex) { DiagnosticLog.Write("Spotify API", $"Operation failed: {ex.GetType().Name}."); if (!closing) StatusText.Text = "Spotify operation failed. Check the application settings and try again."; }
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

    private async void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        // TabControl may detach and reload its selected content; do not recreate
        // the Spotify session or issue another refresh merely on a tab switch.
        if (closing || initialized) return;
        initialized = true;
        Task browser = EnsureBrowserAsync();
        if (api?.HasSession == true)
            await RunAsync(RefreshCoreAsync);
        await browser;
        if (!closing && IsVisible && SearchBox.IsEnabled) SearchBox.Focus();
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
        if (!closing && IsVisible && SearchBox.IsEnabled) SearchBox.Focus();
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

    internal int? GetEmbeddedBrowserProcessId()
    {
        if (closing || SpotifyBrowser.CoreWebView2 is not { } browser) return null;
        return browser.BrowserProcessId == 0 ? null : checked((int)browser.BrowserProcessId);
    }

    private Task EnsureBrowserAsync()
    {
        if (closing || SpotifyBrowser.CoreWebView2 is not null) return Task.CompletedTask;
        if (browserInitialization is { IsCompleted: false }) return browserInitialization;
        return browserInitialization = InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        BrowserStatus.Text = "Loading Spotify Web…";
        try
        {
            await SpotifyBrowser.EnsureCoreWebView2Async();
            if (closing) return;
            var browser = SpotifyBrowser.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NavigationCompleted += (_, e) =>
            {
                if (closing) return;
                BrowserStatus.Text = e.IsSuccess
                    ? "Web player loaded — sign in if prompted."
                    : $"Web player navigation failed: {e.WebErrorStatus}. Use Reload.";
            };
            browser.IsDocumentPlayingAudioChanged += (_, _) =>
            {
                if (!closing) BrowserStatus.Text = browser.IsDocumentPlayingAudio
                    ? "Web player: audio playing" : "Web player: no audio playing";
            };
            browser.ProcessFailed += (_, _) =>
            {
                if (!closing) BrowserStatus.Text = "Browser process failed. Reload or restart the app.";
            };
            browser.Navigate("https://open.spotify.com/");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (!closing) BrowserStatus.Text = "Microsoft Edge WebView2 Runtime is missing. Install it and restart.";
        }
        catch (Exception ex)
        {
            if (!closing)
                BrowserStatus.Text = $"Cannot initialize Web Player ({ex.GetType().Name}). Retry with Reload.";
        }
    }

    private async void OpenSpotify_Click(object sender, RoutedEventArgs e)
    {
        await EnsureBrowserAsync();
        if (!closing) SpotifyBrowser.CoreWebView2?.Navigate("https://open.spotify.com/");
    }

    private async void ReloadBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        if (SpotifyBrowser.CoreWebView2 is null) await EnsureBrowserAsync();
        else SpotifyBrowser.CoreWebView2.Reload();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshCoreAsync);

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        StatusText.Text = "Refreshing Spotify devices…";
        var previous = DeviceBox.SelectedItem as SpotifyDevice;
        current.LogRefreshState(SpotifyBrowser.CoreWebView2?.IsDocumentPlayingAudio, previous);
        string? selected = previous?.Id;
        var devices = await current.GetDevicesAsync(ct);
        if (closing) return;
        DeviceBox.ItemsSource = devices;
        DeviceBox.SelectedItem = devices.FirstOrDefault(x => x.Id == selected) ?? devices.FirstOrDefault(x => x.Active);
        current.LogSelection(DeviceBox.SelectedItem as SpotifyDevice);
        var playback = await current.GetPlaybackAsync(ct);
        if (closing) return;
        TrackText.Text = playback.Track?.Label ?? "No track information";
        TrackStatus.Text = playback.Track is null ? "No current music track." : playback.Playing ? "Now playing" : "Paused";
        StatusText.Text = devices.Count == 0
            ? "No controllable Spotify device. Sign in to the embedded player and start a track, then refresh."
            : DeviceBox.SelectedItem is null ? "Select the Spotify device you want to control." : "Ready. Search for a track or use the playback controls.";
        // One successful profile read per authorization/session, not polling.
        // Device discovery and playback state keep working if profile lookup fails.
        if (!ReferenceEquals(identifiedApi, current))
        {
            try
            {
                string? name = await current.GetAccountDisplayNameAsync(ct);
                if (closing) return;
                ApiAccountText.Text = "API account: " + (string.IsNullOrWhiteSpace(name) ? "(name unavailable)" : name);
                identifiedApi = current;
            }
            catch (Exception ex) when (ex is SpotifyException or HttpRequestException or JsonException)
            {
                if (!closing)
                {
                    ApiAccountText.Text = "API account: could not verify";
                    DiagnosticLog.Write("Spotify API", $"Profile lookup failed: {ex.GetType().Name}.");
                }
            }
        }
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

    internal Task CloseAsync() => closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        closing = true;
        shutdown.Cancel();
        try { await operation; }
        finally
        {
            // Do not wait on browser creation if the window closes before its HWND is ready.
            SpotifyBrowser.Dispose();
            http.Dispose();
            shutdown.Dispose();
        }
    }
}
