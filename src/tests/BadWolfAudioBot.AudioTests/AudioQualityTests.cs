using System.Buffers.Binary;
using System.Diagnostics;

namespace BadWolfAudioBot;

internal static class AudioQualityTests
{
    internal static void Run()
    {
        CheckExactReadsAndCounters();
        CheckRecovery();
        CheckBurstyCapture();
        CheckDrift(0.0025);
        CheckDrift(-0.0025);
        CheckTiming();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }

    private static PcmBuffer NewBuffer() =>
        new(StreamBufferProfile.CapacityMs * PcmBuffer.BytesPerMillisecond);

    private static byte[] Samples(int frames, short left = 12000, short right = -8000)
    {
        var data = new byte[frames * PcmBuffer.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 4), left);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 4 + 2), right);
        }
        return data;
    }

    private static short Sample(byte[] frame, int i, int channel = 0) =>
        BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(i * 4 + channel * 2));

    private static void CheckExactReadsAndCounters()
    {
        var buffer = new PcmBuffer(16);
        buffer.Add(Enumerable.Range(1, 12).Select(i => (byte)i).ToArray());
        var bytes = new byte[12];
        Check(!buffer.TryReadExact(new byte[16], 12) && buffer.Count == 12,
            "incomplete exact read preserves captured samples");
        Check(buffer.TryReadExact(bytes, 8) &&
            bytes.SequenceEqual(Enumerable.Range(1, 12).Select(i => (byte)i)) && buffer.Count == 4,
            "exact read leaves its lookahead frame in the FIFO");
        buffer.Add(Enumerable.Range(13, 12).Select(i => (byte)i).ToArray());
        Check(buffer.TryReadExact(bytes, 8) &&
            bytes.SequenceEqual(Enumerable.Range(9, 12).Select(i => (byte)i)),
            "exact read and lookahead survive ring wrap");
        buffer.TrimTo(4);
        buffer.Add(new byte[20]);
        buffer.RecordDiscontinuity();
        buffer.SetCapturePriority(true);
        var stats = buffer.Snapshot();
        Check(stats.Count == 16 && stats.CapturedBytes == 44 && stats.DroppedBytes == 12 &&
            stats.Discontinuities == 1 && stats.CaptureMmcss,
            "capture counters include trims, oversize packets and discontinuities");
    }

    private static void CheckRecovery()
    {
        var buffer = NewBuffer();
        var reader = new StreamPcmReader(buffer, 500);
        var frame = new byte[PcmBuffer.FrameBytes];
        var packet = Samples(960);
        for (int i = 0; i < 24; i++) buffer.Add(packet);
        reader.Fill(frame);
        Check(reader.IsBuffering && frame.All(b => b == 0) && buffer.Count == 24 * packet.Length &&
            reader.Underruns == 0, "prebuffer waits for actual PCM without draining partial startup data");
        buffer.Add(packet);
        reader.Fill(frame);
        Check(!reader.IsBuffering && Sample(frame, 0) == 0 && Sample(frame, 239) == 12000 &&
            Sample(frame, 959, 1) == -8000, "first frame fades in with both stereo channels intact");
        for (int i = 0; i < 30 && !reader.IsBuffering; i++) reader.Fill(frame);
        Check(reader.IsBuffering && reader.Underruns == 1 && Sample(frame, 959) == 0,
            "underrun fades to silence and re-enters buffering");
        reader.Fill(frame);
        reader.Fill(frame);
        Check(reader.Underruns == 1 && frame.All(b => b == 0),
            "idle capture emits silence without counting every silent frame as another underrun");
        for (int i = 0; i < 25; i++) buffer.Add(packet);
        reader.Fill(frame);
        Check(!reader.IsBuffering && Sample(frame, 0) == 0 && Sample(frame, 239) == 12000,
            "capture resumes after prebuffering with a fresh fade");
        buffer.Add(Samples(48000 * 3 / 2, 20000, -16000));
        reader.Fill(frame);
        var stats = buffer.Snapshot();
        Check(stats.DroppedBytes > 0 && stats.Count <= 500 * PcmBuffer.BytesPerMillisecond &&
            Sample(frame, 0) == 12000 && Sample(frame, 239) == 20000 &&
            Sample(frame, 0, 1) == -8000 && Sample(frame, 239, 1) == -16000,
            "stale backlog is trimmed to target and blended without mixing stereo channels");
    }

    private static void CheckBurstyCapture()
    {
        var buffer = NewBuffer();
        var reader = new StreamPcmReader(buffer, 500);
        buffer.Add(Samples(480 * 50));
        byte[] frame = new byte[PcmBuffer.FrameBytes], burst = Samples(4800);
        for (int i = 0; i < 500; i++)
        {
            if (i % 5 == 0) buffer.Add(burst);
            reader.Fill(frame);
        }
        Check(reader.Underruns == 0 && buffer.Snapshot().DroppedBytes == 0 &&
            !reader.IsBuffering && buffer.Count > 200 * PcmBuffer.BytesPerMillisecond,
            "stable profile absorbs repeated 100 ms capture bursts");
    }

    private static void CheckDrift(double drift)
    {
        var buffer = NewBuffer();
        var reader = new StreamPcmReader(buffer, 500);
        byte[] packet = Samples(970);
        byte[] frame = new byte[PcmBuffer.FrameBytes];
        buffer.Add(Samples(24000));
        double fractional = 0;
        // Two minutes of simulated capture and transmission at different
        // clock rates, without sleeping or using Discord credentials.
        for (int i = 0; i < 6000; i++)
        {
            fractional += 960 * (1 + drift);
            int samples = (int)fractional;
            fractional -= samples;
            buffer.Add(packet.AsSpan(0, samples * PcmBuffer.BlockAlign));
            reader.Fill(frame);
        }
        var stats = buffer.Snapshot();
        Check(reader.Underruns == 0 && stats.DroppedBytes == 0 && !reader.IsBuffering &&
            Math.Sign(reader.CorrectionSamples) == Math.Sign(drift) &&
            stats.Count > 300 * PcmBuffer.BytesPerMillisecond &&
            stats.Count < 700 * PcmBuffer.BytesPerMillisecond &&
            Sample(frame, 500) == 12000 && Sample(frame, 500, 1) == -8000,
            "clock drift " + drift.ToString("P2") + " compensated with bounded queue and intact stereo PCM");
    }

    private static void CheckTiming()
    {
        var deadline = new AudioFrameDeadline(100, 20);
        Check(deadline.Advance(100) == (0L, 0L) && deadline.Next == 120, "first deadline");
        Check(deadline.Advance(121) == (1L, 0L) && deadline.Next == 140, "small jitter preserves cadence");
        Check(deadline.Advance(195) == (55L, 2L) && deadline.Next == 215,
            "substantial stall resets deadline rather than sending a catch-up burst");
        Check(deadline.Advance(215) == (0L, 0L) && deadline.Next == 235, "regular cadence resumes");
        using var priority = new AudioThreadPriority();
        using var cancellation = new CancellationTokenSource();
        using var waiter = new AudioFrameWaiter(cancellation.Token);
        long target = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 50;
        waiter.WaitUntil(target);
        Check(Stopwatch.GetTimestamp() >= target, "audio waiter does not return before deadline");
        cancellation.Cancel();
        bool cancelled = false;
        try { waiter.WaitUntil(Stopwatch.GetTimestamp() + Stopwatch.Frequency); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "audio waiter honors cancellation");
        var diagnostics = new StreamDiagnostics(480, 500, false, 1, 20, 2, 3, 4, 5, 6, 32, 96000,
            -100, -23, 50, 25, 1000, true, true, true);
        Check(diagnostics.ToDisplayString().Contains("UDP RTT 32 ms") &&
            diagnostics.ToLogString().Contains("underruns=1 dropped_ms=20.0 capture_discontinuities=2"),
            "diagnostic snapshot exposes counters and labels UDP latency as RTT");
    }
}
