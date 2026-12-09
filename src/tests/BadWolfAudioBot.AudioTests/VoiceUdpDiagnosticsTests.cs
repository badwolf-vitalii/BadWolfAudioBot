using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using Discord.Net.Udp;

namespace BadWolfAudioBot;

internal static class VoiceUdpDiagnosticsTests
{
    internal static async Task RunAsync()
    {
        var tracker = new VoiceUdpDiagnostics();
        long t = Stopwatch.Frequency;
        long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);
        void Send(ushort seq, uint timestamp, double offset, bool success = true)
        {
            var data = Audio(seq, timestamp);
            Check(tracker.SentAttempt(data, t + Ms(offset)) == VoiceDatagramKind.RtpAudio, "outgoing RTP classified");
            tracker.SendCompleted(VoiceDatagramKind.RtpAudio, data.Length, success);
        }
        Check(tracker.Snapshot(t).RttLabel == "n/a", "unmeasured RTT is unavailable, not zero");
        Check(tracker.BeginProbe(t) is null, "probe never starts before media");
        Send(65535, uint.MaxValue - 959, 0);
        Send(0, 0, 20);
        Send(1, 960, 60);
        Send(2, 1920, 65, false);
        Send(4, 2880, 85);
        var snapshot = tracker.Snapshot(t + Ms(90));
        Check(snapshot.AudioAttempts == 5 && snapshot.AudioSent == 4 && snapshot.AudioSendErrors == 1 &&
            snapshot.SequenceGaps == 1 && snapshot.TimestampDiscontinuities == 1 &&
            snapshot.GapsOver30Ms == 1 && snapshot.GapsUnder10Ms == 1 &&
            snapshot.MaxSendGapMs > 39 && snapshot.SendJitterMs > 0, "RTP sequence/timestamp wrap, send errors and gaps");
        Check(!tracker.Received(Audio(1, 0), t + Ms(90)), "incoming audio is passed through");
        byte[] report = new byte[52];
        report[0] = 0x81; report[1] = 201; report[3] = 7; // 32-byte RR + encrypted suffix
        Check(!tracker.Received(report, t + Ms(90)), "RTCP-like receiver report is passed through");
        report[1] = 200;
        Check(!tracker.Received(report, t + Ms(90)), "RTCP-like sender report is passed through");
        report[3] = 255;
        Check(!tracker.Received(report, t + Ms(90)), "impossible report length stays unknown");
        byte[] keepalive = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(keepalive, 0x0000000012345678);
        tracker.SentAttempt(keepalive, t + Ms(100));
        Check(!tracker.Received(keepalive, t + Ms(112)), "legacy echo stays on upstream path");
        snapshot = tracker.Snapshot(t + Ms(112));
        Check(snapshot.LegacyReplies == 1 && snapshot.RttSource == "legacy" &&
            snapshot.RttMs is > 11 and < 13 && snapshot.RtcpReceiverReports == 1 &&
            snapshot.RtcpSenderReports == 1 && snapshot.IncomingAudio == 1 &&
            snapshot.OtherDatagrams == 1, "matched legacy echo and transport classifications");
        Check(tracker.BeginProbe(t + Ms(200)) is null, "recent legacy RTT avoids extra traffic");
        var probe = tracker.BeginProbe(t + Ms(11000))!;
        Check(probe.Length == 8 && BinaryPrimitives.ReadUInt32BigEndian(probe) == VoiceUdpDiagnostics.PingMagic,
            "diagnostic probe starts when legacy RTT is stale");
        var pong = (byte[])probe.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(pong, VoiceUdpDiagnostics.PongMagic);
        var wrong = (byte[])pong.Clone();
        wrong[7] ^= 1;
        Check(!tracker.Received(wrong, t + Ms(11002)), "unmatched pong stays on upstream path");
        Check(tracker.Received(pong, t + Ms(11020)), "matched diagnostic pong intercepted");
        Check(!tracker.Received(pong, t + Ms(11021)), "duplicate pong is not matched");
        Check(tracker.BeginProbe(t + Ms(12000)) is null, "probe rate limited");
        var next = tracker.BeginProbe(t + Ms(16000))!;
        Check(next.Length == 8, "next diagnostic probe allowed");
        snapshot = tracker.Snapshot(t + Ms(21001));
        Check(snapshot.ProbesSent == 2 && snapshot.ProbeReplies == 1 && snapshot.ProbeTimeouts == 1 &&
            snapshot.RttSource == "probe" && snapshot.RttMs is > 19 and < 21,
            "probe timeout is distinct from media loss");
        Check(tracker.Snapshot(t + Ms(27000)).RttLabel == "n/a", "stale measurement is unavailable");
        var fail = tracker.BeginProbe(t + Ms(27000))!;
        tracker.ProbeFailed(fail);
        Check(tracker.Snapshot(t + Ms(27001)).ProbeSendErrors == 1, "optional probe send failures counted");
        var limiter = new MalformedFrameLogLimiter();
        Check(limiter.Summarize("Audio #1", "Malformed Frame", true, false) is not null &&
            limiter.Summarize("Audio #1", "Malformed Frame", true, false) is null &&
            limiter.Summarize("Audio #1", "Malformed Frame", true, true) == "Malformed Frame" &&
            limiter.Summarize("Audio #1", "Malformed Frame", false, false) == "Malformed Frame",
            "bare debug messages aggregate without suppressing exceptions or warnings");
        for (int i = 3; i < 100; i++) limiter.Summarize("Audio #1", "Malformed Frame", true, false);
        Check(limiter.Summarize("Audio #1", "Malformed Frame", true, false)?.Contains("100") == true,
            "periodic cumulative debug summary");

        await CheckSocketAsync();
    }

    private static byte[] Audio(ushort seq, uint timestamp)
    {
        byte[] data = new byte[48];
        data[0] = 0x80; data[1] = 120;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 42);
        return data;
    }

    private static async Task CheckSocketAsync()
    {
        var monitor = new VoiceUdpMonitor();
        using var fake = new EchoSocket();
        using var guarded = new GuardedUdpSocket(fake, monitor);
        int forwarded = 0;
        guarded.ReceivedDatagram += (_, _, _) => { forwarded++; return Task.CompletedTask; };
        guarded.SetCancelToken(CancellationToken.None);
        await guarded.StartAsync();
        byte[] audio = Audio(0, 0);
        await guarded.SendAsync(audio, 0, audio.Length);
        byte[] legacy = new byte[8];
        await guarded.SendAsync(legacy, 0, legacy.Length);
        Check(fake.Sent.Count == 3 && fake.Sent[0].SequenceEqual(audio) && fake.Sent[1].SequenceEqual(legacy) &&
            monitor.Snapshot() is { AudioSent: 1, LegacySent: 1, ProbesSent: 1, ProbeReplies: 1 } &&
            forwarded == 0, "probe piggybacks on legacy send and only its exact reply is consumed");
        await fake.ReceiveAsync([1, 2, 3]);
        await fake.ReceiveAsync(legacy);
        Check(forwarded == 2 && monitor.Snapshot() is { OtherDatagrams: 1, LegacyReplies: 1 },
            "unknown and legacy datagrams still reach library");
        await guarded.StopAsync();
        await guarded.StartAsync();
        Check(monitor.Snapshot() is { AudioSent: 0, ProbesSent: 0 }, "socket restart resets counters");
        await guarded.SendAsync(audio, 0, audio.Length);
        fake.FailProbe = true;
        await guarded.SendAsync(legacy, 0, legacy.Length);
        Check(monitor.Snapshot() is { AudioSent: 1, ProbeSendErrors: 1 }, "probe failure does not break live audio");
        await guarded.StopAsync();
        await guarded.SendAsync(audio, 0, audio.Length);
        Check(monitor.Snapshot() is { AudioSent: 1 }, "post-stop media send remains rejected");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }

    private sealed class EchoSocket : IUdpSocket
    {
        public List<byte[]> Sent { get; } = new();
        public bool FailProbe;
        public event Func<byte[], int, int, Task>? ReceivedDatagram;
        public ushort Port => 12345;
        public void SetCancelToken(CancellationToken cancelToken) { }
        public void SetDestination(string ip, int port) { }
        public Task StartAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task ReceiveAsync(byte[] data) =>
            ReceivedDatagram?.Invoke(data, 0, data.Length) ?? Task.CompletedTask;
        public Task SendAsync(byte[] data, int index, int count)
        {
            var packet = data.AsSpan(index, count).ToArray();
            Sent.Add(packet);
            if (VoiceUdpDiagnostics.Classify(packet) != VoiceDatagramKind.ProbeRequest)
                return Task.CompletedTask;
            if (FailProbe) throw new SocketException();
            var pong = (byte[])packet.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(pong, VoiceUdpDiagnostics.PongMagic);
            return ReceiveAsync(pong);
        }
        public void Dispose() { }
    }
}
