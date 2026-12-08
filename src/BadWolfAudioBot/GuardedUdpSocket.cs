using Discord.Net.Udp;

namespace BadWolfAudioBot;

// Discord.Net 3.20.2's default UDP transport sets its UdpClient to null on
// shutdown, while buffered audio and keepalive sends may still be in flight.
// Gate send admission and drain admitted sends before starting/stopping/disposal.
internal sealed class GuardedUdpSocket : IUdpSocket
{
    private readonly IUdpSocket inner;
    private readonly object gate = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private CancellationToken parentToken;
    private TaskCompletionSource? drained;
    private int sends;
    private bool accepting, disposed;

    public GuardedUdpSocket() : this(DefaultUdpSocketProvider.Instance()) { }
    internal GuardedUdpSocket(IUdpSocket inner) => this.inner = inner;

    public event Func<byte[], int, int, Task> ReceivedDatagram
    {
        add => inner.ReceivedDatagram += value;
        remove => inner.ReceivedDatagram -= value;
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
            lock (gate) accepting = !parentToken.IsCancellationRequested;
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
        try { await inner.SendAsync(data, index, count).ConfigureAwait(false); }
        finally
        {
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
            inner.Dispose();
        }
        finally { lifecycle.Release(); }
    }
}
