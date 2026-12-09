using System.Buffers.Binary;

namespace BadWolfAudioBot;

// Music streaming tolerates modest extra latency. Keep the queue bounded,
// start/restart on an actual amount of PCM rather than a fixed sleep, and
// correct small differences between the WASAPI and sender clocks gradually.
internal static class StreamBufferProfile
{
    internal const int DefaultMs = 500;
    internal const int CapacityMs = 2000;
    internal static int Normalize(int ms) => ms is 100 or 250 or 500 or 1000 ? ms : DefaultMs;
}

internal sealed class StreamPcmReader
{
    internal const int SamplesPerFrame = PcmBuffer.FrameBytes / PcmBuffer.BlockAlign;
    private const int FadeSamples = 240; // 5 ms
    private const int MaxCorrection = 5; // approximately +/-0.52%
    private readonly PcmBuffer buffer;
    private readonly int targetBytes, highWaterBytes;
    private readonly byte[] scratch = new byte[(SamplesPerFrame + MaxCorrection + 1) * PcmBuffer.BlockAlign];
    private double filteredBytes, fractionalCorrection;
    private long observedDrops;
    private short lastLeft, lastRight;
    private bool buffering = true;

    internal bool IsBuffering => buffering;
    internal int TargetMs { get; }
    internal long Underruns { get; private set; }
    internal long BufferingFrames { get; private set; }
    internal long CorrectionSamples { get; private set; }
    internal int CorrectionPpm { get; private set; }

    internal StreamPcmReader(PcmBuffer buffer, int targetMs)
    {
        this.buffer = buffer;
        TargetMs = StreamBufferProfile.Normalize(targetMs);
        targetBytes = TargetMs * PcmBuffer.BytesPerMillisecond;
        highWaterBytes = targetBytes + 250 * PcmBuffer.BytesPerMillisecond;
        if (buffer.Capacity < highWaterBytes)
            throw new ArgumentException("Stream PCM buffer must accommodate the target and recovery headroom.", nameof(buffer));
    }

    // Called by exactly one sender. Always returns a complete 20 ms stereo
    // frame, even when WASAPI supplies no packets during a playback pause.
    internal void Fill(Span<byte> frame)
    {
        if (frame.Length != PcmBuffer.FrameBytes) throw new ArgumentException("Expected one 20 ms PCM frame.");
        var state = buffer.Snapshot();
        bool discontinuous = state.DroppedBytes != observedDrops;
        if (state.Count > highWaterBytes)
        {
            buffer.TrimTo(targetBytes);
            state = buffer.Snapshot();
            discontinuous = true;
        }
        observedDrops = state.DroppedBytes;
        bool fadeIn = false;
        if (buffering)
        {
            if (state.Count < targetBytes)
            {
                frame.Clear();
                BufferingFrames++;
                CorrectionPpm = 0;
                return;
            }
            buffering = false;
            filteredBytes = targetBytes;
            fractionalCorrection = 0;
            fadeIn = true;
        }
        if (discontinuous)
        {
            filteredBytes = state.Count;
            fractionalCorrection = 0;
        }

        // Smooth short capture packet bursts before applying a small rate
        // correction. A 10 ms deadband avoids constantly resampling music
        // when there is no meaningful clock mismatch.
        filteredBytes += (state.Count - filteredBytes) * 0.02;
        double errorSamples = (filteredBytes - targetBytes) / PcmBuffer.BlockAlign;
        double excess = Math.CopySign(Math.Max(0, Math.Abs(errorSamples) - 480), errorSamples);
        double correction = Math.Clamp(excess / 1000.0, -MaxCorrection, MaxCorrection);
        CorrectionPpm = (int)Math.Round(correction / SamplesPerFrame * 1_000_000);
        fractionalCorrection += correction;
        int adjustment = (int)fractionalCorrection;
        fractionalCorrection -= adjustment;
        int inputSamples = SamplesPerFrame + adjustment;
        int inputBytes = inputSamples * PcmBuffer.BlockAlign;
        bool read = false;
        if (adjustment != 0 &&
            buffer.TryReadExact(scratch.AsSpan(0, inputBytes + PcmBuffer.BlockAlign), inputBytes))
        {
            Resample(scratch, frame, inputSamples);
            CorrectionSamples += adjustment;
            read = true;
        }
        if (!read) read = buffer.TryReadExact(frame, frame.Length);

        if (!read)
        {
            // Retain every remaining complete sample, then fade out rather
            // than concatenating an arbitrary hard zero in the middle of
            // a waveform. Rebuffer once, not once per silent output packet.
            int bytes = buffer.Read(frame, buffer.Capacity);
            if (bytes < frame.Length)
            {
                Underruns++;
                buffering = true;
                BufferingFrames++;
                CorrectionPpm = 0;
                fractionalCorrection = 0;
                if (bytes == 0) FadeFromLastToSilence(frame);
                else FadeOut(frame, bytes / PcmBuffer.BlockAlign);
                lastLeft = lastRight = 0;
                return;
            }
        }

        if (fadeIn || discontinuous)
            BlendStart(frame, fadeIn ? (short)0 : lastLeft, fadeIn ? (short)0 : lastRight);
        lastLeft = Sample(frame, SamplesPerFrame - 1, 0);
        lastRight = Sample(frame, SamplesPerFrame - 1, 1);
    }

    private static short Sample(ReadOnlySpan<byte> data, int index, int channel) =>
        BinaryPrimitives.ReadInt16LittleEndian(data.Slice(index * PcmBuffer.BlockAlign + channel * 2, 2));

    private static void Put(Span<byte> data, int index, int channel, double value) =>
        BinaryPrimitives.WriteInt16LittleEndian(data.Slice(index * PcmBuffer.BlockAlign + channel * 2, 2),
            (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue));

    // The integer input length and retained lookahead keep the phase
    // continuous across packet boundaries. At normal rate no interpolation
    // is performed. This is a bounded, lightweight drift correction, not
    // a general-purpose sample-rate converter.
    private static void Resample(ReadOnlySpan<byte> input, Span<byte> output, int inputSamples)
    {
        double ratio = (double)inputSamples / SamplesPerFrame;
        for (int i = 0; i < SamplesPerFrame; i++)
        {
            double position = i * ratio;
            int index = (int)position;
            double f = position - index;
            for (int ch = 0; ch < 2; ch++)
                Put(output, i, ch, Sample(input, index, ch) * (1 - f) + Sample(input, index + 1, ch) * f);
        }
    }

    private static void BlendStart(Span<byte> output, short left, short right)
    {
        for (int i = 0; i < FadeSamples; i++)
        {
            double f = (double)i / (FadeSamples - 1);
            Put(output, i, 0, left * (1 - f) + Sample(output, i, 0) * f);
            Put(output, i, 1, right * (1 - f) + Sample(output, i, 1) * f);
        }
    }

    private static void FadeOut(Span<byte> output, int samples)
    {
        int fade = Math.Min(FadeSamples, samples);
        for (int i = 0; i < fade; i++)
        {
            double gain = fade <= 1 ? 0 : 1 - (double)i / (fade - 1);
            int index = samples - fade + i;
            Put(output, index, 0, Sample(output, index, 0) * gain);
            Put(output, index, 1, Sample(output, index, 1) * gain);
        }
    }

    private void FadeFromLastToSilence(Span<byte> output)
    {
        output.Clear();
        for (int i = 0; i < FadeSamples; i++)
        {
            double gain = 1 - (double)i / (FadeSamples - 1);
            Put(output, i, 0, lastLeft * gain);
            Put(output, i, 1, lastRight * gain);
        }
    }
}
