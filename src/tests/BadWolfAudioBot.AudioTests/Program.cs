using System.Buffers.Binary;
using BadWolfAudioBot;

void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAIL: {name}");
    Console.WriteLine($"PASS: {name}");
}
var buffer = new PcmBuffer(16);
var output = new byte[8];
Check(buffer.Read(output, 16) == 0 && output.All(b => b == 0), "empty buffer yields silence");
buffer.Add([1, 2, 3, 4]);
Check(buffer.Read(output, 16) == 4 && output.SequenceEqual(new byte[] {1,2,3,4,0,0,0,0}), "partial read pads silence");
buffer.Add([1,2,3,4,5,6,7,8,9,10,11,12]);
Check(buffer.Read(output,16) == 8 && output.SequenceEqual(new byte[] {1,2,3,4,5,6,7,8}), "FIFO order");
buffer.Add([13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28]);
Check(buffer.Count == 16 && buffer.Read(output,16) == 8 && output.SequenceEqual(new byte[] {13,14,15,16,17,18,19,20}), "oversized packet retains newest data");
buffer.Add([29,30,31,32]);
Check(buffer.Read(output,8) == 8 && output.SequenceEqual(new byte[] {25,26,27,28,29,30,31,32}), "trim stale backlog");
buffer.Add(Enumerable.Range(1,12).Select(i => (byte)i).ToArray());
buffer.Read(output,16);
buffer.Add(Enumerable.Range(13,16).Select(i => (byte)i).Take(12).ToArray());
Check(buffer.Read(output,16) == 8 && output.SequenceEqual(new byte[] {9,10,11,12,13,14,15,16}), "circular buffer wraparound");
BinaryPrimitives.WriteInt16LittleEndian(output, short.MinValue);
BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(2), short.MaxValue);
output.AsSpan(4).Clear();
var peak = PcmBuffer.ApplyVolume(output, 0.5);
Check(BinaryPrimitives.ReadInt16LittleEndian(output) == -16384 && peak == 0.5, "half volume and peak");
Check(PcmBuffer.ApplyVolume(output, 0) == 0 && output.All(b => b == 0), "mute");

var streamBuffer = new PcmBuffer(16);
var monitorBuffer = new PcmBuffer(16);
var original = new byte[8];
BinaryPrimitives.WriteInt16LittleEndian(original, 12000);
BinaryPrimitives.WriteInt16LittleEndian(original.AsSpan(2), -12000);
PcmBuffer.AddCapturedPacket(streamBuffer, monitorBuffer, original);
var localFrame = new byte[8];
var streamFrame = new byte[8];
monitorBuffer.Read(localFrame, 16);
PcmBuffer.ApplyVolume(localFrame, 0);
streamBuffer.Read(streamFrame, 16);
PcmBuffer.ApplyVolume(streamFrame, 0.5);
Check(localFrame.All(x => x == 0) && BinaryPrimitives.ReadInt16LittleEndian(streamFrame) == 6000 &&
    BinaryPrimitives.ReadInt16LittleEndian(original) == 12000, "local mute never changes stream gain or source");
PcmBuffer.AddCapturedPacket(streamBuffer, monitorBuffer, original);
streamBuffer.Read(streamFrame, 16);
PcmBuffer.ApplyVolume(streamFrame, 0);
monitorBuffer.Read(localFrame, 16);
PcmBuffer.ApplyVolume(localFrame, 0.25);
Check(streamFrame.All(x => x == 0) && BinaryPrimitives.ReadInt16LittleEndian(localFrame) == 3000,
    "stream mute never changes local monitoring");
for (int i = 0; i < 10; i++) PcmBuffer.AddCapturedPacket(streamBuffer, monitorBuffer, original);
Check(streamBuffer.Count == 16 && monitorBuffer.Count == 16, "both branches independently bounded");
AudioQualityTests.Run();
await VoiceUdpDiagnosticsTests.RunAsync();
await GuardedUdpSocketTests.RunAsync();
await StreamRecoveryTests.RunAsync();
SettingsStoreTests.Run();

if (args.Length != 0)
{
    if (args.Length != 2)
        throw new ArgumentException("Usage: --voice-native-dir or --reject-dave-dir <Windows x64 DLL directory>");
    if (args[0] == "--voice-native-dir")
    {
        NativeVoiceDependencies.Validate(args[1]);
        Console.WriteLine("PASS: Windows x64 Opus, libsodium and ABI-compatible libdave");
    }
    else if (args[0] == "--reject-dave-dir")
    {
        bool rejected = false;
        try { NativeVoiceDependencies.Validate(args[1]); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Incompatible libdave.dll (1.3 ABI)"))
        {
            rejected = true;
        }
        Check(rejected, "incompatible libdave 1.3 ABI rejected before voice connection");
    }
    else throw new ArgumentException("Unknown test option.");
}
