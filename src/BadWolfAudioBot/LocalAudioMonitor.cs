using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BadWolfAudioBot;

// Separate output endpoint and FIFO. Never change the captured source's
// Windows mixer level, endpoint routing, or the default playback device.
internal static class LocalAudioMonitor
{
    internal static bool IsValid(AudioSource? source, AudioSource? output) =>
        source is { IsDevice: true } && output is { IsDevice: true } &&
        !string.IsNullOrWhiteSpace(source.DeviceId) && !string.IsNullOrWhiteSpace(output.DeviceId) &&
        !string.Equals(source.DeviceId, output.DeviceId, StringComparison.OrdinalIgnoreCase);

    internal static void Run(string sourceId, string outputId, PcmBuffer buffer,
        Func<double> volume, Action started, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(outputId) ||
            string.Equals(sourceId, outputId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Local output must differ from the captured output device.");
        stop.ThrowIfCancellationRequested();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(outputId);
        using var client = device.AudioClient;
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
        var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                    AudioClientStreamFlags.SrcDefaultQuality | AudioClientStreamFlags.NoPersist;
        client.Initialize(AudioClientShareMode.Shared, flags, 0, 0,
            new WaveFormat(48000, 16, 2), Guid.NewGuid());
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        var render = client.AudioRenderClient;
        int capacity = client.BufferSize;
        var samples = new byte[checked(capacity * PcmBuffer.BlockAlign)];
        // Prime with silence, then drain the independently bounded FIFO.
        _ = render.GetBuffer(capacity);
        render.ReleaseBuffer(capacity, AudioClientBufferFlags.Silent);
        stop.ThrowIfCancellationRequested();
        using var priority = new AudioThreadPriority();
        client.Start();
        try
        {
            started();
            WaitHandle[] handles = [stop.WaitHandle, ready];
            while (!stop.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, 100) == 0) break;
                int frames = capacity - client.CurrentPadding;
                if (frames <= 0) continue;
                int bytes = checked(frames * PcmBuffer.BlockAlign);
                double gain = volume();
                var span = samples.AsSpan(0, bytes);
                buffer.Read(span, Math.Max(bytes, PcmBuffer.FrameBytes * 8));
                PcmBuffer.ApplyVolume(span, gain);
                stop.ThrowIfCancellationRequested();
                nint destination = render.GetBuffer(frames);
                var packetFlags = AudioClientBufferFlags.Silent;
                try
                {
                    if (gain > 0)
                    {
                        Marshal.Copy(samples, 0, destination, bytes);
                        packetFlags = (AudioClientBufferFlags)0;
                    }
                }
                finally { render.ReleaseBuffer(frames, packetFlags); }
            }
        }
        finally { client.Stop(); }
    }
}
