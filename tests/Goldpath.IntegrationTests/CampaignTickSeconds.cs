using System.Globalization;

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

    /// <summary>
    /// S-FLEET-02a's whole verdict over one measurement window, from the bench's raw feeds: the ticks that ENDED in
    /// [<paramref name="from"/>, <paramref name="to"/>), what each released, their seconds of ticks, and how many ended
    /// more than 1.5 ticks after the tick before (reported, not judged). Every input may be empty — an unwired
    /// <c>Ticked</c> feed must reach <see cref="TickVerdict.Failure"/>'s "no whole second of ticks", never an exception
    /// thrown on the way to it.
    /// </summary>
    public static TickVerdict Judge(IEnumerable<long> tickEnds, IEnumerable<long> sends, long from, long to, TimeSpan tick, long tps)
    {
        var ticksPerSecond = TicksPerSecond(tick);
        var ends = tickEnds.Order().ToArray();
        var perTick = PerTick(ends, sends);
        var judged = new List<long>();
        var late = 0;
        for (var i = 0; i < ends.Length; i++)
        {
            if (ends[i] < from || ends[i] >= to)
            {
                continue;
            }

            judged.Add(perTick[i]);
            if (i > 0 && ends[i] - ends[i - 1] > tick.Ticks * 3 / 2)
            {
                late++;
            }
        }

        var seconds = Seconds(judged, ticksPerSecond);
        return new TickVerdict(
            ticksPerSecond,
            judged.ToArray(),
            seconds,
            seconds.Count(n => Math.Abs(n - tps) <= tps * 0.05),
            WindowsAbove(judged, ticksPerSecond, tps),
            MaxWindow(judged, ticksPerSecond),
            late,
            tps);
    }
}

/// <summary>What <see cref="CampaignTickSeconds.Judge"/> found over one measurement window.</summary>
/// <param name="TicksPerSecond">How many ticks one second of ticks holds.</param>
/// <param name="Judged">What each tick that ended in the window released, in tick order.</param>
/// <param name="Seconds">The judged seconds of ticks (a trailing part second dropped).</param>
/// <param name="WithinBand">How many of <paramref name="Seconds"/> were within ±5% of the configured rate.</param>
/// <param name="Above">How many sliding windows of one second of ticks released more than the configured rate.</param>
/// <param name="Largest">The largest release over any one second of ticks.</param>
/// <param name="Late">Judged ticks that ended more than 1.5 ticks after the one before (reported, not judged).</param>
/// <param name="Tps">The configured rate.</param>
internal sealed record TickVerdict(
    int TicksPerSecond, long[] Judged, long[] Seconds, int WithinBand, int Above, long Largest, int Late, long Tps)
{
    /// <summary>
    /// Why S-FLEET-02a's thresholds are not met, or <see langword="null"/> when they are: at least one whole second of
    /// ticks, at least 95% of them within ±5%, and no window above the ceiling — checked in that order, fail-closed.
    /// </summary>
    public string? Failure =>
        Seconds.Length == 0 ? "no whole second of ticks ended inside the measurement window"
        : WithinBand < Seconds.Length * 0.95
            ? string.Create(CultureInfo.InvariantCulture, $"only {WithinBand}/{Seconds.Length} seconds of ticks were within ±5% of {Tps} TPS")
        : Above > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Above} sliding windows of {TicksPerSecond} ticks released more than {Tps} (largest {Largest})")
        : null;
}
