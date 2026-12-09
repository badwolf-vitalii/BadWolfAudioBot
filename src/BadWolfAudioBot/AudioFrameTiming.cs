using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BadWolfAudioBot;

// Monotonic deadline arithmetic, independent of OS timing and testable
// without wall-clock sleeps. Do not send a burst to catch up after a stall.
internal sealed class AudioFrameDeadline
{
    private readonly long period;
    internal long Next { get; private set; }

    internal AudioFrameDeadline(long now, long period)
    {
        if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));
        this.period = period;
        Next = now;
    }

    internal (long LateTicks, long MissedPeriods) Advance(long now)
    {
        long late = Math.Max(0, now - Next);
        // Keep the original cadence for small scheduler jitter. Rebase for
        // a substantial miss so two packets never follow a long stall in
        // a tight catch-up loop.
        Next = late >= period / 2 ? now + period : Next + period;
        return (late, late / period);
    }
}

// MMCSS is per-thread and is reverted on that same dedicated worker.
// An unavailable service is not fatal and is surfaced in diagnostics.
internal sealed class AudioThreadPriority : IDisposable
{
    private nint handle;
    internal bool Enabled => handle != 0;

    internal AudioThreadPriority()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            uint index = 0;
            handle = AvSetMmThreadCharacteristics("Audio", ref index);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public void Dispose()
    {
        if (handle == 0) return;
        _ = AvRevertMmThreadCharacteristics(handle);
        handle = 0;
    }

    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW",
        CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint AvSetMmThreadCharacteristics(string taskName, ref uint index);

    [DllImport("avrt.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
}

// A one-shot high-resolution Windows waitable timer, not a process-wide
// timer-resolution change and not a spinning CPU loop. Fall back to a
// cancellable normal wait on unsupported systems or a failed timer call.
internal sealed class AudioFrameWaiter : IDisposable
{
    private sealed class NativeWaitHandle : WaitHandle
    {
        internal NativeWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private NativeWaitHandle? timer;
    private readonly CancellationToken stop;
    private readonly WaitHandle[]? handles;
    internal bool HighResolution => timer is not null;

    internal AudioFrameWaiter(CancellationToken stop)
    {
        this.stop = stop;
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, SYNCHRONIZE | TIMER_MODIFY_STATE.
            var handle = CreateWaitableTimerEx(0, null, 2, 0x00100002);
            if (handle.IsInvalid) { handle.Dispose(); return; }
            timer = new NativeWaitHandle(handle);
            handles = [stop.WaitHandle, timer];
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    internal void WaitUntil(long deadline)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            double ms = remaining * (1000.0 / Stopwatch.Frequency);
            if (timer is not null)
            {
                long due = -(long)Math.Max(1, Math.Ceiling(ms * 10_000));
                if (SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, 0, 0, false))
                {
                    if (WaitHandle.WaitAny(handles!) == 0) stop.ThrowIfCancellationRequested();
                    continue;
                }
                timer.Dispose();
                timer = null;
            }
            if (stop.WaitHandle.WaitOne((int)Math.Clamp(Math.Ceiling(ms), 1, int.MaxValue)))
                stop.ThrowIfCancellationRequested();
        }
    }

    public void Dispose() => timer?.Dispose();

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW",
        CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle handle, ref long dueTime, int period,
        nint completion, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
