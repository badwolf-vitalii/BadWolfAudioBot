using System.Buffers.Binary;

namespace BadWolfAudioBot;

// A bounded, thread-safe, frame-aligned FIFO. Prefer recent audio over growing latency.
internal sealed class PcmBuffer
{
    public const int BlockAlign = 4;
    public const int FrameBytes = 3840; // 48 kHz * 20 ms * 4 bytes
    public const int BytesPerMillisecond = 192;
    private readonly byte[] data;
    private readonly object gate = new();
    private int head, count;
    private long capturedBytes, droppedBytes, discontinuities;
    private bool captureMmcss;

    public PcmBuffer(int capacity)
    {
        if (capacity < BlockAlign || capacity % BlockAlign != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        data = new byte[capacity];
    }

    public int Count { get { lock (gate) return count; } }
    internal int Capacity => data.Length;

    internal readonly record struct Statistics(int Count, long CapturedBytes, long DroppedBytes,
        long Discontinuities, bool CaptureMmcss);

    internal Statistics Snapshot()
    {
        lock (gate) return new(count, capturedBytes, droppedBytes, discontinuities, captureMmcss);
    }

    internal void RecordDiscontinuity()
    {
        lock (gate) discontinuities++;
    }

    internal void SetCapturePriority(bool enabled)
    {
        lock (gate) captureMmcss = enabled;
    }

    private void Drop(int length)
    {
        head = (head + length) % data.Length;
        count -= length;
        droppedBytes += length;
    }

    // Only the stream reader trims for excess latency. Local monitoring
    // retains its existing independent FIFO/read policy.
    internal void TrimTo(int bytes)
    {
        if (bytes < 0 || bytes % BlockAlign != 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (gate) Drop(Math.Max(0, count - bytes));
    }

    // Copy an exact block, optionally including one lookahead sample frame
    // that remains in the FIFO for continuous interpolation on the next read.
    // Failed reads never consume samples.
    internal bool TryReadExact(Span<byte> destination, int consumeBytes)
    {
        if (consumeBytes <= 0 || consumeBytes > destination.Length ||
            consumeBytes % BlockAlign != 0 || destination.Length % BlockAlign != 0)
            throw new ArgumentException("Invalid PCM read.");
        lock (gate)
        {
            if (count < destination.Length) return false;
            CopyFromHead(destination);
            head = (head + consumeBytes) % data.Length;
            count -= consumeBytes;
            return true;
        }
    }

    private void CopyFromHead(Span<byte> destination)
    {
        int first = Math.Min(destination.Length, data.Length - head);
        data.AsSpan(head, first).CopyTo(destination);
        data.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
    }

    public void Add(ReadOnlySpan<byte> input)
    {
        if (input.Length % BlockAlign != 0)
            throw new ArgumentException("Unaligned PCM packet.", nameof(input));
        lock (gate)
        {
            capturedBytes += input.Length;
            if (input.Length >= data.Length)
            {
                droppedBytes += (long)count + input.Length - data.Length;
                input[^data.Length..].CopyTo(data);
                head = 0;
                count = data.Length;
                return;
            }
            int drop = Math.Max(0, count + input.Length - data.Length);
            Drop(drop);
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
            Drop(drop);
            int length = Math.Min(count, destination.Length);
            CopyFromHead(destination[..length]);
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
