using BadWolfAudioBot;
using Discord.Net;

internal static class StreamRecoveryTests
{
    internal static async Task RunAsync()
    {
        Check(Enumerable.Range(1, 8).Select(n => StreamRecovery.Backoff(n).TotalSeconds)
            .SequenceEqual(new double[] { 2, 4, 8, 16, 32, 60, 60, 60 }), "recovery backoff capped at 60 seconds");
        Check(DiscordRecoveryFaults.FatalGateway(new WebSocketClosedException(4004)) &&
            DiscordRecoveryFaults.FatalGateway(new Exception("wrapped", new WebSocketClosedException(4014))) &&
            !DiscordRecoveryFaults.FatalGateway(new WebSocketClosedException(4006)) &&
            DiscordRecoveryFaults.FatalVoice(new WebSocketClosedException(4017)) &&
            !DiscordRecoveryFaults.FatalVoice(new WebSocketClosedException(4014)),
            "permanent gateway and voice protocol failures classified separately");

        using (var desired = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource<RelayAttempt>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0, active = 0, retries = 0;
            CancellationToken oldToken = default;
            var run = StreamRecovery.RunAsync(async attempt =>
            {
                Check(++active == 1, "only one relay attempt can own the sender");
                try
                {
                    if (++attempts == 1)
                    {
                        attempt.MarkLive();
                        oldToken = attempt.Token;
                        entered.SetResult(attempt);
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, oldToken); }
                        catch (OperationCanceledException) when (oldToken.IsCancellationRequested) { }
                        await cleanup.Task;
                    }
                    else
                    {
                        Check(oldToken.IsCancellationRequested && !attempt.Token.IsCancellationRequested &&
                            oldToken != attempt.Token, "new voice session has a fresh command/cancellation token");
                        attempt.MarkLive();
                        desired.Cancel();
                    }
                }
                finally { active--; attempt.End(); }
            }, (number, delay, reason) =>
            {
                retries++;
                Check(number == 1 && delay == TimeSpan.FromSeconds(2) &&
                    reason == "Gateway lost" && active == 0,
                    "retry waits for full teardown and retains the original fault reason");
            }, desired.Token, (_, _) => Task.CompletedTask);
            var first = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Interrupt("Gateway lost");
            first.Interrupt("Duplicate voice notification");
            Check(oldToken.IsCancellationRequested && !run.IsCompleted && attempts == 1 && retries == 0,
                "gateway interruption cancels only the current attempt; no overlapping retry during cleanup");
            cleanup.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Check(attempts == 2 && retries == 1 && active == 0, "automatic recovery restores the relay then manual stop prevents another attempt");
        }

        using (var desired = new CancellationTokenSource())
        {
            var delays = new List<double>();
            int attempts = 0;
            await StreamRecovery.RunAsync(attempt =>
            {
                attempts++;
                throw new RelayRecoveryException("Network unavailable.");
            }, (_, delay, _) => delays.Add(delay.TotalSeconds), desired.Token, (_, _) =>
            {
                if (delays.Count == 7) desired.Cancel();
                return Task.CompletedTask;
            });
            Check(attempts == 7 && delays.SequenceEqual(new double[] { 2, 4, 8, 16, 32, 60, 60 }),
                "long outage retries without a busy loop, capped backoff and stops on cancellation");
        }

        using (var desired = new CancellationTokenSource())
        {
            var backingOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var run = StreamRecovery.RunAsync(attempt =>
            {
                attempts++;
                throw new RelayRecoveryException("Gateway offline");
            }, (_, _, _) => backingOff.SetResult(), desired.Token);
            await backingOff.Task.WaitAsync(TimeSpan.FromSeconds(5));
            desired.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Check(attempts == 1, "manual stop/disconnect/shutdown cancels a real backoff immediately");
        }

        using (var desired = new CancellationTokenSource())
        {
            int retries = 0;
            await StreamRecovery.RunAsync(async attempt =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, attempt.Token);
            }, (_, _, reason) =>
            {
                retries++;
                Check(reason.Contains("timed out"), "startup cancellation deadline produces an actionable retry reason");
                desired.Cancel();
            }, desired.Token, (_, _) => Task.CompletedTask, startupTimeout: TimeSpan.FromMilliseconds(50));
            Check(retries == 1, "startup timeout does not leave an unbounded retry attempt");
        }

        int terminalRetries = 0;
        try
        {
            await StreamRecovery.RunAsync(_ => throw new InvalidOperationException("Selected source closed."),
                (_, _, _) => terminalRetries++, default);
            throw new Exception("Terminal source error ignored");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Selected source closed.")
        { Check(terminalRetries == 0, "permanent source/configuration failure does not retry"); }

        using (var desired = new CancellationTokenSource())
        {
            try
            {
                await StreamRecovery.RunAsync(_ =>
                {
                    desired.Cancel();
                    throw new RelayCleanupException("Unsafe teardown.", new TimeoutException());
                }, (_, _, _) => terminalRetries++, desired.Token);
                throw new Exception("Cleanup failure swallowed");
            }
            catch (RelayCleanupException)
            { Check(terminalRetries == 0, "failed teardown remains terminal even after intentional cancellation"); }
        }

        using (var desired = new CancellationTokenSource())
        {
            desired.Cancel();
            await StreamRecovery.RunAsync(_ => throw new Exception("Unexpected initial start"),
                (_, _, _) => throw new Exception("Unexpected recovery"), desired.Token);
            Check(true, "cancelled streaming intent never starts a voice attempt");
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }
}
