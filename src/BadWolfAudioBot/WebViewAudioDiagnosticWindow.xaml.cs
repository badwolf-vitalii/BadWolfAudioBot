using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BadWolfAudioBot;

// Diagnose only an original, locally generated tone in an isolated WebView2.
// Never use this path for third-party media, or connect it to the audio relay.
public partial class WebViewAudioDiagnosticWindow : Window
{
    private CancellationTokenSource? activeMeasurement;
    private bool closed, measuring, pageReady, startingTone, closeRequested;
    private CoreWebView2? diagnosticBrowser;
    private const string LocalOrigin = "https://audio-test.invalid/";

    internal static string TestProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BadWolfAudioBot", "AudioTestBrowserProfile");

    internal const string LocalPage = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'">
        <style>
        body { margin: 20px; font: 14px system-ui; color: #e8edf6; background: #182332; }
        h2 { font-size: 15px; margin: 0 0 10px; }
        button { padding: 8px 14px; border: 0; border-radius: 6px; background: #285dc8; color: white; font: inherit; cursor: pointer; }
        button:disabled { opacity: .5; }
        </style></head><body>
        <h2>Local audio signal · 440 Hz</h2>
        <p id="status">Ready. Use the Play test tone button in the dialog.</p>
        <button id="play">Play in browser</button>
        <script>
        const button = document.getElementById('play');
        const status = document.getElementById('status');
        let context = null;
        window.startLocalTone = async () => {
            if (context) return;
            button.disabled = true;
            let oscillator;
            try {
                context = new AudioContext();
                await Promise.race([
                    context.resume(),
                    new Promise((_, reject) => setTimeout(() => reject(new Error('Audio start timed out')), 2000))
                ]);
                if (context.state !== 'running') throw new Error('Audio is not running');
                oscillator = context.createOscillator();
                const gain = context.createGain();
                oscillator.frequency.value = 440;
                gain.gain.value = 0.06;
                oscillator.connect(gain).connect(context.destination);
                oscillator.onended = () => {
                    context.close();
                    context = null;
                    status.textContent = 'Tone finished. You can repeat the test.';
                    button.disabled = false;
                };
                oscillator.start();
                oscillator.stop(context.currentTime + 22);
                status.textContent = 'Playing the local test tone...';
            } catch {
                if (context) context.close();
                context = null;
                status.textContent = 'Could not start audio. Click Play in browser to retry.';
                button.disabled = false;
            }
        };
        button.addEventListener('click', window.startLocalTone);
        </script></body></html>
        """;

    public WebViewAudioDiagnosticWindow() : this(TestProfilePath) { }

    internal WebViewAudioDiagnosticWindow(string profilePath)
    {
        InitializeComponent();
        TestBrowser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = profilePath
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await TestBrowser.EnsureCoreWebView2Async();
            if (closed) return;
            var browser = diagnosticBrowser = TestBrowser.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            // Serve only the test document from memory. No real network destination
            // and no ambiguous about:blank/data: navigation to cancel.
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += (_, args) =>
            {
                bool localPage = args.Request.Uri == LocalOrigin &&
                    args.ResourceContext == CoreWebView2WebResourceContext.Document &&
                    args.Request.Method == "GET";
                args.Response = browser.Environment.CreateWebResourceResponse(
                    new MemoryStream(localPage ? Encoding.UTF8.GetBytes(LocalPage) : Array.Empty<byte>()),
                    localPage ? 200 : 403, localPage ? "OK" : "Forbidden",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            browser.NavigationStarting += (_, args) =>
            {
                if (args.Uri != LocalOrigin) args.Cancel = true;
            };
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.NavigationCompleted += Browser_NavigationCompleted;
            browser.IsDocumentPlayingAudioChanged += Browser_AudioChanged;
            browser.ProcessFailed += (_, args) =>
            {
                if (closed) return;
                pageReady = false;
                activeMeasurement?.Cancel();
                PlayToneButton.IsEnabled = false;
                ReportFailure($"Diagnostic browser process failed: {args.ProcessFailedKind}. Reopen the test.");
            };
            browser.Navigate(LocalOrigin);
            await Task.Delay(TimeSpan.FromSeconds(15));
            if (!closed && !pageReady && !measuring)
                ReportFailure("Local test page did not become ready. Close and reopen the test.");
        }
        catch (Exception ex)
        {
            if (!closed) ReportFailure($"Cannot initialize test browser: {ex.Message}");
        }
    }

    private async void Browser_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (closed || diagnosticBrowser is not { } browser) return;
        try
        {
            if (!e.IsSuccess)
            {
                ReportFailure($"Test page navigation failed: {e.WebErrorStatus}. Reopen the test.");
                return;
            }
            if (browser.Source != LocalOrigin ||
                await browser.ExecuteScriptAsync("typeof window.startLocalTone === 'function' && !!document.getElementById('play')") != "true")
            {
                if (!closed) ReportFailure("Test page loaded without its audio controls.");
                return;
            }
            if (closed) return;
            pageReady = true;
            PlayToneButton.IsEnabled = true;
            ResultText.Text = "Ready. Click Play test tone at the bottom of this dialog.";
            DiagnosticLog.Write("Window audio test", "Local diagnostic page loaded and controls verified.");
        }
        catch (Exception ex)
        {
            if (!closed) ReportFailure($"Cannot verify local test page: {ex.Message}");
        }
    }

    private async void PlayTone_Click(object sender, RoutedEventArgs e)
    {
        if (closed || !pageReady || measuring || startingTone || diagnosticBrowser is not { } browser) return;
        startingTone = true;
        PlayToneButton.IsEnabled = false;
        ResultText.Text = "Starting local test tone…";
        try
        {
            await browser.ExecuteScriptAsync("void window.startLocalTone()");
            // A native WPF click need not count as a browser user gesture.
            // If audio is blocked, the local HTML button supplies that gesture.
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (!closed && !measuring && !browser.IsDocumentPlayingAudio)
            {
                ResultText.Text = "Browser did not start audio. Click Play in browser in the test page above.";
                DiagnosticLog.Write("Window audio test", "Native start did not produce browser audio; use local browser button.");
            }
        }
        catch (Exception ex)
        {
            if (!closed) ReportFailure($"Cannot start test tone: {ex.Message}");
        }
        finally
        {
            startingTone = false;
            if (!closed) PlayToneButton.IsEnabled = pageReady && !measuring && !browser.IsDocumentPlayingAudio;
        }
    }

    private void ReportFailure(string message)
    {
        ResultText.Text = message;
        DiagnosticLog.Write("Window audio test", message);
    }

    private async void Browser_AudioChanged(object? sender, object e)
    {
        if (closed || !pageReady || diagnosticBrowser is not { } browser) return;
        if (!browser.IsDocumentPlayingAudio)
        {
            PlayToneButton.IsEnabled = pageReady && !measuring && !startingTone;
            return;
        }
        if (measuring) return;
        measuring = true;
        PlayToneButton.IsEnabled = false;
        var cancel = new CancellationTokenSource();
        activeMeasurement = cancel;
        var token = cancel.Token;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            using var process = Process.GetCurrentProcess();
            var hostSource = new AudioSource("Local WebView2 test", null, process.Id, hwnd,
                process.StartTime.ToUniversalTime());
            var browserSource = hostSource.WithCaptureRoot(checked((int)browser.BrowserProcessId));
            string processes = string.Join(", ", browser.Environment.GetProcessInfos()
                .Select(x => $"{x.Kind}:{x.ProcessId}"));
            DiagnosticLog.Write("Window audio test",
                $"Host PID={process.Id}; diagnostic browser PID={browser.BrowserProcessId}; processes={processes}");
            ResultText.Text = "Measuring host and local browser process trees in parallel…";
            string[] results = await Task.WhenAll(
                MeasureAsync("Host", hostSource, token),
                MeasureAsync("Browser", browserSource, token));
            if (closed) return;
            string result = string.Join(Environment.NewLine, results);
            ResultText.Text = result + Environment.NewLine + "Comparing local mixer volume…";
            // GetProcessInfos is scoped to the isolated test profile. The
            // desktop host and unrelated browser instances must not be changed.
            var pids = browser.Environment.GetProcessInfos()
                .Select(x => checked((uint)x.ProcessId)).ToHashSet();
            pids.Add(browser.BrowserProcessId);
            pids.Remove((uint)process.Id);
            string comparison = await LocalVolumeDiagnostic.RunAsync(browserSource, pids, token);
            if (closed) return;
            result += Environment.NewLine + comparison;
            DiagnosticLog.Write("Window audio test", result);
            ResultText.Text = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!closed) ReportFailure($"Diagnostic failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            activeMeasurement = null;
            cancel.Dispose();
            measuring = false;
            if (!closed) PlayToneButton.IsEnabled = pageReady && !startingTone && !browser.IsDocumentPlayingAudio;
            if (closeRequested && !closed) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private static async Task<string> MeasureAsync(string label, AudioSource source, CancellationToken stop)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = cancel.Token;
        Task capture = Task.CompletedTask;
        try
        {
            var buffer = new PcmBuffer(PcmBuffer.FrameBytes * 15);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            capture = Task.Factory.StartNew(() =>
            {
                try { WasapiCaptureSession.Run(source, buffer, ready, token); }
                catch (Exception ex) { ready.TrySetException(ex); throw; }
                finally { ready.TrySetCanceled(token); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            byte[] frame = new byte[PcmBuffer.FrameBytes];
            long received = 0;
            double peak = 0;
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(20, token);
                if (capture.IsCompleted) await capture;
                received += buffer.Read(frame, PcmBuffer.FrameBytes * 8);
                peak = Math.Max(peak, PcmBuffer.ApplyVolume(frame, 1));
            }
            return $"{label} PID {source.TargetProcessId}: {received} PCM bytes, peak {peak:P2} — " +
                (peak >= 0.001 ? "Signal detected" : "No signal detected");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception ex) { return $"{label} capture failed: {ex.GetType().Name}: {ex.Message}"; }
        finally
        {
            cancel.Cancel();
            // The native activation can outlive a timeout. Observe the worker
            // and keep its cancellation source alive until it has finished.
            _ = capture.ContinueWith(task =>
            {
                if (task.IsFaulted) _ = task.Exception;
                cancel.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        // Keep the diagnostic browser alive until the temporary session
        // changes have been restored, including on Alt+F4.
        if (!measuring) return;
        e.Cancel = true;
        closeRequested = true;
        PlayToneButton.IsEnabled = false;
        activeMeasurement?.Cancel();
        ResultText.Text = "Stopping test and restoring local volume…";
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        closed = true;
        activeMeasurement?.Cancel();
        if (diagnosticBrowser is { } browser)
        {
            browser.NavigationCompleted -= Browser_NavigationCompleted;
            browser.IsDocumentPlayingAudioChanged -= Browser_AudioChanged;
        }
        TestBrowser.Dispose();
    }
}
