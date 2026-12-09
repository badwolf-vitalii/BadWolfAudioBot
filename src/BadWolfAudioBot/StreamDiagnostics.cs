namespace BadWolfAudioBot;

internal sealed record StreamDiagnostics(double BufferMs, int TargetMs, bool Buffering,
    long Underruns, double DroppedMs, long CaptureDiscontinuities,
    long LateFrames, long MissedPeriods, double MaxLateMs, double MaxSendMs,
    int UdpLatencyMs, int Bitrate, int CorrectionPpm, long CorrectionSamples,
    long FramesSent, long BufferingFrames, double CapturedMs,
    bool CaptureMmcss, bool SenderMmcss, bool HighResolutionTimer)
{
    internal int? VoiceWebSocketRttMs { get; init; }
    internal VoiceUdpSnapshot? Network { get; init; }
    private string UdpRttLabel => Network?.RttLabel ?? (UdpLatencyMs > 0 ? $"{UdpLatencyMs} ms (library)" : "n/a");

    internal string ToDisplayString() =>
        $"{(Buffering ? "Buffering / waiting for audio" : "Sending audio")} · Buffer {BufferMs:0}/{TargetMs} ms · Opus {Bitrate / 1000} kbps · UDP RTT {UdpRttLabel}\n" +
        $"Underruns {Underruns} · Dropped {DroppedMs:0} ms · Capture discontinuities {CaptureDiscontinuities}\n" +
        $"Late frames {LateFrames} (missed periods {MissedPeriods}) · Max late {MaxLateMs:0.0} ms · Max send {MaxSendMs:0.0} ms\n" +
        $"Clock correction {CorrectionPpm:+0;-0;0} ppm · MMCSS capture/sender {(CaptureMmcss ? "on" : "off")}/{(SenderMmcss ? "on" : "off")} · Timer {(HighResolutionTimer ? "high-res" : "fallback")}" +
        $"\nVoice WebSocket RTT {(VoiceWebSocketRttMs is int ws ? $"{ws} ms (library estimate)" : "n/a")}" +
        (Network is { } network ? "\n" + network.ToDisplayString() : "");

    internal string ToLogString() => FormattableString.Invariant(
        $"buffer_ms={BufferMs:0.0}/{TargetMs} buffering={Buffering} captured_ms={CapturedMs:0.0} frames_sent={FramesSent} buffering_frames={BufferingFrames} underruns={Underruns} dropped_ms={DroppedMs:0.0} capture_discontinuities={CaptureDiscontinuities} late_frames={LateFrames} missed_periods={MissedPeriods} max_late_ms={MaxLateMs:0.00} max_send_ms={MaxSendMs:0.00} library_udp_rtt_ms={UdpLatencyMs} voice_ws_rtt_ms={VoiceWebSocketRttMs} bitrate={Bitrate} correction_ppm={CorrectionPpm} corrected_sample_frames={CorrectionSamples} mmcss_capture={CaptureMmcss} mmcss_sender={SenderMmcss} high_res_timer={HighResolutionTimer}") + (Network is { } network ? " " + network.ToLogString() : "");
}
