using System.Diagnostics;

namespace Takestead.Capture;

/// <summary>
/// The one clock everything is placed on: Windows' performance counter in 100 ns ticks.
/// Screen frames and WASAPI packets are both stamped with this clock by Windows itself.
/// </summary>
public static class Qpc
{
    public const long TicksPerSecond = 10_000_000;
    public const long TicksPerMs = 10_000;

    public static long Now => (long)((Int128)Stopwatch.GetTimestamp() * TicksPerSecond / Stopwatch.Frequency);

    /// <summary>Sleeps until the given clock time. Returns immediately when it has already passed.</summary>
    public static void SleepUntil(long ticks)
    {
        while (true)
        {
            long left = ticks - Now;
            if (left <= 0) return;
            Thread.Sleep((int)Math.Max(1, left / TicksPerMs));
        }
    }
}
