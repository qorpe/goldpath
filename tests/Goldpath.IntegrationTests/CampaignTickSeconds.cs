namespace Goldpath.Tests.Integration;

/// <summary>
/// S-FLEET-02a's windows are seconds OF TICKS (owner decision 2026-11-25 on #285): #292's burst rule, which the scenario
/// cites, holds over the <c>ceil(1 s / LeaderTick)</c> consecutive ticks that start within one second
/// (<c>BurstControlTests.MaxWindow</c>), not over a wall-clock second. A wall-clock second can hold more ticks than that
/// when one runs late and the next starts at once, and counting it would charge the pacer with the host's lateness.
/// This is the arithmetic, kept pure so its boundaries are proven without a container; the bench feeds it each tick's
/// end instant (the package's <c>Ticked</c> event) and each item message's send instant.
/// </summary>
internal static class CampaignTickSeconds
{
    /// <summary>How many ticks one second of ticks holds: every tick that STARTS within one second, <c>ceil(1 s / tick)</c>.</summary>
    public static int TicksPerSecond(TimeSpan tick)
    {
        if (tick <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), tick, "a tick must be longer than zero");
        }

        return (int)((TimeSpan.TicksPerSecond + tick.Ticks - 1) / tick.Ticks);
    }

    /// <summary>
    /// What each tick released: a send belongs to the first tick whose end is at or after it, because a tick awaits its
    /// whole batch before it ends and the next tick starts after it. <paramref name="tickEnds"/> and
    /// <paramref name="sends"/> are UTC ticks in any order; a send after the last tick's end (the pause) is not counted.
    /// </summary>
    public static long[] PerTick(IEnumerable<long> tickEnds, IEnumerable<long> sends)
    {
        var ends = tickEnds.Order().ToArray();
        var counts = new long[ends.Length];
        foreach (var send in sends)
        {
            var at = Array.BinarySearch(ends, send);
            if (at < 0)
            {
                at = ~at;   // the first end after the send
            }
            else
            {
                while (at > 0 && ends[at - 1] == send)
                {
                    at--;   // equal ends: the earliest tick that had ended by then
                }
            }

            if (at < counts.Length)
            {
                counts[at]++;
            }
        }

        return counts;
    }

    /// <summary>
    /// The judged windows: consecutive, non-overlapping groups of <paramref name="ticksPerSecond"/> ticks from the first.
    /// A trailing group shorter than one second of ticks is dropped, as the wall-clock count dropped a part second.
    /// </summary>
    public static long[] Seconds(IReadOnlyList<long> perTick, int ticksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticksPerSecond, 1);
        var seconds = new long[perTick.Count / ticksPerSecond];
        for (var i = 0; i < seconds.Length * ticksPerSecond; i++)
        {
            seconds[i / ticksPerSecond] += perTick[i];
        }

        return seconds;
    }

    /// <summary>
    /// The largest release over ANY <paramref name="ticksPerSecond"/> consecutive ticks — sliding, so a burst that straddles
    /// two judged windows is still seen. "Zero windows above the ceiling" is <c>MaxWindow(…) &lt;= Tps</c>.
    /// </summary>
    public static long MaxWindow(IReadOnlyList<long> perTick, int ticksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticksPerSecond, 1);
        if (perTick.Count == 0)
        {
            return 0;
        }

        var width = Math.Min(ticksPerSecond, perTick.Count);
        long window = 0;
        for (var i = 0; i < width; i++)
        {
            window += perTick[i];
        }

        var max = window;
        for (var i = width; i < perTick.Count; i++)
        {
            window += perTick[i] - perTick[i - width];
            max = Math.Max(max, window);
        }

        return max;
    }

    /// <summary>How many sliding windows of <paramref name="ticksPerSecond"/> ticks released more than <paramref name="ceiling"/>.</summary>
    public static int WindowsAbove(IReadOnlyList<long> perTick, int ticksPerSecond, long ceiling)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticksPerSecond, 1);
        var above = 0;
        long window = 0;
        for (var i = 0; i < perTick.Count; i++)
        {
            window += perTick[i];
            if (i >= ticksPerSecond)
            {
                window -= perTick[i - ticksPerSecond];
            }

            if (i >= Math.Min(ticksPerSecond, perTick.Count) - 1 && window > ceiling)
            {
                above++;
            }
        }

        return above;
    }
}
