using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BadWolfAudioBot;

// Own the WASAPI objects and capture loop on a single background MTA thread.
internal static class WasapiCaptureSession
{
    public static void Run(AudioSource source, PcmBuffer buffer, TaskCompletionSource ready, CancellationToken stop, PcmBuffer? monitor = null)
    {
        stop.ThrowIfCancellationRequested();
        using var enumerator = source.IsDevice ? new MMDeviceEnumerator() : null;
        using var device = source.IsDevice ? enumerator!.GetDevice(source.DeviceId!) : null;
        if (!source.IsSameWindow())
            throw new InvalidOperationException("Selected window or audio process has closed.");
        using var client = source.IsDevice
            ? device!.AudioClient
            : ProcessLoopbackActivation.Activate((uint)source.TargetProcessId);
        stop.ThrowIfCancellationRequested();
        if (!source.IsSameWindow())
            throw new InvalidOperationException("Selected window or audio process has closed.");

        using var audioReady = new EventWaitHandle(false, EventResetMode.AutoReset);
        var flags = AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback |
                    AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        client.Initialize(AudioClientShareMode.Shared, flags, 0, 0,
            new WaveFormat(48000, 16, 2), Guid.Empty);
        client.SetEventHandle(audioReady.SafeWaitHandle.DangerousGetHandle());
        var capture = client.AudioCaptureClient; // Owned and disposed by AudioClient.
        byte[] packet = new byte[checked(client.BufferSize * PcmBuffer.BlockAlign)];
        WaitHandle[] handles = [stop.WaitHandle, audioReady];
        stop.ThrowIfCancellationRequested();
        client.Start();
        try
        {
            ready.TrySetResult();
            while (!stop.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, 100) == 0) break;
                // Poll on timeout too, so no-event endpoint failures are not hidden.
                while (!stop.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                {
                    nint data = capture.GetBuffer(out int frames, out var packetFlags);
                    try
                    {
                        int bytes = checked(frames * PcmBuffer.BlockAlign);
                        if (packet.Length < bytes) packet = new byte[bytes];
                        if ((packetFlags & AudioClientBufferFlags.Silent) != 0)
                            Array.Clear(packet, 0, bytes);
                        else if (bytes != 0)
                            Marshal.Copy(data, packet, 0, bytes);
                        PcmBuffer.AddCapturedPacket(buffer, monitor, packet.AsSpan(0, bytes));
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
            }
        }
        finally { client.Stop(); }
    }
}
