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
        using var priority = new AudioThreadPriority();
        buffer.SetCapturePriority(priority.Enabled);
        bool firstPacket = true;
        client.Start();
        try
        {
            ready.TrySetResult();
            while (!stop.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, 20) == 0) break;
                // Some loopback sources deliver irregular events. Drain on
                // a short timeout as well instead of waiting up to 100 ms.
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
                        // WASAPI can flag the first packet of a new capture
                        // as discontinuous; it is not an interruption of an
                        // already-running stream.
                        if (!firstPacket && (packetFlags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                            buffer.RecordDiscontinuity();
                        if (bytes != 0) firstPacket = false;
                        PcmBuffer.AddCapturedPacket(buffer, monitor, packet.AsSpan(0, bytes));
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
            }
        }
        finally { client.Stop(); }
    }
}
