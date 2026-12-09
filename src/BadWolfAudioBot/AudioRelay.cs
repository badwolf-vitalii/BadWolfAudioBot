using System.Diagnostics;
using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace BadWolfAudioBot;

internal sealed class AudioRelay
{
    private double volume = 1;
    private double localVolume;
    private double peak;
    private StreamDiagnostics? diagnostics;
    internal StreamDiagnostics? Diagnostics => Volatile.Read(ref diagnostics);
    internal int BufferTargetMs { get; init; } = StreamBufferProfile.DefaultMs;
    internal VoiceUdpMonitor? NetworkMonitor { get; init; }
    // Preserve the pinned Discord.Net default; this is an encoder hint,
    // not measured packet loss. The library does not enable inband FEC.
    internal const int EncoderPacketLossHint = 30;
    public double Volume { set => Volatile.Write(ref volume, Math.Clamp(value, 0, 1)); }
    public double LocalVolume { set => Volatile.Write(ref localVolume, Math.Clamp(value, 0, 1)); }
    public double Peak => Volatile.Read(ref peak);

    // Called from the UI thread: process-loopback activation is asynchronous.
    public async Task RunAsync(AudioSource source, SocketVoiceChannel channel, Action connected, CancellationToken stop,
        AudioSource? localOutput = null, Action<string>? monitorStatus = null)
    {
        if (!source.IsDevice && (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) || !source.IsSameWindow()))
            throw new InvalidOperationException("Application capture requires a supported Windows build and a still-open selected window.");
        if (localOutput is not null && !LocalAudioMonitor.IsValid(source, localOutput))
            throw new InvalidOperationException("Choose a different local output device from the captured endpoint.");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = session.Token;
        var buffer = new PcmBuffer(StreamBufferProfile.CapacityMs * PcmBuffer.BytesPerMillisecond);
        var reader = new StreamPcmReader(buffer, BufferTargetMs);
        var monitorBuffer = localOutput is null ? null : new PcmBuffer(PcmBuffer.FrameBytes * 15);
        Exception? failure = null;
        void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
            try { session.Cancel(); } catch (ObjectDisposedException) { }
        }
        Task? capture = null, monitor = null, diagnosticWorker = null;
        IAudioClient? voice = null;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task OnDisconnected(Exception ex)
        {
            disconnected.TrySetResult();
            if (!ct.IsCancellationRequested)
                Fail(ex ?? new InvalidOperationException("Discord voice disconnected."));
            return Task.CompletedTask;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            NetworkMonitor?.Reset();
            DiagnosticLog.Write("Voice", $"Connecting to voice channel {channel.Id}.");
            voice = await channel.ConnectAsync(selfDeaf: true);
            voice.Disconnected += OnDisconnected;
            ct.ThrowIfCancellationRequested();
            if (voice.ConnectionState != ConnectionState.Connected)
                throw new InvalidOperationException("Discord voice is not connected.");
            if (!source.IsSameWindow())
                throw new InvalidOperationException("Selected window or audio process has closed.");
            if (!source.IsDevice)
                DiagnosticLog.Write("Capture", $"Window PID={source.ProcessId}; audio process root PID={source.TargetProcessId}.");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            capture = Task.Factory.StartNew(() =>
            {
                try { WasapiCaptureSession.Run(source, buffer, ready, ct, monitorBuffer); }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested) Fail(ex);
                    ready.TrySetException(ex);
                }
                finally { ready.TrySetCanceled(ct); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await ready.Task;
            ct.ThrowIfCancellationRequested();
            if (localOutput is not null && monitorBuffer is not null)
            {
                var outputDevice = localOutput;
                monitor = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        LocalAudioMonitor.Run(source.DeviceId!, outputDevice.DeviceId!, monitorBuffer,
                            () => Volatile.Read(ref localVolume),
                            () => monitorStatus?.Invoke("Local monitoring active."), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Write("Local monitor", $"{ex.GetType().Name}: {ex.Message}");
                        monitorStatus?.Invoke("Local monitor unavailable. Discord streaming continues; check your output device.");
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            int bitrate = Math.Min(96000, channel.Bitrate);
            var activeVoice = voice;
            // Our single dedicated sender owns pacing and buffering. Keep the
            // direct stream and existing guarded UDP shutdown semantics; do
            // not introduce Discord.Net's independent buffered-send worker.
            using var output = activeVoice.CreateDirectPCMStream(AudioApplication.Music, bitrate: bitrate, packetLoss: EncoderPacketLossHint);
            await activeVoice.SetSpeakingAsync(true);
            ct.ThrowIfCancellationRequested();
            DiagnosticLog.Write("Voice", $"Direct PCM stream started. Target={reader.TargetMs} ms; capacity={StreamBufferProfile.CapacityMs} ms; Opus={bitrate / 1000} kbps; encoder loss hint={EncoderPacketLossHint}%; inband FEC=off.");
            connected();
            // Slow process checks and disk writes must never run on the audio
            // sender. Cancellation/failure is propagated by the same session.
            diagnosticWorker = Task.Run(async () =>
            {
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                    int ticks = 0;
                    while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    {
                        if (!source.IsSameWindow())
                            throw new InvalidOperationException("Selected window or audio process has closed; select it again to resume.");
                        if (++ticks % 20 == 0 && Diagnostics is { } snapshot)
                            DiagnosticLog.Write("Audio quality", snapshot.ToLogString());
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { if (!ct.IsCancellationRequested) Fail(ex); }
            });
            await Task.Factory.StartNew(() =>
            {
                using var priority = new AudioThreadPriority();
                using var waiter = new AudioFrameWaiter(ct);
                var frame = new byte[PcmBuffer.FrameBytes];
                var deadline = new AudioFrameDeadline(Stopwatch.GetTimestamp(), Stopwatch.Frequency / 50);
                long framesSent = 0, lateFrames = 0, missedPeriods = 0;
                double maxLateMs = 0, maxSendMs = 0;
                void Publish()
                {
                    var pcm = buffer.Snapshot();
                    Volatile.Write(ref diagnostics, new StreamDiagnostics(
                        pcm.Count / (double)PcmBuffer.BytesPerMillisecond, reader.TargetMs, reader.IsBuffering,
                        reader.Underruns, pcm.DroppedBytes / (double)PcmBuffer.BytesPerMillisecond, pcm.Discontinuities,
                        lateFrames, missedPeriods, maxLateMs, maxSendMs, activeVoice.UdpLatency, bitrate,
                        reader.CorrectionPpm, reader.CorrectionSamples, framesSent, reader.BufferingFrames,
                        pcm.CapturedBytes / (double)PcmBuffer.BytesPerMillisecond, pcm.CaptureMmcss,
                        priority.Enabled, waiter.HighResolution)
                    {
                        VoiceWebSocketRttMs = activeVoice.Latency,
                        Network = NetworkMonitor?.Snapshot()
                    });
                }

                try
                {
                    Publish();
                    while (true)
                    {
                        waiter.WaitUntil(deadline.Next);
                        if (activeVoice.ConnectionState != ConnectionState.Connected)
                            throw new InvalidOperationException("Discord voice disconnected.");
                        ct.ThrowIfCancellationRequested();
                        var timing = deadline.Advance(Stopwatch.GetTimestamp());
                        double lateMs = timing.LateTicks * (1000.0 / Stopwatch.Frequency);
                        if (lateMs >= 2) lateFrames++;
                        missedPeriods += timing.MissedPeriods;
                        maxLateMs = Math.Max(maxLateMs, lateMs);
                        reader.Fill(frame);
                        Volatile.Write(ref peak, PcmBuffer.ApplyVolume(frame, Volatile.Read(ref volume)));
                        long started = Stopwatch.GetTimestamp();
                        // Await the entire send synchronously on this dedicated
                        // worker, never on the WPF dispatcher. This keeps MMCSS
                        // and the monotonic timer on one thread and guarantees
                        // there are no concurrent writes to the Opus stream.
                        output.WriteAsync(frame, 0, frame.Length, ct).GetAwaiter().GetResult();
                        maxSendMs = Math.Max(maxSendMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        if (++framesSent % 10 == 0) Publish();
                    }
                }
                finally { Publish(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.Write("Voice", ex.ToString()); throw; }
        finally
        {
            session.Cancel();
            Volatile.Write(ref peak, 0);
            if (capture is not null) await capture;
            if (monitor is not null) await monitor;
            if (diagnosticWorker is not null) await diagnosticWorker;
            if (Diagnostics is { } final)
            {
                // Capture may have finished between the final sender snapshot
                // and this point. Preserve its final counters.
                var pcm = buffer.Snapshot();
                final = final with
                {
                    BufferMs = pcm.Count / (double)PcmBuffer.BytesPerMillisecond,
                    CapturedMs = pcm.CapturedBytes / (double)PcmBuffer.BytesPerMillisecond,
                    DroppedMs = pcm.DroppedBytes / (double)PcmBuffer.BytesPerMillisecond,
                    CaptureDiscontinuities = pcm.Discontinuities,
                    Network = NetworkMonitor?.Snapshot() ?? final.Network
                };
                Volatile.Write(ref diagnostics, final);
                DiagnosticLog.Write("Audio quality", "Final: " + final.ToLogString());
            }
            if (voice is not null)
            {
                try
                {
                    // The awaited direct send loop has ended and its stream is disposed.
                    // SocketGuild owns the audio client and disposes it on Disconnected.
                    // StopAsync only requests cancellation; do not dispose it ourselves.
                    if (ReferenceEquals(channel.Guild.AudioClient, voice))
                    {
                        bool wait = voice.ConnectionState != ConnectionState.Disconnected;
                        await voice.StopAsync();
                        if (wait)
                            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("Voice cleanup", ex.ToString());
                    Interlocked.CompareExchange(ref failure, ex, null);
                }
                finally { voice.Disconnected -= OnDisconnected; }
                DiagnosticLog.Write("Voice", "Streaming session ended.");
            }
        }
        if (failure is not null) throw new InvalidOperationException(failure.Message, failure);
    }
}
