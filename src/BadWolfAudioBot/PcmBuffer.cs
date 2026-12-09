using System.Buffers.Binary;

namespace BadWolfAudioBot;

// A bounded, thread-safe, frame-aligned FIFO. Prefer recent audio over growing latency.
internal sealed class PcmBuffer
{
    public const int BlockAlign = 4;
    public const int FrameBytes = 3840; // 48 kHz * 20 ms * 4 bytes
    private readonly byte[] data;
    private readonly object gate = new();
    private int head, count;

    public PcmBuffer(int capacity)
    {
        if (capacity < BlockAlign || capacity % BlockAlign != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        data = new byte[capacity];
    }

    public int Count { get { lock (gate) return count; } }

    public void Add(ReadOnlySpan<byte> input)
    {
        if (input.Length % BlockAlign != 0)
            throw new ArgumentException("Unaligned PCM packet.", nameof(input));
        lock (gate)
        {
            if (input.Length >= data.Length)
            {
                input[^data.Length..].CopyTo(data);
                head = 0;
                count = data.Length;
                return;
            }
            int drop = Math.Max(0, count + input.Length - data.Length);
            head = (head + drop) % data.Length;
            count -= drop;
            int tail = (head + count) % data.Length;
            int first = Math.Min(input.Length, data.Length - tail);
            input[..first].CopyTo(data.AsSpan(tail));
            input[first..].CopyTo(data);
            count += input.Length;
        }
    }

    // Trim stale backlog on a network stall, then pad underruns with silence.
    public int Read(Span<byte> destination, int maxBacklog)
    {
        if (destination.Length % BlockAlign != 0 || maxBacklog < destination.Length || maxBacklog % BlockAlign != 0)
            throw new ArgumentException("Invalid PCM frame or backlog limit.");
        destination.Clear();
        lock (gate)
        {
            int drop = Math.Max(0, count - maxBacklog);
            head = (head + drop) % data.Length;
            count -= drop;
            int length = Math.Min(count, destination.Length);
            int first = Math.Min(length, data.Length - head);
            data.AsSpan(head, first).CopyTo(destination);
            data.AsSpan(0, length - first).CopyTo(destination[first..]);
            head = (head + length) % data.Length;
            count -= length;
            return length;
        }
    }

    // Each consumer owns its own copy; neither gain nor a slow local device
    // can modify the other consumer's samples or block its playback clock.
    internal static void AddCapturedPacket(PcmBuffer stream, PcmBuffer? monitor, ReadOnlySpan<byte> packet)
    {
        stream.Add(packet);
        monitor?.Add(packet);
    }

    public static double ApplyVolume(Span<byte> pcm, double volume)
    {
        double peak = 0;
        volume = Math.Clamp(volume, 0, 1);
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short sample = (short)Math.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]) * volume);
            BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], sample);
            peak = Math.Max(peak, Math.Abs((int)sample) / 32768d);
        }
        return peak;
    }
}
