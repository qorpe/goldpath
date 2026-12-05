using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Goldpath.Tests.Integration;

/// <summary>
/// S-FLEET-02a (scripts/bench-campaign.sh → ops/campaign-benchmarks.md): ONE campaign at
/// <c>Tps = 1000</c> through the whole release path on real RabbitMQ 4 + PostgreSQL 17 —
/// the Quartz-fired pacer with the PACKAGE DEFAULTS (tick, slice, cron), competing item
/// consumers, a simulated target with latency, and the batching outcome sink (the shared
/// <see cref="CampaignReleaseRig"/>). It measures
/// and does not tune: the threshold is expected red on today's release path, and the red
/// result is the baseline Parts 2 and 3 of #283's gap are judged against. Its windows are seconds
/// OF TICKS (#285, owner decision 2026-11-25; <see cref="CampaignTickSeconds"/>): the wall-clock
/// seconds are printed beside them and not judged.
/// <para>
/// Knobs, all environment variables so the script can drive them:
/// <c>GOLDPATH_BENCH_CAMPAIGN_SECONDS</c> (measurement duration, default 900; the smoke is
/// 120), <c>GOLDPATH_BENCH_CAMPAIGN_TPS</c> (default 1000),
/// <c>GOLDPATH_BENCH_CAMPAIGN_CONSUMERS</c> (concurrent item consumers, default 32) and
/// <c>GOLDPATH_BENCH_CAMPAIGN_LATENCY_MS</c> (the target's latency, default 20).
/// </para>
/// </summary>
[Trait("Category", "Bench")]
[Collection(CampaignBrokerBenchCollection.Name)]
public sealed class CampaignBrokerBenchTests : IAsyncLifetime
{
    private static readonly int Seconds = CampaignReleaseRig.IntKnob("GOLDPATH_BENCH_CAMPAIGN_SECONDS", 900);
    private static readonly int Tps = CampaignReleaseRig.IntKnob("GOLDPATH_BENCH_CAMPAIGN_TPS", 1_000);
    private static readonly int Consumers = CampaignReleaseRig.IntKnob("GOLDPATH_BENCH_CAMPAIGN_CONSUMERS", 32);
    private static readonly int LatencyMs = CampaignReleaseRig.IntKnob("GOLDPATH_BENCH_CAMPAIGN_LATENCY_MS", 20);

    private readonly CampaignReleaseRig _rig = new();
    private readonly ITestOutputHelper _output;

    public CampaignBrokerBenchTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => _rig.StartAsync(Consumers, LatencyMs);

    public Task DisposeAsync() => _rig.DisposeAsync().AsTask();

    private T Query<T>(Func<CampaignTests.CampDb, T> query) => _rig.Query(query);

    [Fact]
    public async Task One_leader_sustains_the_configured_tps_on_a_real_broker()
    {
        // Enough targets to keep the pacer busy for the whole window even at the configured rate.
        var count = (long)Tps * Seconds;
        Guid campaignId;
        using (var scope = _rig.App.Services.CreateScope())
        {
            var campaign = await scope.ServiceProvider.GetRequiredService<GoldpathCampaignEngine<CampaignTests.CampDb>>()
                .CreateAsync(scope.ServiceProvider, "fleet", "s-fleet-02a",
                    new Dictionary<string, string> { ["count"] = count.ToString(CultureInfo.InvariantCulture) },
                    new GoldpathCampaignPolicy(Tps, null, 100_000, null, null, "UTC"), tenant: null, actor: "bench", CancellationToken.None);
            campaignId = campaign.Id;
        }

        // The window opens at the first release, whenever the cron's first fire lands.
        var wait = Stopwatch.StartNew();
        long first;
        while (!_rig.Clock.Ticks.TryPeek(out first))
        {
            Assert.True(wait.Elapsed < TimeSpan.FromMinutes(3), "no item was released within 3 minutes of creation");
            await Task.Delay(200);
        }

        var measureFrom = new DateTimeOffset(first - (first % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddSeconds(1);
        var measureTo = measureFrom.AddSeconds(Seconds);
        var remaining = measureTo - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining + TimeSpan.FromSeconds(1));
        }

        // Stop releasing, then let what is in flight drain (R2 review #8) before reconciling.
        using (var scope = _rig.App.Services.CreateScope())
        {
            var paused = await scope.ServiceProvider.GetRequiredService<GoldpathCampaignAdminService<CampaignTests.CampDb>>()
                .PauseAsync(campaignId, "bench", CancellationToken.None);
            Assert.True(paused.Ok, paused.Message);
        }

        // Claimed work drains; a RELEASED item still on the queue is dropped by its consumer
        // once the campaign is paused (claim refuses), so it stays Released and never executes.
        var inFlight = new[] { GoldpathCampaignItemState.Processing, GoldpathCampaignItemState.AwaitingAck };
        var drain = Stopwatch.StartNew();
        while (Query(db => db.Set<GoldpathCampaignItem>().AsNoTracking()
                   .Any(i => i.CampaignId == campaignId && inFlight.Contains(i.State))))
        {
            Assert.True(drain.Elapsed < TimeSpan.FromMinutes(5), "in-flight items did not drain within 5 minutes of the pause");
            await Task.Delay(1_000);
        }

        // The outcome sink batches: give its last batch a moment to land on the campaign row.
        var settle = Stopwatch.StartNew();
        GoldpathCampaign row;
        long durable;
        while ((row = Query(db => db.Set<GoldpathCampaign>().AsNoTracking().Single(c => c.Id == campaignId))).SucceededCount + row.FailedCount
               != (durable = Query(db => db.Set<GoldpathCampaignItem>().AsNoTracking()
                   .LongCount(i => i.CampaignId == campaignId && (i.State == GoldpathCampaignItemState.Succeeded || i.State == GoldpathCampaignItemState.Failed))))
               && settle.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(500);
        }

        // Released items per 1-second window, over whole seconds inside the measurement window.
        var released = _rig.Clock.Ticks.Where(t => t >= measureFrom.UtcTicks && t < measureTo.UtcTicks).ToList();
        var perSecond = new long[Seconds];
        foreach (var at in released)
        {
            perSecond[(int)((at - measureFrom.UtcTicks) / TimeSpan.TicksPerSecond)]++;
        }

        var sorted = perSecond.Order().ToArray();
        var withinBand = perSecond.Count(n => Math.Abs(n - Tps) <= Tps * 0.05);
        var above = perSecond.Count(n => n > Tps);
        var empty = perSecond.Count(n => n == 0);

        // S-FLEET-02a's verdict is over seconds OF TICKS (#285, owner decision 2026-11-25): #292's burst rule, which the
        // scenario cites, holds over the ceil(1 s / LeaderTick) consecutive ticks that start within one second, and a
        // late tick followed at once by the next puts more ticks into one wall-clock second than that. Each send is the
        // pacer's tick (a tick awaits its batch before it ends); the judged ticks are those that ENDED in the window.
        // The wall-clock seconds above stay in the report, so the host's lateness is still visible.
        var ticksPerSecond = CampaignTickSeconds.TicksPerSecond(_rig.LeaderTick);
        var allEnds = _rig.TickEnds.Order().ToArray();
        var allPerTick = CampaignTickSeconds.PerTick(allEnds, _rig.Clock.SendTicks);
        var judged = Enumerable.Range(0, allEnds.Length)
            .Where(i => allEnds[i] >= measureFrom.UtcTicks && allEnds[i] < measureTo.UtcTicks)
            .Select(i => allPerTick[i])
            .ToArray();
        var tickSeconds = CampaignTickSeconds.Seconds(judged, ticksPerSecond);
        var tickSorted = tickSeconds.Order().ToArray();
        var tickWithinBand = tickSeconds.Count(n => Math.Abs(n - Tps) <= Tps * 0.05);
        var tickAbove = CampaignTickSeconds.WindowsAbove(judged, ticksPerSecond, Tps);
        var lateTicks = Enumerable.Range(1, allEnds.Length - 1)
            .Count(i => allEnds[i] >= measureFrom.UtcTicks && allEnds[i] < measureTo.UtcTicks
                && allEnds[i] - allEnds[i - 1] > _rig.LeaderTick.Ticks * 3 / 2);
        var executions = CampaignReleaseRig.SimulatedTarget.Executions;
        var queued = Query(db => db.Set<GoldpathCampaignItem>().AsNoTracking()
            .LongCount(i => i.CampaignId == campaignId && i.State == GoldpathCampaignItemState.Released));
        var twice = executions.Count(e => e.Value > 1);

        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-CAMPAIGN broker: configured {Tps} TPS, {Seconds} s, {Consumers} consumers (peak concurrent handler calls {CampaignReleaseRig.SimulatedTarget.PeakConcurrency}), target latency {LatencyMs} ms, {Environment.ProcessorCount} logical CPUs"));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-CAMPAIGN broker: published {released.Count} item messages in the window = {released.Count / (double)Seconds:F1}/s mean; per-second p50 {CampaignFleet02Verdict.Percentile(sorted, 0.50)} p95 {CampaignFleet02Verdict.Percentile(sorted, 0.95)} min {sorted[0]} max {sorted[^1]}"));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-CAMPAIGN broker: wall-clock windows within ±5%: {withinBand}/{Seconds} = {100.0 * withinBand / Seconds:F1}%; above the ceiling: {above}; empty: {empty} (reported, not judged)"));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-CAMPAIGN broker: seconds of ticks (the verdict; {ticksPerSecond} ticks of {_rig.LeaderTick.TotalMilliseconds:F0} ms): {judged.Length} ticks ended in the window, {lateTicks} of them more than 1.5 ticks after the one before; {tickSeconds.Length} seconds of ticks, p50 {(tickSorted.Length == 0 ? 0 : CampaignFleet02Verdict.Percentile(tickSorted, 0.50))} min {(tickSorted.Length == 0 ? 0 : tickSorted[0])} max {(tickSorted.Length == 0 ? 0 : tickSorted[^1])}; within ±5%: {tickWithinBand}/{tickSeconds.Length} = {(tickSeconds.Length == 0 ? 0 : 100.0 * tickWithinBand / tickSeconds.Length):F1}%; sliding windows above the ceiling: {tickAbove} (largest {CampaignTickSeconds.MaxWindow(judged, ticksPerSecond)})"));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-CAMPAIGN broker: reconciliation sink {row.SucceededCount + row.FailedCount} (ok {row.SucceededCount}, failed {row.FailedCount}) / durable {durable} / handler executions {executions.Values.Sum()} over {executions.Count} targets, executed twice {twice}; released but never claimed at the pause {queued}; published in all {_rig.Clock.Ticks.Count}"));

        // Exactly-once first: a rate number over lost or doubled work would mean nothing.
        Assert.Equal(durable, row.SucceededCount + row.FailedCount);
        Assert.Equal(durable, executions.Values.Sum());
        Assert.Equal(0, twice);

        // S-FLEET-02a's thresholds, over seconds of ticks: at least 95% within ±5%, no window of consecutive ticks above.
        Assert.True(tickSeconds.Length > 0, "no whole second of ticks ended inside the measurement window");
        Assert.True(tickWithinBand >= tickSeconds.Length * 0.95,
            string.Create(CultureInfo.InvariantCulture, $"only {tickWithinBand}/{tickSeconds.Length} seconds of ticks were within ±5% of {Tps} TPS"));
        Assert.Equal(0, tickAbove);
    }
}

/// <summary>
/// Runs <see cref="CampaignBrokerBenchTests"/> ALONE. bench.yml runs every <c>Category=Bench</c>
/// class in one assembly run, and a 1000-TPS RabbitMQ + PostgreSQL load beside the H6 reference
/// benches would shift the numbers their <c>ops/*-benchmarks.md</c> tables compare against. xUnit
/// runs a non-parallel collection after all parallel ones, overlapping nothing, which also keeps
/// this class's in-process Quartz host away from every other (the <c>quartz-process-globals</c>
/// concern).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CampaignBrokerBenchCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "campaign-broker-bench";
}
