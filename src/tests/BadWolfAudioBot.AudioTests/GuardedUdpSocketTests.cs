using System.Net;
using System.Net.Sockets;
using Discord.Net.Udp;

namespace BadWolfAudioBot;

internal static class GuardedUdpSocketTests
{
    public static async Task RunAsync()
    {
        using var fake = new BlockingSocket();
        using var guarded = new GuardedUdpSocket(fake);
        guarded.SetCancelToken(CancellationToken.None);
        await guarded.StartAsync();
        var pendingSend = guarded.SendAsync(new byte[8], 0, 8);
        await fake.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task stop = guarded.StopAsync();
        await guarded.SendAsync(new byte[8], 0, 8);
        Check(fake.SendCalls == 1, "late UDP send did not enter the transport");
        Check(!stop.IsCompleted && fake.StopCalls == 0, "UDP stop waits for admitted send");
        fake.ReleaseSend.TrySetResult();
        await pendingSend.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Check(fake.StopCalls == 1, "UDP stops after drain");
        await guarded.SendAsync(new byte[8], 0, 8);
        Check(fake.SendCalls == 1, "post-stop UDP send dropped");

        using var cancellation = new CancellationTokenSource();
        guarded.SetCancelToken(cancellation.Token);
        await guarded.StartAsync();
        await guarded.SendAsync(new byte[8], 0, 8);
        Check(fake.SendCalls == 2, "UDP can start a new session");
        fake.FailSend = true;
        try
        {
            await guarded.SendAsync(new byte[8], 0, 8);
            throw new Exception("Active UDP send error was swallowed.");
        }
        catch (SocketException) { }
        cancellation.Cancel();
        await guarded.SendAsync(new byte[8], 0, 8);
        Check(fake.SendCalls == 3, "cancelled UDP connection rejects new sends");
        await guarded.StopAsync();

        // Exercise the real Discord.Net UDP provider using a local receiver.
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var actual = new GuardedUdpSocket();
        actual.SetCancelToken(CancellationToken.None);
        await actual.StartAsync();
        actual.SetDestination("127.0.0.1", ((IPEndPoint)receiver.Client.LocalEndPoint!).Port);
        byte[] expected = [1, 2, 3, 4];
        await actual.SendAsync(expected, 0, expected.Length);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var packet = await receiver.ReceiveAsync(timeout.Token);
        Check(packet.Buffer.SequenceEqual(expected), "real UDP transport transmits payload");
        await actual.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await actual.SendAsync(expected, 0, expected.Length);
        Check(actual.Port == 0, "stopped real UDP transport has no active port");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }

    private sealed class BlockingSocket : IUdpSocket
    {
        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendCalls, StopCalls;
        public bool FailSend;
        public event Func<byte[], int, int, Task> ReceivedDatagram { add { } remove { } }
        public ushort Port => 12345;
        public void SetCancelToken(CancellationToken cancelToken) { }
        public void SetDestination(string ip, int port) { }
        public Task StartAsync() => Task.CompletedTask;
        public Task StopAsync() { Interlocked.Increment(ref StopCalls); return Task.CompletedTask; }
        public Task SendAsync(byte[] data, int index, int count)
        {
            Interlocked.Increment(ref SendCalls);
            if (FailSend) throw new SocketException();
            SendEntered.TrySetResult();
            return ReleaseSend.Task;
        }
        public void Dispose() { }
    }
}
