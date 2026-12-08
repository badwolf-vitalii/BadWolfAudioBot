using System.Diagnostics;
using System.IO;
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
    private bool closed, measuring;

    internal static string TestProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BadWolfAudioBot", "AudioTestBrowserProfile");

    internal const string LocalPage = """
        <!doctype html>
        <html lang="en"><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'">
        <style>
        body { margin: 20px; font: 14px system-ui; color: #e8edf6; background: #182332; }
        button { padding: 10px 18px; border: 0; border-radius: 6px; background: #285dc8; color: white; font: inherit; cursor: pointer; }
        button:disabled { opacity: .5; }
        </style>
        <button id="play">Play test tone (8 seconds)</button>
        <p id="status">A quiet synthetic tone will play through your speakers or headphones.</p>
        <script>
        const button = document.getElementById('play');
        const status = document.getElementById('status');
        button.addEventListener('click', async () => {
            button.disabled = true;
            let context;
            try {
                context = new AudioContext();
                await context.resume();
                const oscillator = context.createOscillator();
                const gain = context.createGain();
                oscillator.frequency.value = 440;
                gain.gain.value = 0.06;
                oscillator.connect(gain).connect(context.destination);
                oscillator.onended = () => {
                    context.close();
                    status.textContent = 'Tone finished. You can repeat the test.';
                    button.disabled = false;
                };
                oscillator.start();
                oscillator.stop(context.currentTime + 8);
                status.textContent = 'Playing the local test tone...';
            } catch {
                if (context) context.close();
                status.textContent = 'Could not play the test tone.';
                button.disabled = false;
            }
        });
        </script></html>
        """;

    public WebViewAudioDiagnosticWindow()
    {
        InitializeComponent();
        TestBrowser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = TestProfilePath
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await TestBrowser.EnsureCoreWebView2Async();
            if (closed) return;
            var browser = TestBrowser.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NavigationStarting += (_, args) =>
            {
                if (args.Uri != "about:blank") args.Cancel = true;
            };
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.IsDocumentPlayingAudioChanged += Browser_AudioChanged;
            browser.NavigateToString(LocalPage);
            ResultText.Text = "Click Play test tone above. Measurement starts automatically.";
        }
        catch (Exception ex)
        {
            if (!closed) ResultText.Text = $"Cannot initialize test browser: {ex.Message}";
        }
    }

    private async void Browser_AudioChanged(object? sender, object e)
    {
        if (closed || measuring || TestBrowser.CoreWebView2?.IsDocumentPlayingAudio != true) return;
        measuring = true;
        var cancel = new CancellationTokenSource();
        activeMeasurement = cancel;
        var token = cancel.Token;
        Task capture = Task.CompletedTask;
        try
        {
            var browser = TestBrowser.CoreWebView2;
            var hwnd = new WindowInteropHelper(this).Handle;
            using var process = Process.GetCurrentProcess();
            var source = new AudioSource("Local WebView2 test", null, process.Id, hwnd,
                process.StartTime.ToUniversalTime());
            string processes = string.Join(", ", browser.Environment.GetProcessInfos()
                .Select(x => $"{x.Kind}:{x.ProcessId}"));
            DiagnosticLog.Write("Window audio test",
                $"Host PID={process.Id}; diagnostic browser PID={browser.BrowserProcessId}; processes={processes}");
            ResultText.Text = "Measuring the application's process-loopback signal…";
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
            bool playing = browser.IsDocumentPlayingAudio;
            string result = $"Host capture: {received} PCM bytes, peak {peak:P2}; browser playing: {playing}.";
            DiagnosticLog.Write("Window audio test", result);
            if (!closed)
                ResultText.Text = result + (peak >= 0.001
                    ? " Signal detected. Process-loopback works for this unprotected test."
                    : " No signal detected. Process-loopback did not capture the test tone.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Window audio test", $"Diagnostic failed: {ex.GetType().Name}: {ex.Message}");
            if (!closed) ResultText.Text = $"Diagnostic failed: {ex.Message}";
        }
        finally
        {
            cancel.Cancel();
            // The existing native activation can take time. Keep the token alive
            // until the capture worker finishes, without blocking the dialog.
            _ = capture.ContinueWith(task =>
            {
                if (task.IsFaulted) _ = task.Exception;
                cancel.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            activeMeasurement = null;
            measuring = false;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        closed = true;
        activeMeasurement?.Cancel();
        if (TestBrowser.CoreWebView2 is { } browser)
            browser.IsDocumentPlayingAudioChanged -= Browser_AudioChanged;
        TestBrowser.Dispose();
    }
}
