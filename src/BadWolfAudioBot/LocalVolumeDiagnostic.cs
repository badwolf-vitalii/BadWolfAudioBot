using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace BadWolfAudioBot;

// Only invoked by the isolated, synthetic-tone diagnostic, never by the
// normal embedded player or the relay. All mixer changes are temporary.
internal static class LocalVolumeDiagnostic
{
    internal static Task<string> RunAsync(AudioSource source, HashSet<uint> browserPids,
        CancellationToken stop) =>
        Task.Factory.StartNew(() => Run(source, browserPids, stop), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static string Run(AudioSource source, HashSet<uint> browserPids, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<MMDevice>();
        var sessions = new List<(AudioSessionControl Control, float Volume, bool Mute)>();
        var results = new List<string>();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = cancel.Token;
        Task capture = Task.CompletedTask;
        try
        {
            // Restrict enumeration to the isolated WebView2 process group.
            // Never change endpoint master volume, system sounds or host audio.
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                devices.Add(device);
                var collection = device.AudioSessionManager.Sessions;
                for (int i = 0; i < collection.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var session = collection[i];
                    bool keep = false;
                    try
                    {
                        if (session.IsSystemSoundsSession || !browserPids.Contains(session.GetProcessID) ||
                            session.SimpleAudioVolume is not { } volume) continue;
                        sessions.Add((session, volume.Volume, volume.Mute));
                        keep = true;
                    }
                    finally { if (!keep) session.Dispose(); }
                }
            }
            if (sessions.Count == 0)
                return "Local volume: no isolated browser mixer session found. Test inconclusive.";

            var buffer = new PcmBuffer(PcmBuffer.FrameBytes * 15);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            capture = Task.Factory.StartNew(() =>
            {
                try { WasapiCaptureSession.Run(source, buffer, ready, token); }
                catch (Exception ex) { ready.TrySetException(ex); throw; }
                finally { ready.TrySetCanceled(token); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            ready.Task.WaitAsync(TimeSpan.FromSeconds(4), token).GetAwaiter().GetResult();
            var peaks = new List<double>();
            var counts = new List<long>();
            byte[] frame = new byte[PcmBuffer.FrameBytes];
            // Repeat the reference level at the end to detect a stopped tone
            // or an unrelated change during the measurement.
            foreach (float level in new[] { 1f, 0.25f, 0f, 1f })
            {
                token.ThrowIfCancellationRequested();
                if (!source.IsSameWindow()) throw new InvalidOperationException("Diagnostic browser closed.");
                foreach (var session in sessions)
                {
                    var volume = session.Control.SimpleAudioVolume;
                    volume.Volume = level;
                    volume.Mute = false;
                    if (Math.Abs(volume.Volume - level) > 0.01f || volume.Mute)
                        throw new InvalidOperationException("Windows did not apply the requested session volume.");
                }
                if (token.WaitHandle.WaitOne(350)) token.ThrowIfCancellationRequested();
                // Discard samples produced before the volume change settled.
                for (int i = 0; i < 15; i++) buffer.Read(frame, PcmBuffer.FrameBytes * 15);
                double peak = 0;
                long bytes = 0;
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromSeconds(1.25))
                {
                    if (token.WaitHandle.WaitOne(20)) token.ThrowIfCancellationRequested();
                    if (capture.IsCompleted) capture.GetAwaiter().GetResult();
                    bytes += buffer.Read(frame, PcmBuffer.FrameBytes * 8);
                    peak = Math.Max(peak, PcmBuffer.ApplyVolume(frame, 1));
                }
                peaks.Add(peak);
                counts.Add(bytes);
                string label = peaks.Count == 4 ? "100% repeat" : level.ToString("P0");
                results.Add($"{label}: capture {peak:P2} ({bytes} bytes)");
            }
            bool valid = peaks[0] >= 0.001 && peaks[3] >= 0.001 &&
                Math.Abs(peaks[3] / peaks[0] - 1) <= 0.15 && counts.All(x => x >= PcmBuffer.FrameBytes * 20);
            string verdict = !valid ? "Inconclusive: reference signal unstable or incomplete."
                : Math.Abs(peaks[1] / peaks[0] - 1) <= 0.15 && Math.Abs(peaks[2] / peaks[0] - 1) <= 0.15
                    ? "Capture level unchanged by local session volume."
                    : "Local session volume affects capture (see measured levels).";
            return $"Local volume comparison ({sessions.Count} isolated session(s)):\n" +
                string.Join("\n", results) + "\n" + verdict;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return "Local volume comparison failed: " + ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            // Restore every original session setting, even after cancellation,
            // partial failure or closing the diagnostic. No production mixer
            // settings are persisted by this probe.
            foreach (var session in sessions)
            {
                try
                {
                    var volume = session.Control.SimpleAudioVolume;
                    volume.Volume = session.Volume;
                    volume.Mute = session.Mute;
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("Window audio test", $"Could not restore isolated session: {ex.GetType().Name}.");
                }
                finally { session.Control.Dispose(); }
            }
            foreach (var device in devices) device.Dispose();
            cancel.Cancel();
            _ = capture.ContinueWith(task =>
            {
                if (task.IsFaulted) _ = task.Exception;
                cancel.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
