namespace BadWolfAudioBot;

// Retry only failures identified as recoverable by the transport/source layer.
// Unexpected programming/configuration errors must be visible, not loop forever.
internal sealed class RelayRecoveryException(string message, Exception? inner = null) : Exception(message, inner);
internal sealed class RelayCleanupException(string message, Exception inner) : Exception(message, inner);

internal sealed class RelayAttempt : IDisposable
{
    private readonly CancellationTokenSource cancellation;
    private long liveAt;
    private string? interruption;

    internal RelayAttempt(CancellationToken desired, TimeSpan startupTimeout)
    {
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(desired);
        cancellation.CancelAfter(startupTimeout);
    }

    internal CancellationToken Token => cancellation.Token;
    internal string? Interruption => interruption;
    internal bool WasLive => liveAt != 0;
    internal bool WasStable => WasLive &&
        System.Diagnostics.Stopwatch.GetElapsedTime(liveAt) >= TimeSpan.FromSeconds(30);
    internal bool StartupExpired => !WasLive && Token.IsCancellationRequested && interruption is null;

    internal void MarkLive()
    {
        Token.ThrowIfCancellationRequested();
        cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
        Token.ThrowIfCancellationRequested();
        liveAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    // Only the owning dispatcher calls Interrupt/MarkLive. The token can be
    // observed by the audio worker; old event notifications cannot affect a
    // later attempt because the owner checks the attempt identity.
    internal void Interrupt(string reason)
    {
        if (Token.IsCancellationRequested) return;
        interruption = reason;
        cancellation.Cancel();
    }

    internal void End() => cancellation.Cancel();
    public void Dispose() => cancellation.Dispose();
}

internal static class StreamRecovery
{
    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(60, 2 * (1 << Math.Clamp(failures - 1, 0, 5))));

    // The delegate must finish disposal of the old relay before returning.
    // Never use a detached timed-out sender as justification to start another.
    internal static async Task RunAsync(Func<RelayAttempt, Task> runAttempt,
        Action<int, TimeSpan, string> retry, CancellationToken desired,
        Func<TimeSpan, CancellationToken, Task>? wait = null, TimeSpan? startupTimeout = null)
    {
        wait ??= Task.Delay;
        int failures = 0;
        while (!desired.IsCancellationRequested)
        {
            using var attempt = new RelayAttempt(desired, startupTimeout ?? TimeSpan.FromSeconds(45));
            string reason;
            try
            {
                await runAttempt(attempt);
                if (desired.IsCancellationRequested) return;
                reason = attempt.Interruption ?? (attempt.StartupExpired
                    ? "Voice startup timed out." : "Audio relay ended unexpectedly.");
            }
            catch (RelayCleanupException) { throw; }
            catch (Exception) when (desired.IsCancellationRequested) { return; }
            catch (RelayRecoveryException ex) { reason = attempt.Interruption ?? ex.Message; }
            catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested)
            {
                reason = attempt.Interruption ?? "Voice startup timed out.";
            }
            if (desired.IsCancellationRequested) return;
            failures = attempt.WasStable ? 1 : Math.Min(failures + 1, 1000000);
            TimeSpan delay = Backoff(failures);
            retry(failures, delay, reason);
            try { await wait(delay, desired); }
            catch (OperationCanceledException) when (desired.IsCancellationRequested) { return; }
        }
    }
}
