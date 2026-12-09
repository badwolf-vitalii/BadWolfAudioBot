using System.Buffers.Binary;
using System.Diagnostics;
using Discord.Net.Udp;

namespace BadWolfAudioBot;

// These are socket-side observations, not measurements of listener audio.
// Only clear transport headers are inspected. No audio, keys, addresses
// or raw datagrams are retained or logged. The last RTP SSRC is used only
// in memory to distinguish sequence spaces; it is never included in logs.
internal enum VoiceDatagramKind
{
    Discovery, LegacyKeepalive, ProbeRequest, ProbeResponse, RtpAudio,
    RtcpSenderReport, RtcpReceiverReport, RtcpOther, Other
}

internal sealed record VoiceUdpSnapshot(
    long AudioAttempts, long AudioSent, long AudioSendErrors, long AudioBytes,
    long SequenceGaps, long TimestampDiscontinuities,
    double SendJitterMs, double MaxSendGapMs, long GapsOver30Ms, long GapsUnder10Ms,
    long IncomingAudio, long RtcpSenderReports, long RtcpReceiverReports, long RtcpOther,
    long OtherDatagrams, string OtherSizes,
    long LegacySent, long LegacyReplies, long LegacyExpired,
    long ProbesSent, long ProbeReplies, long ProbeTimeouts, long ProbeSendErrors,
    double? RttMs, double? MaxRttMs, double? RttVariationMs, double? RttAgeMs, string RttSource)
{
    internal string RttLabel => RttMs is double rtt && RttAgeMs <= 15000
        ? $"{rtt:0.0} ms ({RttSource})" : "n/a";

    internal string ToDisplayString() =>
        $"UDP audio {AudioSent}/{AudioAttempts} · send errors {AudioSendErrors} · seq gaps {SequenceGaps} · RTP timestamp gaps {TimestampDiscontinuities}\n" +
        $"Local send jitter {SendJitterMs:0.00} ms · max gap {MaxSendGapMs:0.0} ms · gaps >30 ms {GapsOver30Ms} / <10 ms {GapsUnder10Ms}\n" +
        $"UDP probe replies {ProbeReplies}/{ProbesSent} · timeouts {ProbeTimeouts} · RTCP-like {RtcpSenderReports + RtcpReceiverReports + RtcpOther} · other UDP {OtherDatagrams}";

    private static string Number(double? value) => value.HasValue
        ? value.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "n/a";

    internal string ToLogString() => FormattableString.Invariant(
        $"udp_audio_attempts={AudioAttempts} udp_audio_sent={AudioSent} udp_audio_errors={AudioSendErrors} udp_audio_bytes={AudioBytes} rtp_seq_gaps={SequenceGaps} rtp_timestamp_gaps={TimestampDiscontinuities} local_send_jitter_ms={SendJitterMs:0.00} max_send_gap_ms={MaxSendGapMs:0.00} gaps_over_30ms={GapsOver30Ms} gaps_under_10ms={GapsUnder10Ms} rx_audio={IncomingAudio} rtcp_like_sr={RtcpSenderReports} rtcp_like_rr={RtcpReceiverReports} rtcp_like_other={RtcpOther} other_datagrams={OtherDatagrams} other_sizes={OtherSizes} legacy_sent={LegacySent} legacy_replies={LegacyReplies} legacy_expired={LegacyExpired} probe_sent={ProbesSent} probe_replies={ProbeReplies} probe_timeouts={ProbeTimeouts} probe_send_errors={ProbeSendErrors} measured_udp_rtt_ms={Number(RttMs)} max_udp_rtt_ms={Number(MaxRttMs)} udp_rtt_variation_ms={Number(RttVariationMs)} udp_rtt_age_ms={Number(RttAgeMs)} udp_rtt_source={RttSource}");
}

// One holder per Discord client; each UDP socket start publishes a fresh
// tracker, so late callbacks from a previous socket cannot pollute the new
// connection's counters. A new streaming session clears the previous view.
internal sealed class VoiceUdpMonitor
{
    private VoiceUdpDiagnostics? current;
    internal void Reset() => Volatile.Write(ref current, null);
    internal void Attach(VoiceUdpDiagnostics tracker) => Volatile.Write(ref current, tracker);
    internal VoiceUdpSnapshot? Snapshot() => Volatile.Read(ref current)?.Snapshot(Stopwatch.GetTimestamp());
    internal IUdpSocket CreateSocket() => new GuardedUdpSocket(DefaultUdpSocketProvider.Instance(), this);
}

internal sealed class VoiceUdpDiagnostics
{
    // Discord's modern ping format is documented by community protocol
    // references and observed in RTC protocol research. Probe it best-effort;
    // never replace the library's existing keepalive or assume a reply.
    internal const uint PingMagic = 0x1337CAFE;
    internal const uint PongMagic = 0x1337F00D;
    private static readonly long ProbeInterval = 5 * Stopwatch.Frequency;
    private readonly object gate = new();
    private readonly Dictionary<ulong, long> legacy = new();
    private readonly Dictionary<int, long> otherSizes = new();
    private long audioAttempts, audioSent, audioErrors, audioBytes, sequenceGaps, timestampGaps;
    private bool hasRtp;
    private ushort lastSeq;
    private uint lastTimestamp, lastSsrc;
    private long lastSend;
    private double sendJitter, maxGap;
    private long longGaps, shortGaps, incomingAudio, sr, rr, rtcpOther, other;
    private long legacySent, legacyReplies, legacyExpired, probesSent, probeReplies, probeTimeouts, probeErrors;
    private uint nextProbe;
    private uint? pendingProbe;
    private long pendingSince, lastProbe;
    private double? lastRtt, maxRtt, rttVariation;
    private long lastRttAt;
    private string rttSource = "unavailable";

    internal static VoiceDatagramKind Classify(ReadOnlySpan<byte> packet)
    {
        if (packet.Length == 74 &&
            BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) == 70 &&
            BinaryPrimitives.ReadUInt16BigEndian(packet) is 1 or 2)
            return VoiceDatagramKind.Discovery;
        if (packet.Length == 8)
        {
            uint magic = BinaryPrimitives.ReadUInt32BigEndian(packet);
            return magic switch
            {
                PingMagic => VoiceDatagramKind.ProbeRequest,
                PongMagic => VoiceDatagramKind.ProbeResponse,
                _ => VoiceDatagramKind.LegacyKeepalive
            };
        }

        if (packet.Length >= 4 && (packet[0] >> 6) == 2)
        {
            // RTCP and RTP are multiplexed. For encrypted RTCP, the clear
            // common header is enough to recognize its type; report bodies
            // may be encrypted and must NOT be interpreted as loss/jitter.
            // Permit trailing authenticated data/nonce, but reject obviously
            // impossible declared lengths. This remains a header heuristic.
            int bytes = (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) + 1) * 4;
            if (packet[1] is >= 200 and <= 207 && bytes >= 8 && bytes <= packet.Length)
                return packet[1] switch
                {
                    200 => VoiceDatagramKind.RtcpSenderReport,
                    201 => VoiceDatagramKind.RtcpReceiverReport,
                    _ => VoiceDatagramKind.RtcpOther
                };
            if (packet.Length >= 12 && (packet[1] & 0x7f) == 120)
                return VoiceDatagramKind.RtpAudio;
        }
        return VoiceDatagramKind.Other;
    }

    private static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);

    internal VoiceDatagramKind SentAttempt(ReadOnlySpan<byte> packet, long now)
    {
        var kind = Classify(packet);
        lock (gate)
        {
            if (kind == VoiceDatagramKind.RtpAudio)
            {
                audioAttempts++;
                ushort seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
                uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
                uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
                if (hasRtp && lastSsrc == ssrc)
                {
                    double gap = Ms(now - lastSend);
                    maxGap = Math.Max(maxGap, gap);
                    sendJitter += (Math.Abs(gap - 20) - sendJitter) / 16;
                    if (gap > 30) longGaps++;
                    if (gap < 10) shortGaps++;
                    ushort delta = unchecked((ushort)(seq - lastSeq));
                    if (delta != 1) sequenceGaps++;
                    if (unchecked(timestamp - lastTimestamp) != 960u * delta || delta == 0)
                        timestampGaps++;
                }
                hasRtp = true;
                lastSeq = seq;
                lastTimestamp = timestamp;
                lastSsrc = ssrc;
                lastSend = now;
            }
            else if (kind == VoiceDatagramKind.LegacyKeepalive)
            {
                Expire(now);
                legacySent++;
                // The pinned library sends an incrementing little-endian
                // ulong. Match the exact echo ourselves instead of relying
                // on its reverse-shift decoder or integer clock resolution.
                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(packet);
                if (legacy.Count >= 8)
                {
                    legacy.Remove(legacy.MinBy(x => x.Value).Key);
                    legacyExpired++;
                }
                legacy[id] = now;
            }
        }
        return kind;
    }

    internal void SendCompleted(VoiceDatagramKind kind, int bytes, bool success)
    {
        if (kind != VoiceDatagramKind.RtpAudio) return;
        lock (gate)
        {
            if (success) { audioSent++; audioBytes += bytes; }
            else audioErrors++;
        }
    }

    // Piggyback on the existing keepalive schedule. Only probe once media
    // has begun and at most every five seconds; never probe on the sender's
    // audio path. Leave legacy keepalives intact for compatibility.
    internal byte[]? BeginProbe(long now)
    {
        lock (gate)
        {
            Expire(now);
            if (!hasRtp || pendingProbe.HasValue ||
                (probesSent != 0 && now - lastProbe < ProbeInterval) ||
                (rttSource == "legacy" && now - lastRttAt < 2 * ProbeInterval))
                return null;
            uint id = ++nextProbe;
            pendingProbe = id;
            pendingSince = lastProbe = now;
            probesSent++;
            byte[] packet = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(packet, PingMagic);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), id);
            return packet;
        }
    }

    internal void ProbeFailed(ReadOnlySpan<byte> packet)
    {
        lock (gate)
        {
            if (packet.Length == 8 && pendingProbe == BinaryPrimitives.ReadUInt32BigEndian(packet[4..]))
            {
                pendingProbe = null;
                probeErrors++;
            }
        }
    }

    // Return true only for the exact response to our own outstanding
    // diagnostic ping. All other datagrams retain the existing upstream
    // delivery path, including RTCP-like packets and unmatched responses.
    internal bool Received(ReadOnlySpan<byte> packet, long now)
    {
        var kind = Classify(packet);
        lock (gate)
        {
            Expire(now);
            switch (kind)
            {
                case VoiceDatagramKind.ProbeResponse:
                    if (pendingProbe.HasValue && pendingProbe.Value == BinaryPrimitives.ReadUInt32BigEndian(packet[4..]))
                    {
                        probeReplies++;
                        RecordRtt(now, pendingSince, "probe");
                        pendingProbe = null;
                        return true;
                    }
                    CountOther(packet.Length);
                    break;
                case VoiceDatagramKind.LegacyKeepalive:
                    if (legacy.Remove(BinaryPrimitives.ReadUInt64LittleEndian(packet), out long sent))
                    {
                        legacyReplies++;
                        RecordRtt(now, sent, "legacy");
                    }
                    else CountOther(packet.Length);
                    break;
                case VoiceDatagramKind.Discovery: break;
                case VoiceDatagramKind.RtpAudio: incomingAudio++; break;
                case VoiceDatagramKind.RtcpSenderReport: sr++; break;
                case VoiceDatagramKind.RtcpReceiverReport: rr++; break;
                case VoiceDatagramKind.RtcpOther: rtcpOther++; break;
                default: CountOther(packet.Length); break;
            }
        }
        return false;
    }

    private void CountOther(int length)
    {
        other++;
        // Bounded histogram of lengths only; no payload logging.
        if (otherSizes.TryGetValue(length, out long count)) otherSizes[length] = count + 1;
        else if (otherSizes.Count < 8) otherSizes[length] = 1;
    }

    private void RecordRtt(long now, long sent, string source)
    {
        double rtt = Ms(now - sent);
        if (rttSource == source && lastRtt.HasValue)
            rttVariation = (rttVariation ?? 0) + (Math.Abs(rtt - lastRtt.Value) - (rttVariation ?? 0)) / 16;
        else rttVariation = null;
        lastRtt = rtt;
        maxRtt = Math.Max(maxRtt ?? 0, rtt);
        lastRttAt = now;
        rttSource = source;
    }

    private void Expire(long now)
    {
        if (pendingProbe.HasValue && now - pendingSince >= ProbeInterval)
        {
            pendingProbe = null;
            probeTimeouts++;
        }
        // Only run on keepalives, receive events and periodic snapshots;
        // the media send path allocates nothing here.
        while (legacy.Count != 0)
        {
            var oldest = legacy.MinBy(x => x.Value);
            if (now - oldest.Value < ProbeInterval) break;
            legacy.Remove(oldest.Key);
            legacyExpired++;
        }
    }

    internal VoiceUdpSnapshot Snapshot(long now)
    {
        lock (gate)
        {
            Expire(now);
            string sizes = otherSizes.Count == 0 ? "-" :
                string.Join(",", otherSizes.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"));
            return new(audioAttempts, audioSent, audioErrors, audioBytes,
                sequenceGaps, timestampGaps, sendJitter, maxGap, longGaps, shortGaps,
                incomingAudio, sr, rr, rtcpOther, other, sizes,
                legacySent, legacyReplies, legacyExpired,
                probesSent, probeReplies, probeTimeouts, probeErrors,
                lastRtt, maxRtt, rttVariation, lastRtt.HasValue ? Ms(now - lastRttAt) : null, rttSource);
        }
    }
}

// Limit high-volume bare upstream debug messages, not exceptions or
// warnings. The first occurrence and periodic cumulative counts remain;
// socket diagnostics independently classify the actual incoming datagrams.
internal sealed class MalformedFrameLogLimiter
{
    private long count;
    internal long Count => Interlocked.Read(ref count);

    internal string? Summarize(string source, string message, bool debug, bool hasException)
    {
        if (!debug || hasException || !source.StartsWith("Audio #", StringComparison.Ordinal) ||
            message != "Malformed Frame") return message;
        long seen = Interlocked.Increment(ref count);
        return seen == 1 || seen % 100 == 0
            ? $"Malformed Frame (bare incoming-frame debug messages: {seen}; repeated messages aggregated)"
            : null;
    }
}
