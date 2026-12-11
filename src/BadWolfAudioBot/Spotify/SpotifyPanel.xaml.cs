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
    private readonly DiscordMusicStore musicStore;
    private readonly HttpClient http;
    private readonly string initialPage;
    private readonly CancellationTokenSource shutdown = new();
    private ControllerSettings settings = new();
    private SpotifyApi? api;
    private SpotifyApi? identifiedApi;
    private SpotifyDevice? preferredDevice;
    private bool updatingDevices, browserNavigating, automaticRefreshPending, automaticRefreshQueued;
    private ulong? navigationId;
    private long deviceGeneration;
    private bool busy, closing, initialized, initialNavigationRequested;
    private Task operation = Task.CompletedTask;
    private Task? closeTask;
    private Task? browserInitialization;
    private bool autoFit = true;
    private bool browserRecoveryReloaded;
    private bool applyingBrowserZoom;
    internal static string BrowserProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BadWolfAudioBot", "BrowserProfile");

    public SpotifyPanel() : this(new SettingsStore()) { }

    internal SpotifyPanel(SettingsStore store, HttpClient? http = null,
        string? browserProfilePath = null, string initialPage = "https://open.spotify.com/", DiscordMusicStore? musicStore = null)
    {
        this.store = store;
        this.musicStore = musicStore ?? new DiscordMusicStore();
        this.http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        this.initialPage = initialPage;
        InitializeComponent();
        // Keep browser cookies, storage and sign-in across application restarts.
        // No Source is assigned until initialization on a real, loaded window.
        SpotifyBrowser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = browserProfilePath ?? BrowserProfilePath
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
            {
                api = CreateApi(ClientIdBox.Text, refresh);
                if (!string.IsNullOrWhiteSpace(settings.PreferredDeviceId) &&
                    !string.IsNullOrWhiteSpace(settings.PreferredDeviceName))
                    preferredDevice = new SpotifyDevice(settings.PreferredDeviceId, settings.PreferredDeviceName,
                        false, settings.PreferredDeviceType);
            }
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
                ProtectedRefreshToken = token is null ? null : SettingsStore.Protect(token),
                PreferredDeviceId = token is null ? null : settings.PreferredDeviceId,
                PreferredDeviceName = token is null ? null : settings.PreferredDeviceName,
                PreferredDeviceType = token is null ? null : settings.PreferredDeviceType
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
        DeviceBox.IsEnabled = ready && signedIn && !browserNavigating;
        RefreshButton.IsEnabled = ready && signedIn && !browserNavigating;
        // Background metadata reads, device discovery and navigation must
        // never disable the text editor: WPF moves keyboard focus away from
        // a disabled TextBox (often to the tab header). Only execution is gated.
        SearchBox.IsEnabled = !closing;
        // A missing list selection after navigation need not require a manual
        // Refresh: an explicit command may discover the device on demand.
        PlayButton.IsEnabled = ready && signedIn && !browserNavigating && !string.IsNullOrWhiteSpace(SearchBox.Text);
        Transport.IsEnabled = ready && signedIn && !browserNavigating && (device || preferredDevice is not null);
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
                if (api?.HasSession != true)
                {
                    preferredDevice = null;
                    automaticRefreshPending = false;
                    ApplyDevices([], null);
                }
                UpdateControls();
                QueueAutomaticRefresh();
            }
        }
    }

    private async void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        // Both tabs are attached when the main window loads, including the
        // hidden Spotify tab. Initialize once; tab switches must not rediscover
        // devices or start another browser session.
        if (closing || initialized) return;
        initialized = true;
        await EnsureBrowserAsync();
        // Navigation completion schedules the normal bounded device discovery.
        // Do not race NavigationStarting with an extra startup HTTP request.
        // If WebView2 could not start, still refresh the personal API once.
        if (!closing && !initialNavigationRequested && api?.HasSession == true)
            await RunAsync(RefreshCoreAsync);
        // Do not steal focus after asynchronous browser initialization.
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
            else Save(settings with
            {
                ProtectedRefreshToken = null, PreferredDeviceId = null,
                PreferredDeviceName = null, PreferredDeviceType = null
            });
            deviceRecoveryStop?.Cancel();
            api = null;
            preferredDevice = null;
            automaticRefreshPending = false;
            ApplyDevices([], null);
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
            SpotifyBrowser.ZoomFactorChanged += SpotifyBrowser_ZoomFactorChanged;
            ApplyAutoFit();
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NavigationStarting += (_, e) => BeginBrowserNavigation(e.NavigationId);
            browser.NavigationCompleted += (_, e) =>
            {
                if (!CompleteBrowserNavigation(e.NavigationId, e.IsSuccess)) return;
                BrowserStatus.Text = e.IsSuccess
                    ? "Web player loaded — sign in if prompted."
                    : $"Web player navigation failed: {e.WebErrorStatus}. Use Reload.";
            };
            browser.IsDocumentPlayingAudioChanged += (_, _) =>
            {
                if (closing) return;
                BrowserStatus.Text = browser.IsDocumentPlayingAudio
                    ? "Web player: audio playing" : "Web player: no audio playing";
                if (browser.IsDocumentPlayingAudio && DeviceBox.SelectedItem is null && !browserNavigating)
                    RequestAutomaticRefresh();
            };
            browser.ProcessFailed += (_, e) =>
            {
                if (closing) return;
                browserNavigating = false;
                deviceGeneration++;
                automaticRefreshPending = false;
                ApplyDevices([], null);
                BrowserStatus.Text = "Browser process failed. Reload or restart the app.";
                DiagnosticLog.Write("Spotify recovery", $"WebView2 process failure: {e.ProcessFailedKind}.");
                // Only an actual renderer exit permits an automatic reload.
                // A missing Connect device alone is not evidence that the
                // current player should be interrupted or its page reloaded.
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited &&
                    !browserRecoveryReloaded)
                {
                    browserRecoveryReloaded = true;
                    try
                    {
                        BrowserStatus.Text = "Web player renderer failed; reloading once…";
                        browser.Reload();
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Write("Spotify recovery", "Renderer reload failed: " + ex.GetType().Name);
                        BrowserStatus.Text = "Browser recovery failed. Use Reload or restart the app.";
                    }
                }
                UpdateControls();
            };
            initialNavigationRequested = true;
            browser.Navigate(initialPage);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            initialNavigationRequested = false;
            if (!closing) BrowserStatus.Text = "Microsoft Edge WebView2 Runtime is missing. Install it and restart.";
        }
        catch (Exception ex)
        {
            initialNavigationRequested = false;
            if (!closing)
                BrowserStatus.Text = $"Cannot initialize Web Player ({ex.GetType().Name}). Retry with Reload.";
        }
    }

    // Keep a useful CSS viewport at small window sizes; 100% is the maximum
    // automatic scale. The target is a conservative layout budget, not a
    // dependency on Spotify's private DOM or CSS classes.
    internal static double FitZoom(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return 1;
        double scale = Math.Min(width / 960, height / 640);
        return Math.Clamp(Math.Floor(scale * 100) / 100, 0.25, 1.0);
    }

    private void PlayerLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ApiSettingsScroll is null) return;
        // The settings remain scrollable. At short window heights, do not
        // allow the expanded settings to consume the entire player viewport.
        ApiSettingsScroll.MaxHeight = Math.Clamp(e.NewSize.Height - 350, 32, 160);
    }

    private void SpotifyBrowser_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyAutoFit();

    private void SpotifyBrowser_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) ApplyAutoFit();
    }

    private void SpotifyBrowser_ZoomFactorChanged(object? sender, EventArgs e)
    {
        if (closing || applyingBrowserZoom) return;
        // WebView2 also supports Ctrl+wheel. A user zoom is respected as a
        // manual override until Auto fit is explicitly selected again.
        if (autoFit && SpotifyBrowser.IsVisible &&
            Math.Abs(SpotifyBrowser.ZoomFactor - FitZoom(SpotifyBrowser.ActualWidth, SpotifyBrowser.ActualHeight)) > 0.015)
            autoFit = false;
        UpdateZoomLabel();
    }

    private void ApplyAutoFit()
    {
        if (closing || !autoFit || SpotifyBrowser is null ||
            !SpotifyBrowser.IsVisible || SpotifyBrowser.ActualWidth <= 0 || SpotifyBrowser.ActualHeight <= 0) return;
        SetBrowserZoom(FitZoom(SpotifyBrowser.ActualWidth, SpotifyBrowser.ActualHeight));
    }

    private void SetBrowserZoom(double factor)
    {
        if (closing || SpotifyBrowser is null) return;
        factor = Math.Clamp(factor, 0.25, 2.0);
        if (Math.Abs(SpotifyBrowser.ZoomFactor - factor) > 0.005)
        {
            applyingBrowserZoom = true;
            try { SpotifyBrowser.ZoomFactor = factor; }
            finally { applyingBrowserZoom = false; }
        }
        UpdateZoomLabel();
    }

    private void UpdateZoomLabel()
    {
        if (FitButton is null || SpotifyBrowser is null) return;
        FitButton.Content = autoFit ? "Auto fit" : "Fit";
        FitButton.ToolTip = $"Web player zoom: {SpotifyBrowser.ZoomFactor:P0}. " +
            (autoFit ? "Automatically fits the available space." : "Click to restore automatic fit.");
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ChangeManualZoom(-0.1);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ChangeManualZoom(0.1);
    private void ChangeManualZoom(double delta)
    {
        autoFit = false;
        SetBrowserZoom(Math.Round(SpotifyBrowser.ZoomFactor + delta, 2));
    }

    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        autoFit = true;
        ApplyAutoFit();
        UpdateZoomLabel();
    }

    private async void OpenSpotify_Click(object sender, RoutedEventArgs e)
    {
        browserRecoveryReloaded = false;
        await EnsureBrowserAsync();
        if (!closing) SpotifyBrowser.CoreWebView2?.Navigate("https://open.spotify.com/");
    }

    private async void ReloadBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        browserRecoveryReloaded = false;
        try
        {
            if (SpotifyBrowser.CoreWebView2 is null) await EnsureBrowserAsync();
            else SpotifyBrowser.CoreWebView2.Reload();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Spotify recovery", "Manual WebView2 reload failed: " + ex.GetType().Name);
            BrowserStatus.Text = "Web player could not reload. Restart the app.";
        }
    }

    internal void BeginBrowserNavigation(ulong id)
    {
        if (closing || navigationId == id) return;
        navigationId = id;
        browserNavigating = true;
        deviceGeneration++;
        automaticRefreshPending = false;
        ApplyDevices([], null);
        if (api?.HasSession == true && !busy)
            StatusText.Text = "Web player navigating; refreshing Connect devices after loading.";
        UpdateControls();
    }

    internal bool CompleteBrowserNavigation(ulong id, bool success)
    {
        // An older overlapping navigation must not make the new page ready.
        if (closing || navigationId != id || !browserNavigating) return false;
        browserNavigating = false;
        UpdateControls();
        // Even a failed document load should not prevent the initial API
        // device refresh. Subsequent failures leave the manual Refresh usable.
        if (success || identifiedApi is null) RequestAutomaticRefresh();
        return true;
    }

    private void RequestAutomaticRefresh()
    {
        if (closing || api?.HasSession != true) return;
        automaticRefreshPending = true;
        QueueAutomaticRefresh();
    }

    private void QueueAutomaticRefresh()
    {
        if (closing || busy || browserNavigating || automaticRefreshQueued ||
            !automaticRefreshPending || api?.HasSession != true) return;
        automaticRefreshQueued = true;
        _ = RunQueuedRefreshAsync(shutdown.Token);
    }

    private async Task RunQueuedRefreshAsync(CancellationToken ct)
    {
        try
        {
            // Coalesce overlapping navigation/audio events and give the
            // reloaded web player a chance to register its new device ID.
            await Task.Delay(750, ct);
            if (closing || busy || browserNavigating || !automaticRefreshPending || api?.HasSession != true) return;
            await RunAsync(async token =>
            {
                long generation = deviceGeneration;
                await RefreshCoreAsync(token);
                if (closing || browserNavigating || generation != deviceGeneration || DeviceBox.SelectedItem is not null) return;
                // At most one follow-up discovery for a slow registration.
                // No continuous polling and no automatic retry on HTTP 429.
                await Task.Delay(2000, token);
                EnsureDeviceGeneration(generation);
                await RefreshDeviceListAsync(api!, generation, token);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            automaticRefreshQueued = false;
            QueueAutomaticRefresh();
        }
    }

    private void EnsureDeviceGeneration(long generation)
    {
        if (closing) throw new OperationCanceledException(shutdown.Token);
        if (browserNavigating || generation != deviceGeneration)
            throw new SpotifyException("The web player changed while the request was running. Devices will be refreshed after loading.");
    }

    private void ApplyDevices(List<SpotifyDevice> devices, SpotifyDevice? selected)
    {
        updatingDevices = true;
        try
        {
            DeviceBox.ItemsSource = devices;
            DeviceBox.SelectedItem = selected;
            if (selected is not null) preferredDevice = selected;
        }
        finally { updatingDevices = false; }
        UpdateControls();
        if (selected is null) RequestMissingDeviceRecovery();
    }

    private async Task<SpotifyDevice?> RefreshDeviceListAsync(SpotifyApi current, long generation, CancellationToken ct)
    {
        EnsureDeviceGeneration(generation);
        automaticRefreshPending = false;
        StatusText.Text = "Refreshing Spotify devices…";
        var previous = preferredDevice;
        current.LogRefreshState(SpotifyBrowser.CoreWebView2?.IsDocumentPlayingAudio, previous);
        var devices = await current.GetDevicesAsync(ct);
        ct.ThrowIfCancellationRequested();
        EnsureDeviceGeneration(generation);
        lastDeviceDiscovery = System.Diagnostics.Stopwatch.GetTimestamp();
        var selected = SpotifyDeviceSelection.Resolve(devices, previous);
        // Any audio-start event during this fetch is covered by this discovery.
        automaticRefreshPending = false;
        ApplyDevices(devices, selected);
        current.LogSelection(selected);
        StatusText.Text = devices.Count == 0
            ? "No controllable Spotify device yet. Start a track in the web player."
            : selected is null ? "Select the Spotify device you want to control." : "Ready. Search for a track or use the playback controls.";
        return selected;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        blockedRecoveryApi = null;
        await RunAsync(RefreshCoreAsync);
        RequestMissingDeviceRecovery();
    }

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        long generation = deviceGeneration;
        // Authorization may finish during browser navigation. The completion
        // event will discover devices as soon as the new document is ready.
        if (browserNavigating)
        {
            automaticRefreshPending = true;
            return;
        }
        await RefreshDeviceListAsync(current, generation, ct);
        var playback = await current.GetPlaybackAsync(ct);
        EnsureDeviceGeneration(generation);
        TrackText.Text = playback.Track?.Label ?? "No track information";
        TrackStatus.Text = playback.Track is null ? "No current music track." : playback.Playing ? "Now playing" : "Paused";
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

    // The presence monitor shares the existing serialized API operation gate.
    // It never discovers or selects a device, sends playback commands, or
    // publishes metadata from an unrelated active Spotify Connect device.
    // Null means the gate is busy; Empty means there is no publishable track.
    internal async Task<SpotifyPlayback?> ReadPlaybackForPresenceAsync(CancellationToken voiceToken)
    {
        voiceToken.ThrowIfCancellationRequested();
        if (closing || api?.HasSession != true) return SpotifyPlayback.Empty;
        if (browserNavigating || DeviceBox.SelectedItem is not SpotifyDevice device)
        {
            RequestMissingDeviceRecovery();
            return SpotifyPlayback.Empty;
        }
        if (busy) return null;
        var current = api;
        long generation = deviceGeneration;
        SpotifyPlayback? result = null;
        Exception? error = null;
        await RunAsync(async shutdownToken =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, voiceToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                result = await current.GetPlaybackAsync(timeout.Token, device.Id,
                    ignoreOtherDevice: true, logPlayback: false);
                voiceToken.ThrowIfCancellationRequested();
                if (closing || browserNavigating || generation != deviceGeneration ||
                    !ReferenceEquals(api, current) || (DeviceBox.SelectedItem as SpotifyDevice)?.Id != device.Id)
                    result = SpotifyPlayback.Empty;
                if (!closing)
                {
                    TrackText.Text = result.Track?.Label ?? "No track information";
                    TrackStatus.Text = result.Track is null ? "No current track on the selected device." :
                        result.Playing ? "Now playing" : "Paused";
                }
                // A 204 or playback on a different device is not proof that
                // the selected device is gone. Periodically verify by reading
                // the actual Connect list, not by starting/resuming music.
                if (result.Track is null && !closing && !browserNavigating &&
                    generation == deviceGeneration && ReferenceEquals(api, current) &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(lastDeviceDiscovery) >= TimeSpan.FromSeconds(30))
                {
                    lastDeviceDiscovery = System.Diagnostics.Stopwatch.GetTimestamp();
                    await RefreshDeviceListAsync(current, generation, timeout.Token);
                }
            }
            catch (Exception ex) { error = ex; }
        });
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return result;
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingDevices && DeviceBox?.SelectedItem is SpotifyDevice selected)
        {
            preferredDevice = selected;
            deviceRecoveryStop?.Cancel();
        }
        UpdateControls();
    }

    private async Task<SpotifyDevice> GetCommandDeviceAsync(SpotifyApi current, long generation, CancellationToken ct)
    {
        EnsureDeviceGeneration(generation);
        if (!automaticRefreshPending && DeviceBox.SelectedItem is SpotifyDevice selected) return selected;
        return await RefreshDeviceListAsync(current, generation, ct) ??
            throw new SpotifyException("No matching Spotify device is available. Start playback in the web player or choose a device.");
    }

    private Task<SpotifyDevice> ExecuteDeviceCommandAsync(SpotifyApi current, SpotifyDevice device,
        long generation, Func<SpotifyDevice, CancellationToken, Task> send, CancellationToken ct,
        Func<bool>? allowed = null) =>
        current.ExecuteWithDeviceRecoveryAsync(device, (target, token) =>
        {
            EnsureDeviceGeneration(generation);
            CheckPlaybackAllowed(allowed, token);
            return send(target, token);
        }, (devices, selected) =>
        {
            EnsureDeviceGeneration(generation);
            ApplyDevices(devices, selected);
            current.LogSelection(selected);
        }, ct);
    private void Search_Changed(object sender, TextChangedEventArgs e) => UpdateControls();

    private async void Play_Click(object sender, RoutedEventArgs e) => await SearchAndPlayAsync();

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAndPlayAsync();
    }

    internal Task SearchAndPlayAsync()
    {
        // Enter remains usable for editing even during background requests,
        // but must follow exactly the same readiness rule as the Play button.
        if (!PlayButton.IsEnabled) return Task.CompletedTask;
        string query = SearchBox.Text.Trim();
        return RunAsync(ct => SearchAndPlayCoreAsync(query, ct));
    }

    private static void CheckPlaybackAllowed(Func<bool>? allowed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (allowed is not null && !allowed())
            throw new SpotifyException("Playback command no longer allowed: check the voice channel and desktop permission.");
    }

    private async Task<SpotifyTrack?> SearchAndPlayCoreAsync(string query, CancellationToken ct,
        Func<bool>? allowed = null, PlayRequestOutcome? outcome = null)
    {
        CheckPlaybackAllowed(allowed, ct);
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        long generation = deviceGeneration;
        var device = await GetCommandDeviceAsync(current, generation, ct);
        CheckPlaybackAllowed(allowed, ct);
        StatusText.Text = "Resolving Spotify track…";
        var track = await current.ResolveTrackAsync(query, ct);
        if (outcome is not null) outcome.Track = track;
        if (track is null)
        {
            if (outcome is not null) outcome.Status = "not_found";
            StatusText.Text = "No tracks found.";
            return null;
        }
        device = await ExecuteDeviceCommandAsync(current, device, generation,
            async (target, token) =>
            {
                await current.PlayAsync(track, target.Id, token);
                if (outcome is not null) outcome.Status = "accepted";
            }, ct, allowed);
        EnsureDeviceGeneration(generation);
        TrackText.Text = track.Label;
        TrackStatus.Text = "Playback requested on " + device.Name + ".";
        StatusText.Text = "Spotify accepted the play command.";
        return track;
    }

    private async Task ControlCoreAsync(PlaybackCommand command, CancellationToken ct, Func<bool>? allowed = null)
    {
        CheckPlaybackAllowed(allowed, ct);
        var current = api ?? throw new SpotifyException("Connect Spotify first.");
        long generation = deviceGeneration;
        var device = await GetCommandDeviceAsync(current, generation, ct);
        device = await ExecuteDeviceCommandAsync(current, device, generation,
            (target, token) => current.ControlAsync(command, target.Id, token, () =>
            {
                EnsureDeviceGeneration(generation);
                CheckPlaybackAllowed(allowed, token);
            }), ct, allowed);
        EnsureDeviceGeneration(generation);
        TrackStatus.Text = command + " requested on " + device.Name + ".";
        StatusText.Text = "Spotify accepted the playback command. Refresh to see the current track.";
    }

    private async void Transport_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !Enum.TryParse<PlaybackCommand>(button.Tag as string, out var command)) return;
        await RunAsync(ct => ControlCoreAsync(command, ct));
    }

    // This guard is created and evaluated only on the WPF dispatcher.
    // Bind controls to the current voice session, account and device, not
    // the last track: Next/Previous deliberately change the current track.
    private TransportControlOffer? CreateTransportOffer(CancellationToken voiceToken)
    {
        var current = api;
        if (current?.HasSession != true || DeviceBox.SelectedItem is not SpotifyDevice device)
            return null;
        long generation = deviceGeneration;
        return new(() => !closing && !voiceToken.IsCancellationRequested &&
            ReferenceEquals(api, current) && current.HasSession && !browserNavigating &&
            deviceGeneration == generation && (DeviceBox.SelectedItem as SpotifyDevice)?.Id == device.Id);
    }

    // Both local and Discord commands use the same operation gate and device
    // recovery; remote commands cannot choose an unrelated device automatically.
    internal async Task<ChatPlaybackReply> ExecuteChatCommandAsync(ChatPlaybackRequest request, Func<bool> allowed,
        CancellationToken voiceSessionToken, DiscordRequestIdentity? identity = null,
        DiscordRequestIdentity? playlistOwner = null)
    {
        if (request.Transport is { } controls)
        {
            if (!TransportControlRegistry.IsButtonAction(request.Action) || !controls.IsCurrent())
                return "These playback controls have expired because the voice session or Spotify connection changed. Use a playback command again.";
            var originalAllowed = allowed;
            allowed = () => originalAllowed() && controls.IsCurrent();
        }
        if ((request.Action is ChatPlaybackAction.Like or ChatPlaybackAction.Unlike or ChatPlaybackAction.Playlist) && identity is null)
            return "A Discord user identity is required for playlist commands.";
        // A button is authorized only for the original live voice session
        // and Spotify authorization/device selection.
        if (request.Selection is { } selection &&
            (request.Action != ChatPlaybackAction.Playlist || !selection.IsCurrent()))
            return "This playlist selection has expired because the voice session or Spotify connection changed. Run /playlist again.";
        if (request.Action == ChatPlaybackAction.Playlist &&
            ((request.PlaylistUserId.HasValue && playlistOwner?.UserId != request.PlaylistUserId) ||
             (request.PlaylistUserId.HasValue && request.PlaylistName is not null) ||
             (request.PlaylistName is not null && (string.IsNullOrWhiteSpace(request.PlaylistName) || request.PlaylistName.Length > 250))))
            return "Use /playlist without arguments, or specify either user or name (not both).";
        // Record authorized Discord /play and /playlist requests, not desktop
        // playback or rejected calls from outside the active voice channel.
        bool isPlaylist = request.Action == ChatPlaybackAction.Playlist;
        bool isTrack = request.Action == ChatPlaybackAction.Play;
        if ((!isTrack && !isPlaylist) || identity is null || closing ||
            voiceSessionToken.IsCancellationRequested || !allowed() ||
            (isTrack && (string.IsNullOrWhiteSpace(request.Song) || request.Song.Length > 500)))
            return await ExecuteChatCommandCoreAsync(request, allowed, voiceSessionToken, identity, playlistOwner, null);
        string query = isPlaylist
            ? request.PlaylistName?.Trim() ?? (request.PlaylistUserId.HasValue ? $"<@{request.PlaylistUserId.Value}>" : "own playlist")
            : request.Song!.Trim();

        var outcome = new PlayRequestOutcome();
        bool recorded = false, historyError = false;
        try
        {
            recorded = musicStore.BeginRequest(identity, query, isPlaylist ? "playlist" : "track");
            if (!recorded) return "This playback request has already been processed.";
        }
        catch (Exception ex) when (DiscordMusicStore.IsStorageError(ex))
        {
            historyError = true;
            DiagnosticLog.Write("Music history", $"Could not record request: {ex.GetType().Name}.");
        }

        ChatPlaybackReply response;
        try
        {
            response = await ExecuteChatCommandCoreAsync(request, allowed, voiceSessionToken, identity, playlistOwner, outcome);
        }
        finally
        {
            if (recorded)
            {
                try { musicStore.CompleteRequest(identity.InteractionId, outcome); }
                catch (Exception ex) when (DiscordMusicStore.IsStorageError(ex))
                {
                    historyError = true;
                    DiagnosticLog.Write("Music history", $"Could not complete request: {ex.GetType().Name}.");
                }
            }
        }
        return historyError ? response with { Text = response.Text + "\nWarning: local playback history could not be saved." } : response;
    }

    private async Task<ChatPlaybackReply> ExecuteChatCommandCoreAsync(ChatPlaybackRequest request, Func<bool> allowed,
        CancellationToken voiceSessionToken, DiscordRequestIdentity? identity, DiscordRequestIdentity? playlistOwner,
        PlayRequestOutcome? outcome)
    {
        if (closing || voiceSessionToken.IsCancellationRequested || !allowed())
            return "Playback commands are not available in this voice session.";
        if (busy || browserNavigating)
            return new ChatPlaybackReply("Spotify is busy. Try again shortly.", Transport: request.Transport);
        if (api?.HasSession != true) return "Connect Spotify in BadWolfAudioBot first.";
        if (preferredDevice is null && DeviceBox.SelectedItem is not SpotifyDevice)
            return "Select a Spotify Connect device in BadWolfAudioBot first.";
        if (request.Action == ChatPlaybackAction.Play &&
            (string.IsNullOrWhiteSpace(request.Song) || request.Song.Length > 500))
            return "Enter a non-empty song title of at most 500 characters.";

        string result = "Spotify command failed. Check the desktop controller.";
        PlaylistChoiceOffer? offer = null;
        TransportControlOffer? controls = null;
        await RunAsync(async shutdownToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, voiceSessionToken);
            var ct = linked.Token;
            try
            {
                if (request.Action == ChatPlaybackAction.Play)
                {
                    if (outcome is not null) outcome.Status = "failed";
                    var track = await SearchAndPlayCoreAsync(request.Song!.Trim(), ct, allowed, outcome);
                    result = track is null ? "No tracks found." : "Playback requested: " + track.Label;
                    if (track is not null && allowed() && !ct.IsCancellationRequested)
                        controls = CreateTransportOffer(voiceSessionToken);
                }
                else if (request.Action == ChatPlaybackAction.Playlist)
                {
                    if (outcome is not null) outcome.Status = "failed";
                    CheckPlaybackAllowed(allowed, ct);
                    var current = api ?? throw new SpotifyException("Connect Spotify first.");
                    long generation = deviceGeneration;
                    var device = await GetCommandDeviceAsync(current, generation, ct);
                    void CheckPlaylistAccess()
                    {
                        EnsureDeviceGeneration(generation);
                        CheckPlaybackAllowed(allowed, ct);
                        if (request.Selection is { } selected && !selected.IsCurrent())
                            throw new SpotifyException("This playlist selection has expired. Run /playlist again.");
                    }
                    CheckPlaylistAccess();
                    if (request.Selection is null && SpotifyApi.IsLikedSongsName(request.PlaylistName))
                    {
                        StatusText.Text = "Loading Liked Songs…";
                        if (outcome is not null) outcome.CollectionName = "Liked Songs";
                        var tracks = await current.ReadLikedSongsAsync(CheckPlaylistAccess, ct);
                        CheckPlaylistAccess();
                        if (tracks.Count == 0)
                        {
                            if (outcome is not null) outcome.Status = "not_found";
                            result = "Liked Songs contains no playable tracks.";
                        }
                        else
                        {
                            device = await ExecuteDeviceCommandAsync(current, device, generation,
                                (target, token) => current.PlayLikedSongsAsync(tracks, target.Id, token, CheckPlaylistAccess), ct, allowed);
                            if (outcome is not null) outcome.Status = "accepted";
                            EnsureDeviceGeneration(generation);
                            TrackText.Text = "Liked Songs";
                            TrackStatus.Text = "Liked Songs playback requested on " + device.Name + ".";
                            result = $"Playback requested: Liked Songs ({tracks.Count} playable tracks).";
                        }
                        StatusText.Text = result;
                        return;
                    }
                    var member = playlistOwner ?? identity!;
                    StatusText.Text = "Resolving Spotify playlist…";
                    SpotifyPlaylist? playlist;
                    try
                    {
                        // A button selects the exact trusted result from the
                        // prior search, with no second metadata/catalog lookup.
                        playlist = request.Selection is { } chosen ? chosen.Playlist :
                            request.PlaylistName is string name
                                ? await current.ResolveNamedPlaylistAsync(name, CheckPlaylistAccess, ct)
                                : await current.ResolvePersonalPlaylistAsync(musicStore, member, CheckPlaylistAccess, ct);
                    }
                    catch (SpotifyPlaylistChoiceException ex)
                    {
                        CheckPlaylistAccess();
                        string selectedDeviceId = device.Id;
                        // Evaluated only on this WPF dispatcher by a subsequent
                        // command. No stale buttons may cross a voice session,
                        // account reconnect, navigation or device change.
                        offer = new PlaylistChoiceOffer(ex.Candidates, () =>
                            !closing && !voiceSessionToken.IsCancellationRequested && ReferenceEquals(api, current) &&
                            !browserNavigating && deviceGeneration == generation &&
                            (DeviceBox.SelectedItem as SpotifyDevice)?.Id == selectedDeviceId);
                        if (outcome is not null) outcome.Status = "rejected";
                        result = ex.Message.Replace("Use /playlist name: with an exact Spotify link:",
                            "Select a playlist or album using the buttons below (or use its Spotify link):");
                        StatusText.Text = "Several matching results found. Awaiting selection in Discord.";
                        return;
                    }
                    if (outcome is not null) outcome.Playlist = playlist;
                    CheckPlaylistAccess();
                    if (playlist is null)
                    {
                        if (outcome is not null) outcome.Status = "not_found";
                        result = request.PlaylistName is not null ? "No matching Spotify playlist or album found." :
                            $"No playlist exists for '{member.DisplayName}'. Use /like to create your own playlist.";
                    }
                    else
                    {
                        device = await ExecuteDeviceCommandAsync(current, device, generation,
                            async (target, token) =>
                            {
                                try
                                {
                                    await current.PlayPlaylistAsync(playlist, target.Id, token, CheckPlaylistAccess);
                                }
                                catch (SpotifyException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
                                {
                                    throw new SpotifyException($"Found {playlist.ContextType} '{playlist.Name}', but playback was denied. {ex.Message}", ex.StatusCode);
                                }
                                if (outcome is not null) outcome.Status = "accepted";
                            }, ct, allowed);
                        EnsureDeviceGeneration(generation);
                        TrackText.Text = playlist.Name;
                        TrackStatus.Text = $"{playlist.ContextType} playback requested on {device.Name}.";
                        result = $"Playback requested: {playlist.ContextType} '{playlist.Name}'" +
                            (playlist.Kind == SpotifyContextKind.Album && !string.IsNullOrWhiteSpace(playlist.OwnerName)
                                ? $" — {playlist.OwnerName}" : "") + $" — {playlist.Link}";
                    }
                    StatusText.Text = result;
                }
                else if (request.Action is ChatPlaybackAction.Shuffle or ChatPlaybackAction.Repeat)
                {
                    CheckPlaybackAllowed(allowed, ct);
                    var current = api ?? throw new SpotifyException("Connect Spotify first.");
                    long generation = deviceGeneration;
                    var device = await GetCommandDeviceAsync(current, generation, ct);
                    void CheckModeAccess()
                    {
                        EnsureDeviceGeneration(generation);
                        CheckPlaybackAllowed(allowed, ct);
                    }
                    CheckModeAccess();
                    result = await current.ChangePlaybackModeAsync(device.Id, request.Action == ChatPlaybackAction.Shuffle,
                        request.Mode, CheckModeAccess, ct);
                    StatusText.Text = result;
                }
                else if (request.Action == ChatPlaybackAction.NowPlaying)
                {
                    CheckPlaybackAllowed(allowed, ct);
                    var current = api ?? throw new SpotifyException("Connect Spotify first.");
                    long generation = deviceGeneration;
                    var device = await GetCommandDeviceAsync(current, generation, ct);
                    CheckPlaybackAllowed(allowed, ct);
                    var playback = await current.GetPlaybackAsync(ct, device.Id);
                    EnsureDeviceGeneration(generation);
                    CheckPlaybackAllowed(allowed, ct);
                    result = playback.Describe();
                }
                else if (request.Action is ChatPlaybackAction.Like or ChatPlaybackAction.Unlike)
                {
                    CheckPlaybackAllowed(allowed, ct);
                    var current = api ?? throw new SpotifyException("Connect Spotify first.");
                    long generation = deviceGeneration;
                    var device = await GetCommandDeviceAsync(current, generation, ct);
                    CheckPlaybackAllowed(allowed, ct);
                    // Fetch the actual current track instead of trusting the last search or UI label.
                    var playback = await current.GetPlaybackAsync(ct, device.Id);
                    EnsureDeviceGeneration(generation);
                    CheckPlaybackAllowed(allowed, ct);
                    if (playback.Track is null)
                    {
                        result = "No current Spotify track to add or remove.";
                    }
                    else
                    {
                        if (identity is null) throw new SpotifyException("A Discord user identity is required.");
                        void CheckPlaylistAccess()
                        {
                            EnsureDeviceGeneration(generation);
                            CheckPlaybackAllowed(allowed, ct);
                        }
                        result = await current.ChangePersonalPlaylistAsync(musicStore, identity, playback.Track,
                            request.Action == ChatPlaybackAction.Like, CheckPlaylistAccess, ct);
                        StatusText.Text = result;
                    }
                }
                else
                {
                    var command = request.Action switch
                    {
                        ChatPlaybackAction.Pause => PlaybackCommand.Pause,
                        ChatPlaybackAction.Resume => PlaybackCommand.Resume,
                        ChatPlaybackAction.Next => PlaybackCommand.Next,
                        ChatPlaybackAction.Previous => PlaybackCommand.Previous,
                        _ => throw new ArgumentOutOfRangeException(nameof(request))
                    };
                    await ControlCoreAsync(command, ct, allowed);
                    if (allowed() && !ct.IsCancellationRequested)
                        controls = CreateTransportOffer(voiceSessionToken);
                    result = request.Action switch
                    {
                        ChatPlaybackAction.Pause => "Playback paused.",
                        ChatPlaybackAction.Resume => "Playback resumed.",
                        ChatPlaybackAction.Next => "Next track requested.",
                        _ => "Previous track requested."
                    };
                }
            }
            catch (SpotifyException ex) { result = ex.Message; throw; }
            catch (OperationCanceledException)
            {
                if (outcome is not null && outcome.Status != "accepted") outcome.Status = "cancelled";
                result = "Playback command cancelled or timed out.";
                throw;
            }
            catch (Exception ex) when (DiscordMusicStore.IsStorageError(ex))
            {
                DiagnosticLog.Write("Music history", $"Local database unavailable: {ex.GetType().Name}.");
                result = "The local music database is unavailable. No unverified playlist will be modified.";
                StatusText.Text = result;
            }
        });
        // A recoverable error (including a busy operation) should not remove
        // working controls. Never renew a panel whose guard or access failed.
        if (controls is null && request.Transport is { } previous &&
            !voiceSessionToken.IsCancellationRequested && allowed() && previous.IsCurrent())
            controls = previous;
        return new ChatPlaybackReply(result, offer, controls);
    }

    internal Task CloseAsync() => closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        closing = true;
        shutdown.Cancel();
        try
        {
            await operation;
            await deviceRecoveryTask;
        }
        finally
        {
            if (api?.HasSession == true && preferredDevice is { } device)
            {
                var next = settings with
                {
                    PreferredDeviceId = device.Id,
                    PreferredDeviceName = device.Name,
                    PreferredDeviceType = device.Type
                };
                try { if (next != settings) Save(next); }
                catch (SpotifyException ex) { DiagnosticLog.Write("Spotify API", ex.Message); }
            }
            // Do not wait on browser creation if the window closes before its HWND is ready.
            SpotifyBrowser.Dispose();
            http.Dispose();
            shutdown.Dispose();
        }
    }
}
