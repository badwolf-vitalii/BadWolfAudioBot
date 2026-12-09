using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace BadWolfAudioBot;

internal sealed class AudioRelay
{
    private double volume = 1;
    private double localVolume;
    private double peak;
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
        var buffer = new PcmBuffer(PcmBuffer.FrameBytes * 15);
        var monitorBuffer = localOutput is null ? null : new PcmBuffer(PcmBuffer.FrameBytes * 15);
        Exception? failure = null;
        void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
            try { session.Cancel(); } catch (ObjectDisposedException) { }
        }
        Task? capture = null, monitor = null;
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
            // The capture FIFO and 20 ms timer already supply buffering and pacing.
            // Avoid Discord.Net's independent BufferedWriteStream worker, which can
            // still be sending after it is disposed.
            using var output = activeVoice.CreateDirectPCMStream(AudioApplication.Music, bitrate: bitrate);
            await activeVoice.SetSpeakingAsync(true);
            ct.ThrowIfCancellationRequested();
            DiagnosticLog.Write("Voice", "Direct PCM stream started.");
            connected();
            await Task.Run(async () =>
            {
                var frame = new byte[PcmBuffer.FrameBytes];
                await Task.Delay(60, ct);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                int ticks = 0;
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (++ticks % 25 == 0 && !source.IsSameWindow())
                        throw new InvalidOperationException("Selected window or audio process has closed; select it again to resume.");
                    if (activeVoice.ConnectionState != ConnectionState.Connected)
                        throw new InvalidOperationException("Discord voice disconnected.");
                    ct.ThrowIfCancellationRequested();
                    buffer.Read(frame, PcmBuffer.FrameBytes * 8);
                    Volatile.Write(ref peak, PcmBuffer.ApplyVolume(frame, Volatile.Read(ref volume)));
                    await output.WriteAsync(frame, 0, frame.Length, ct);
                }
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.Write("Voice", ex.ToString()); throw; }
        finally
        {
            session.Cancel();
            Volatile.Write(ref peak, 0);
            if (capture is not null) await capture;
            if (monitor is not null) await monitor;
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
