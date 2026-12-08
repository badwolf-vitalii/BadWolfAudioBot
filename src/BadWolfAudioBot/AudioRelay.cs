using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace BadWolfAudioBot;

internal sealed class AudioRelay
{
    private double volume = 1;
    private double peak;
    public double Volume { set => Volatile.Write(ref volume, Math.Clamp(value, 0, 1)); }
    public double Peak => Volatile.Read(ref peak);

    // Called from the UI thread: process-loopback activation is asynchronous.
    public async Task RunAsync(AudioSource source, SocketVoiceChannel channel, Action connected, CancellationToken stop)
    {
        if (!source.IsDevice && (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) || !source.IsSameWindow()))
            throw new InvalidOperationException("Application capture requires a supported Windows build and a still-open selected window.");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = session.Token;
        var buffer = new PcmBuffer(PcmBuffer.FrameBytes * 15);
        Exception? failure = null;
        void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
            try { session.Cancel(); } catch (ObjectDisposedException) { }
        }
        Task? capture = null;
        IAudioClient? voice = null;
        Task OnDisconnected(Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Fail(ex ?? new InvalidOperationException("Discord voice disconnected."));
            return Task.CompletedTask;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            voice = await channel.ConnectAsync(selfDeaf: true);
            voice.Disconnected += OnDisconnected;
            ct.ThrowIfCancellationRequested();
            if (voice.ConnectionState != ConnectionState.Connected)
                throw new InvalidOperationException("Discord voice is not connected.");
            if (!source.IsSameWindow())
                throw new InvalidOperationException("Selected window has closed.");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            capture = Task.Factory.StartNew(() =>
            {
                try { WasapiCaptureSession.Run(source, buffer, ready, ct); }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested) Fail(ex);
                    ready.TrySetException(ex);
                }
                finally { ready.TrySetCanceled(ct); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await ready.Task;
            ct.ThrowIfCancellationRequested();
            int bitrate = Math.Min(96000, channel.Bitrate);
            var activeVoice = voice;
            using var output = activeVoice.CreatePCMStream(AudioApplication.Music, bitrate: bitrate, bufferMillis: 100);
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
                        throw new InvalidOperationException("Selected window has closed; select it again to resume.");
                    if (activeVoice.ConnectionState != ConnectionState.Connected)
                        throw new InvalidOperationException("Discord voice disconnected.");
                    buffer.Read(frame, PcmBuffer.FrameBytes * 8);
                    Volatile.Write(ref peak, PcmBuffer.ApplyVolume(frame, Volatile.Read(ref volume)));
                    await output.WriteAsync(frame, 0, frame.Length, ct);
                }
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            session.Cancel();
            Volatile.Write(ref peak, 0);
            if (capture is not null) await capture;
            if (voice is not null)
            {
                voice.Disconnected -= OnDisconnected;
                try { await voice.StopAsync(); }
                catch (Exception ex) { Interlocked.CompareExchange(ref failure, ex, null); }
                finally { voice.Dispose(); }
            }
        }
        if (failure is not null) throw new InvalidOperationException(failure.Message, failure);
    }
}
