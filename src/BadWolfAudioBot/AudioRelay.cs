using Discord;
using Discord.Audio;
using Discord.WebSocket;
using NAudio.CoreAudioApi;
using NAudio.Wave;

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
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        WasapiRecorder? recorder = null;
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
            var builder = new WasapiRecorderBuilder().WithFormat(new WaveFormat(48000, 16, 2))
                .WithBufferLength(40).WithMmcssThreadPriority("Audio");
            if (source.IsDevice)
            {
                enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(source.DeviceId!);
                recorder = builder.WithDevice(device).WithLoopbackCapture().Build();
            }
            else
            {
                recorder = await builder.WithProcessLoopback((uint)source.ProcessId,
                    ProcessLoopbackMode.IncludeTargetProcessTree).BuildAsync();
            }
            ct.ThrowIfCancellationRequested();
            voice = await channel.ConnectAsync(selfDeaf: true);
            voice.Disconnected += OnDisconnected;
            ct.ThrowIfCancellationRequested();
            if (voice.ConnectionState != ConnectionState.Connected)
                throw new InvalidOperationException("Discord voice is not connected.");
            if (!source.IsSameWindow())
                throw new InvalidOperationException("Selected window has closed.");
            recorder.DataAvailable += (bytes, _, _, _) =>
            {
                if (ct.IsCancellationRequested) return;
                try { buffer.Add(bytes); }
                catch (Exception ex) { Fail(ex); }
            };
            recorder.RecordingStopped += (_, e) =>
            {
                if (!ct.IsCancellationRequested)
                    Fail(e.Exception ?? new InvalidOperationException("Audio capture stopped."));
            };
            recorder.StartRecording();
            var format = recorder.WaveFormat;
            if (format.SampleRate != 48000 || format.BitsPerSample != 16 || format.Channels != 2)
                throw new InvalidOperationException("WASAPI did not supply the required 48 kHz stereo PCM format.");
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
            if (recorder is not null)
            {
                try { await recorder.DisposeAsync(); }
                catch (Exception ex) { Interlocked.CompareExchange(ref failure, ex, null); }
            }
            device?.Dispose();
            enumerator?.Dispose();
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
