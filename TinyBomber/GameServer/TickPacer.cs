using System.Diagnostics;
using System.Runtime.InteropServices;
using GameShared;

namespace GameServer;

internal static class TickPacer
{
    internal static readonly long Period = Stopwatch.Frequency / Constants.TICKS_PER_SEC;
    private const double SpinMarginMs = 1.5;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    internal static IDisposable EnableHighResolutionTimer()
    {
        if (!OperatingSystem.IsWindows()) return NoOpDisposable.Instance;
        try
        {
            if (timeBeginPeriod(1) == 0) return new WindowsTimerPeriodScope();
        }
        catch (Exception) { /* Fall back to OS default timer resolution. */ }
        return NoOpDisposable.Instance;
    }

    // Sleep most of the remaining interval and spin only the final ~1.5 ms tail to avoid 15.625 ms Windows overshoot.
    internal static ActionBatchMetrics WaitUntil(long deadline, ActionBatchMetrics batch)
    {
        long start = Stopwatch.GetTimestamp();
        double remainingMs = Stopwatch.GetElapsedTime(start, deadline).TotalMilliseconds;
        int requested = Math.Max(0, (int)Math.Ceiling(remainingMs));
        if (remainingMs > 0)
        {
            int sleepMs = (int)Math.Floor(remainingMs - SpinMarginMs);
            if (sleepMs > 0) Thread.Sleep(sleepMs);

            var spinner = new SpinWait();
            while (Stopwatch.GetTimestamp() < deadline)
                spinner.SpinOnce(-1);
        }
        long finished = Stopwatch.GetTimestamp();
        return batch with
        {
            SleepMs = requested == 0 ? 0 : Stopwatch.GetElapsedTime(start, finished).TotalMilliseconds,
            RequestedSleepMs = requested,
            DeadlineLatenessMs = Math.Max(0, Stopwatch.GetElapsedTime(deadline, finished).TotalMilliseconds)
        };
    }

    internal static long Next(long deadline, long now) =>
        deadline + (1 + Math.Max(0L, now - deadline) / Period) * Period;

    private sealed class WindowsTimerPeriodScope : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { timeEndPeriod(1); } catch (Exception) { }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        internal static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

