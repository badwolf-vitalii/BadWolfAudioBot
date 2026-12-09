using System.Diagnostics;
using System.Net.Sockets;
using Discord.Net.Udp;

namespace BadWolfAudioBot;

// Discord.Net 3.20.2's default UDP transport sets its UdpClient to null on
// shutdown, while buffered audio and keepalive sends may still be in flight.
// Gate send admission and drain admitted sends before starting/stopping/disposal.
internal sealed class GuardedUdpSocket : IUdpSocket
{
    private readonly IUdpSocket inner;
    private readonly VoiceUdpMonitor? monitor;
    private VoiceUdpDiagnostics diagnostics = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private CancellationToken parentToken;
    private TaskCompletionSource? drained;
    private int sends;
    private bool accepting, disposed;

    public GuardedUdpSocket() : this(DefaultUdpSocketProvider.Instance()) { }
    internal GuardedUdpSocket(IUdpSocket inner, VoiceUdpMonitor? monitor = null)
    {
        this.inner = inner;
        this.monitor = monitor;
        inner.ReceivedDatagram += ReceiveAsync;
    }

    public event Func<byte[], int, int, Task>? ReceivedDatagram;
    internal VoiceUdpSnapshot Snapshot() => Volatile.Read(ref diagnostics).Snapshot(Stopwatch.GetTimestamp());

    private Task ReceiveAsync(byte[] data, int index, int count)
    {
        if (Volatile.Read(ref diagnostics).Received(data.AsSpan(index, count), Stopwatch.GetTimestamp()))
            return Task.CompletedTask;
        return ReceivedDatagram?.Invoke(data, index, count) ?? Task.CompletedTask;
    }

    public ushort Port
    {
        get { lock (gate) return accepting && !disposed ? inner.Port : (ushort)0; }
    }

    public void SetCancelToken(CancellationToken cancelToken)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            parentToken = cancelToken;
            inner.SetCancelToken(cancelToken);
        }
    }

    public void SetDestination(string ip, int port)
    {
        lock (gate)
        {
            if (!disposed) inner.SetDestination(ip, port);
        }
    }

    public async Task StartAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
            await CloseAdmissionAsync().ConfigureAwait(false);
            await inner.StartAsync().ConfigureAwait(false);
            var next = new VoiceUdpDiagnostics();
            Volatile.Write(ref diagnostics, next);
            lock (gate) accepting = !parentToken.IsCancellationRequested;
            monitor?.Attach(next);
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate) { if (disposed) return; }
            await CloseAdmissionAsync().ConfigureAwait(false);
            await inner.StopAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    private Task CloseAdmissionAsync()
    {
        lock (gate)
        {
            accepting = false;
            return sends == 0 ? Task.CompletedTask : drained!.Task;
        }
    }

    public Task SendAsync(byte[] data, int index, int count)
    {
        lock (gate)
        {
            // Late packets for a stopped/cancelled connection must not touch the socket.
            // An error on an active connection is not swallowed.
            if (!accepting || disposed || parentToken.IsCancellationRequested)
                return Task.CompletedTask;
            if (sends++ == 0)
                drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return SendCoreAsync(data, index, count);
    }

    private async Task SendCoreAsync(byte[] data, int index, int count)
    {
        var tracker = Volatile.Read(ref diagnostics);
        VoiceDatagramKind kind = VoiceDatagramKind.Other;
        bool success = false;
        try
        {
            // Validate/observe within the protected send lifetime: even an
            // invalid buffer range must release the admission on failure.
            kind = tracker.SentAttempt(data.AsSpan(index, count), Stopwatch.GetTimestamp());
            await inner.SendAsync(data, index, count).ConfigureAwait(false);
            success = true;
            if (kind == VoiceDatagramKind.LegacyKeepalive && monitor is not null &&
                !parentToken.IsCancellationRequested &&
                tracker.BeginProbe(Stopwatch.GetTimestamp()) is { } probe)
            {
                try { await inner.SendAsync(probe, 0, probe.Length).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
                {
                    // A diagnostic probe is optional. Do not terminate an
                    // otherwise healthy voice session because it failed.
                    tracker.ProbeFailed(probe);
                }
            }
        }
        finally
        {
            tracker.SendCompleted(kind, count, success);
            lock (gate)
            {
                if (--sends == 0) drained!.TrySetResult();
            }
        }
    }

    public void Dispose()
    {
        lifecycle.Wait();
        try
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
            }
            CloseAdmissionAsync().GetAwaiter().GetResult();
            inner.ReceivedDatagram -= ReceiveAsync;
            inner.Dispose();
        }
        finally { lifecycle.Release(); }
    }
}
