using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace BadWolfAudioBot.Spotify;

public partial class SpotifyPanel
{
    private CancellationTokenSource? deviceRecoveryStop;
    private Task deviceRecoveryTask = Task.CompletedTask;
    private long lastDeviceDiscovery = System.Diagnostics.Stopwatch.GetTimestamp();
    private SpotifyApi? blockedRecoveryApi;
    private long blockedRecoveryGeneration;

    // This recovery is read-only and independent of the Discord relay. It
    // starts only for an explicitly selected (or previously saved) device.
    // No ambiguous playback command is replayed, no device is substituted,
    // and no browser reload is triggered merely by a missing device.
    private void RequestMissingDeviceRecovery()
    {
        if (closing || browserNavigating || deviceRecoveryStop is not null ||
            api?.HasSession != true || preferredDevice is null || DeviceBox.SelectedItem is not null ||
            ReferenceEquals(blockedRecoveryApi, api) && blockedRecoveryGeneration == deviceGeneration)
            return;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var current = api;
        var original = preferredDevice;
        long generation = deviceGeneration;
        deviceRecoveryStop = stop;
        // A caller can be on the WPF thread without a DispatcherSynchronizationContext
        // (for example during initialization or a synchronously raised event).
        // Start on the Dispatcher so delays and the serialized API gate resume there.
        deviceRecoveryTask = Dispatcher.InvokeAsync(new Func<Task>(() =>
            RecoverMissingDeviceAsync(current, original, generation, stop))).Task.Unwrap();
    }

    private async Task RecoverMissingDeviceAsync(SpotifyApi current, SpotifyDevice original,
        long generation, CancellationTokenSource stop)
    {
        var ct = stop.Token;
        bool Current() => !closing && !ct.IsCancellationRequested && ReferenceEquals(api, current) &&
            current.HasSession && generation == deviceGeneration && !browserNavigating &&
            preferredDevice?.Id == original.Id && DeviceBox.SelectedItem is null;
        TimeSpan delay = TimeSpan.FromSeconds(2);
        int failures = 0;
        bool permanentFailure = false;
        try
        {
            while (Current())
            {
                DiagnosticLog.Write("Spotify recovery", $"Waiting {delay.TotalSeconds:0}s to rediscover selected device.");
                await Task.Delay(delay, ct);
                // Wait outside the shared API gate, so Telegram, explicit
                // playback and account operations can proceed between tries.
                while (Current() && busy) await Task.Delay(500, ct);
                if (!Current()) break;
                TimeSpan? serverDelay = null;
                await RunAsync(async token =>
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    try
                    {
                        if (!Current()) return;
                        var selected = await RefreshDeviceListAsync(current, generation, timeout.Token);
                        if (selected is not null)
                        {
                            DiagnosticLog.Write("Spotify recovery", "Selected device rediscovered. No playback command sent.");
                            StatusText.Text = "Spotify device recovered. Playback was not changed.";
                        }
                        else if (Current())
                            StatusText.Text = "Selected Spotify device unavailable or ambiguous. Retrying discovery; use Refresh or Reload if needed.";
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested || closing) { }
                    catch (SpotifyException ex)
                    {
                        serverDelay = ex.RetryAfter;
                        // Permission/auth errors require operator intervention.
                        // A 429, 408 or 5xx is transient.
                        if (ex.StatusCode is HttpStatusCode status &&
                            (int)status is >= 400 and < 500 &&
                            status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout))
                            permanentFailure = true;
                        else if (!current.HasSession) permanentFailure = true;
                        if (Current()) StatusText.Text = "Spotify device recovery: " + ex.Message;
                        DiagnosticLog.Write("Spotify recovery", $"Discovery failed: {ex.StatusCode?.ToString() ?? ex.GetType().Name}.");
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
                    {
                        if (Current()) StatusText.Text = "Spotify device discovery temporarily unavailable. Retrying.";
                        DiagnosticLog.Write("Spotify recovery", "Discovery failed: " + ex.GetType().Name + ".");
                    }
                    catch (Exception ex)
                    {
                        permanentFailure = true;
                        if (Current()) StatusText.Text = "Spotify device recovery failed. Use Refresh after checking settings.";
                        DiagnosticLog.Write("Spotify recovery", "Discovery stopped: " + ex.GetType().Name + ".");
                    }
                });
                if (permanentFailure)
                {
                    blockedRecoveryApi = current;
                    blockedRecoveryGeneration = generation;
                    break;
                }
                if (!Current()) break;
                failures = Math.Min(6, failures + 1);
                delay = TimeSpan.FromSeconds(Math.Min(60, 2 * (1 << failures)));
                // Honor Spotify's explicit rate limit. Do not retry on a
                // shorter interval just because the normal backoff is capped.
                if (serverDelay is TimeSpan retry && retry > delay) delay = retry;
                if (delay > TimeSpan.FromDays(20)) delay = TimeSpan.FromDays(20);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            blockedRecoveryApi = current;
            blockedRecoveryGeneration = generation;
            DiagnosticLog.Write("Spotify recovery", "Unexpected discovery failure: " + ex.GetType().Name + ".");
            if (!closing) StatusText.Text = "Spotify device recovery failed. Use Refresh after checking settings.";
        }
        finally
        {
            if (ReferenceEquals(deviceRecoveryStop, stop)) deviceRecoveryStop = null;
            stop.Dispose();
            // A navigation can finish while the old recovery is still
            // winding down. Its new generation may need a fresh discovery.
            if (generation != deviceGeneration || !ReferenceEquals(api, current) ||
                preferredDevice?.Id != original.Id)
                RequestMissingDeviceRecovery();
        }
    }
}
