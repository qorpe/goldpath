using Xunit;

namespace Goldpath.Tests.Integration;

/// <summary>
/// S-FLEET-02a's seconds of ticks (#285, owner decision 2026-11-25), without a container: a fifteen-minute run is the
/// wrong place to learn that a send lands in the wrong tick or that a window is one tick wide too many.
/// </summary>
public sealed class CampaignTickSecondsTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;

    [Theory]
    [InlineData(250, 4)]
    [InlineData(1_000, 1)]
    [InlineData(300, 4)]   // 0, 300, 600, 900 all start within one second
    [InlineData(140, 8)]
    [InlineData(2_000, 1)]
    [InlineData(1, 1_000)]
    public void One_second_of_ticks_is_every_tick_that_starts_within_one_second(int tickMs, int expected)
        => Assert.Equal(expected, CampaignTickSeconds.TicksPerSecond(TimeSpan.FromMilliseconds(tickMs)));

    [Fact]
    public void A_tick_of_zero_has_no_second()
        => Assert.Throws<ArgumentOutOfRangeException>(() => CampaignTickSeconds.TicksPerSecond(TimeSpan.Zero));

    [Fact]
    public void A_send_belongs_to_the_first_tick_that_ends_at_or_after_it_and_a_send_after_the_last_end_to_none()
    {
        long[] ends = [100 * Ms, 200 * Ms, 300 * Ms];
        long[] sends = [10 * Ms, 100 * Ms, 101 * Ms, 199 * Ms, 200 * Ms, 250 * Ms, 301 * Ms];

        Assert.Equal([2L, 3L, 1L], CampaignTickSeconds.PerTick(ends, sends));
    }

    [Fact]
    public void Order_does_not_matter_in_either_input()
    {
        long[] ends = [300 * Ms, 100 * Ms, 200 * Ms];
        long[] sends = [250 * Ms, 10 * Ms, 199 * Ms, 101 * Ms];

        Assert.Equal([1L, 2L, 1L], CampaignTickSeconds.PerTick(ends, sends));
    }

    [Fact]
    public void Two_ticks_ending_at_the_same_instant_give_the_send_to_the_earlier()
        => Assert.Equal([1L, 0L, 0L], CampaignTickSeconds.PerTick([100 * Ms, 100 * Ms, 200 * Ms], [100 * Ms]));

    [Fact]
    public void Judged_seconds_are_consecutive_groups_and_a_part_second_at_the_end_is_dropped()
        => Assert.Equal([1_000L, 900L], CampaignTickSeconds.Seconds([250L, 250, 250, 250, 250, 250, 200, 200, 250, 250], 4));

    [Fact]
    public void Late_ticks_that_bunch_in_one_wall_clock_second_are_not_a_second_of_ticks_above_the_ceiling()
    {
        // The 2026-11-10 shape: steady 250-per-tick, but four ticks ran late and the fifth started at once, so one
        // wall-clock second held five of them (1,250). Counted over seconds of ticks, no window exceeds 1,000.
        var ends = new List<long>();
        var sends = new List<long>();
        long t = 0;
        for (var tick = 0; tick < 40; tick++)
        {
            t += tick is >= 20 and < 25 ? 190 * Ms : 250 * Ms;   // five ticks inside 950 ms
            for (var i = 0; i < 250; i++)
            {
                sends.Add(t - (100 * Ms) + i);
            }

            ends.Add(t);
        }

        var wallClock = sends.GroupBy(s => s / TimeSpan.TicksPerSecond).Max(g => g.Count());
        Assert.True(wallClock > 1_000, $"the fixture must put more than 1,000 sends into one wall-clock second (it has {wallClock})");

        var perTick = CampaignTickSeconds.PerTick(ends, sends);
        Assert.All(perTick, n => Assert.Equal(250, n));
        Assert.Equal(1_000, CampaignTickSeconds.MaxWindow(perTick, 4));
        Assert.Equal(0, CampaignTickSeconds.WindowsAbove(perTick, 4, 1_000));
        Assert.All(CampaignTickSeconds.Seconds(perTick, 4), s => Assert.Equal(1_000, s));
    }

    [Fact]
    public void A_burst_that_straddles_two_judged_seconds_is_still_above_the_ceiling()
    {
        // Both judged seconds hold exactly 1,000; the 400 + 400 across their boundary is what the sliding window sees.
        long[] perTick = [250, 250, 100, 400, 400, 100, 250, 250];

        Assert.Equal([1_000L, 1_000L], CampaignTickSeconds.Seconds(perTick, 4));
        Assert.Equal(1_150, CampaignTickSeconds.MaxWindow(perTick, 4));
        Assert.Equal(2, CampaignTickSeconds.WindowsAbove(perTick, 4, 1_000));
        Assert.Equal(0, CampaignTickSeconds.WindowsAbove([250L, 250, 250, 250, 250, 250], 4, 1_000));
    }

    [Fact]
    public void One_unit_over_in_one_tick_is_above_and_exactly_the_ceiling_is_not()
    {
        long[] at = [250, 250, 250, 250];
        long[] over = [250, 250, 251, 250];

        Assert.Equal(0, CampaignTickSeconds.WindowsAbove(at, 4, 1_000));
        Assert.Equal(1, CampaignTickSeconds.WindowsAbove(over, 4, 1_000));
        Assert.Equal(1_001, CampaignTickSeconds.MaxWindow(over, 4));
    }

    [Fact]
    public void Fewer_ticks_than_one_second_are_one_window_and_none_is_none()
    {
        Assert.Equal(600, CampaignTickSeconds.MaxWindow([300L, 300], 4));
        Assert.Equal(1, CampaignTickSeconds.WindowsAbove([600L, 600], 4, 1_000));
        Assert.Equal(0, CampaignTickSeconds.MaxWindow([], 4));
        Assert.Equal(0, CampaignTickSeconds.WindowsAbove([], 4, 1_000));
        Assert.Empty(CampaignTickSeconds.Seconds([300L, 300], 4));
    }
}
