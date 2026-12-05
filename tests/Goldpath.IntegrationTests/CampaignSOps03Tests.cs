using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;
using Xunit.Abstractions;

namespace Goldpath.Tests.Integration;

/// <summary>
/// Scenario S-OPS-03: a failing target system stops the campaign before the operator does. Campaign revision R3.6
/// on real PostgreSQL + RabbitMQ (slice R3-S11, #319). <c>R3SuspendTests</c> proves the rule on a stepped clock.
/// This test proves it where the releases, the claims and the outcomes travel through a real broker.
/// <list type="number">
/// <item>The target system answers well, then half of its calls fail with a retryable 503.</item>
/// <item>The pacer suspends the campaign within one leader tick of the flush that crosses the ratio, and gives
/// the reason.</item>
/// <item>Nothing is claimed while the campaign is suspended.</item>
/// <item>The target recovers, the operator resumes, and every item succeeds exactly once.</item>
/// </list>
/// </summary>
[Collection("quartz-process-globals")]
public sealed class CampaignSOps03Tests : IAsyncLifetime
{
    private const int Targets = 300;
    private const int FlipAfterSuccesses = 100;
    private const double Ratio = 0.3;
    private const int Window = 100;
    private const int MinSample = 40;
    private static readonly TimeSpan LeaderTick = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The allowance on top of one leader tick: the tick's own work (the release split, the publishes, the sample
    /// query the suspension reads), plus the time the test's poll takes to see the crossing. The poll only sees the
    /// crossing at or after the flush, so this bound is looser than the truth, never tighter.
    /// </summary>
    private static readonly TimeSpan TickWorkAllowance = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// The target system. It succeeds until <see cref="FlipAfterSuccesses"/> calls have succeeded. After that, while
    /// <see cref="Failing"/> is set, every second call fails with a retryable <c>TARGET_503</c>: exactly half of its
    /// calls fail.
    /// </summary>
    public sealed class FlakyTargetHandler : IGoldpathCampaignActionHandler<CampaignTests.CustomerTarget>
    {
        /// <summary>The successful executions per target. "Exactly once" is read from here.</summary>
        public static ConcurrentDictionary<int, int> Succeeded { get; } = new();

        /// <summary>Every call the target system received, the failed ones included.</summary>
        public static ConcurrentQueue<(int Id, DateTimeOffset At, bool Ok)> Calls { get; } = new();

        /// <summary>True while the target system is failing half of its calls.</summary>
        public static volatile bool Failing;

        /// <summary>When the target system started failing.</summary>
        public static DateTimeOffset? FlippedAt;

        private static int _successes;
        private static int _failingCalls;
        private static readonly Lock Gate = new();

        public Task<GoldpathCampaignActionResult> ExecuteAsync(
            CampaignTests.CustomerTarget target, GoldpathCampaignItemContext context, CancellationToken cancellationToken)
        {
            bool fail;
            lock (Gate)
            {
                fail = Failing && _failingCalls++ % 2 == 1;
                if (!fail && ++_successes == FlipAfterSuccesses && FlippedAt is null)
                {
                    Failing = true;
                    FlippedAt = DateTimeOffset.UtcNow;
                }
            }

            Calls.Enqueue((target.Id, DateTimeOffset.UtcNow, !fail));
            if (fail)
            {
                return Task.FromResult(GoldpathCampaignActionResult.Failed("TARGET_503", "the target system answered 503", retryable: true));
            }

            Succeeded.AddOrUpdate(target.Id, 1, (_, count) => count + 1);
            return Task.FromResult(GoldpathCampaignActionResult.Succeeded());
        }

        public static void Reset()
        {
            Succeeded.Clear();
            Calls.Clear();
            Failing = false;
            FlippedAt = null;
            _successes = 0;
            _failingCalls = 0;
        }
    }

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
    private readonly string _fleet = $"r3s-{Guid.NewGuid():N}"[..16];   // Quartz's SchedulerRepository is process-global
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public CampaignSOps03Tests(ITestOutputHelper output) => _output = output;

    public async Task InitializeAsync()
    {
        FlakyTargetHandler.Reset();
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());
        await using (var db = new CampaignTests.CampDb(
            new DbContextOptionsBuilder<CampaignTests.CampDb>().UseNpgsql(_postgres.GetConnectionString()).Options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);   // the poll's SQL log would drown the result lines
        builder.Configuration["ConnectionStrings:campdb"] = _postgres.GetConnectionString();
        builder.Configuration["ConnectionStrings:messaging"] = _rabbit.GetConnectionString();
        builder.Services.AddDbContext<CampaignTests.CampDb>(o => o.UseNpgsql(_postgres.GetConnectionString()));
        builder.Services.AddScoped<IGoldpathCampaignActionHandler<CampaignTests.CustomerTarget>, FlakyTargetHandler>();
        builder.AddGoldpathCampaign<HostApplicationBuilder, CampaignTests.CampDb>(campaign =>
        {
            // One slice outlasts the whole run, so there is no leader hand-over during it. "Within one leader tick"
            // is then a statement about the tick, not about the gap between two slices.
            campaign.LeadershipSlice = TimeSpan.FromMinutes(3);
            campaign.LeaderTick = LeaderTick;
            campaign.EnumerationBatchSize = 500;
            campaign.RetryBackoff = [TimeSpan.FromSeconds(1)];   // a failed call comes back soon after the resume
            campaign.RetryJitter = 0;
            campaign.AddCampaign<CampaignTests.CustomerTarget>("winback", c => c
                .MaxTargets(10_000)
                .Targets((services, _) => services.GetRequiredService<CampaignTests.CampDb>()
                    .Customers.AsNoTracking()
                    .OrderBy(x => x.Id)
                    .Select(x => new CampaignTests.CustomerTarget(x.Id, x.Email))
                    .AsAsyncEnumerable()));
        });
        builder.Services.WaitForTheBusOnStart();   // a publish right after StartAsync must find its queue bound
        builder.AddGoldpathMessaging(messaging =>
        {
            messaging.AddGoldpathCampaign<CampaignTests.CampDb>();
            messaging.UseRabbitMq();
            messaging.Options.Retry.RedeliveryIntervals.Clear();
        });
        builder.AddGoldpathJobs<HostApplicationBuilder, CampaignTests.CampDb>(jobs =>
        {
            jobs.ConnectionName = "campdb";
            jobs.SchedulerName = _fleet;
            jobs.AddGoldpathCampaignJobs<CampaignTests.CampDb>(pacerCron: "0/5 * * * * ?");
        });
        _host = builder.Build();
        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        QuartzProcessGlobals.Pin();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbit.DisposeAsync().AsTask());
    }

    private T Query<T>(Func<CampaignTests.CampDb, T> query)
    {
        using var scope = _host.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<CampaignTests.CampDb>());
    }

    [Fact]
    public async Task AFailingTargetSystem_SuspendsTheCampaignBeforeTheOperatorDoes_AndResumeFinishesEveryItemOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;

        Guid id;
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CampaignTests.CampDb>();
            db.Customers.AddRange(Enumerable.Range(1, Targets).Select(i => new CampaignTests.Customer
            {
                Id = i,
                Email = $"user{i}@example.test",
                LastOrderAt = DateTimeOffset.UtcNow.AddYears(-1),
            }));
            await db.SaveChangesAsync(token);

            var engine = scope.ServiceProvider.GetRequiredService<GoldpathCampaignEngine<CampaignTests.CampDb>>();
            var policy = new GoldpathCampaignPolicy(50, null, 10, null, null, "UTC")
            {
                MaxAttempts = 10,
                SuspendOnFailureRatio = Ratio,
                SuspendWindow = Window,
                SuspendMinSample = MinSample,
            };
            id = (await engine.CreateAsync(scope.ServiceProvider, "winback", "s-ops-03",
                new Dictionary<string, string>(), policy, tenant: null, actor: "it", token)).Id;
        }

        GoldpathCampaign Campaign() => Query(db => db.Set<GoldpathCampaign>().AsNoTracking().Single(c => c.Id == id));

        // 1. The target system flips to failing mid-run. The poll records the first instant it sees the window
        //    across the ratio over at least the minimum sample. No flush can be seen before it has committed, so
        //    this instant is at or after the flush that crossed.
        DateTimeOffset? crossingSeen = null;
        DateTimeOffset suspendedSeen;
        var states = new List<GoldpathCampaignState>();
        while (true)
        {
            var campaign = Campaign();
            states.Add(campaign.State);
            var now = DateTimeOffset.UtcNow;
            if (crossingSeen is null && campaign.WindowOutcomes >= MinSample
                && campaign.WindowFailures / (double)campaign.WindowOutcomes >= Ratio)
            {
                crossingSeen = now;
            }

            if (campaign.State == GoldpathCampaignState.Suspended)
            {
                suspendedSeen = now;
                crossingSeen ??= now;   // crossed and suspended between two polls
                break;
            }

            Assert.False(campaign.State is GoldpathCampaignState.Completed or GoldpathCampaignState.CompletedWithFailures,
                $"the campaign kept releasing into the failure and ended {campaign.State}: it was never suspended "
                + $"({FlakyTargetHandler.Calls.Count(c => !c.Ok)} failed calls)");
            await Task.Delay(20, token);
        }

        Assert.NotNull(FlakyTargetHandler.FlippedAt);
        Assert.Contains(GoldpathCampaignState.Running, states);

        // 2. Suspended by the pacer, with its reason, audited as system, within one leader tick of the crossing.
        var suspended = Campaign();
        var audit = Query(db => db.Set<GoldpathCampaignAudit>().AsNoTracking()
            .Where(a => a.CampaignId == id && a.Action == "suspend").ToList());
        var suspension = Assert.Single(audit);
        Assert.Equal("system", suspension.Actor);
        Assert.NotNull(suspended.SuspendedReason);
        Assert.Contains("TARGET_503", suspended.SuspendedReason, StringComparison.Ordinal);
        Assert.StartsWith("failure ratio ", suspended.SuspendedReason, StringComparison.Ordinal);
        var lag = suspension.At - crossingSeen.Value;
        _output.WriteLine($"S-OPS-03: flipped {FlakyTargetHandler.FlippedAt:O}, crossing seen {crossingSeen:O}, "
            + $"suspended by the tick of {suspension.At:O} (lag {lag.TotalMilliseconds:0} ms, tick {LeaderTick.TotalMilliseconds:0} ms); "
            + $"reason: {suspended.SuspendedReason}");
        Assert.True(lag <= LeaderTick + TickWorkAllowance,
            $"the suspension came {lag.TotalMilliseconds:0} ms after the crossing was visible; one tick is {LeaderTick.TotalMilliseconds:0} ms");

        // The admin detail tells the operator the same thing the row does, and the live ratio.
        using (var scope = _host.Services.CreateScope())
        {
            var admin = scope.ServiceProvider.GetRequiredService<GoldpathCampaignAdminService<CampaignTests.CampDb>>();
            var detail = await admin.GetAsync(id, token);
            Assert.NotNull(detail);
            Assert.Equal(nameof(GoldpathCampaignState.Suspended), detail.State);
            Assert.Equal(suspended.SuspendedReason, detail.SuspendedReason);
            Assert.NotNull(detail.FailureRatioNow);
            Assert.True(detail.FailureRatioNow >= Ratio, $"the live ratio {detail.FailureRatioNow} is below the threshold that suspended it");
        }

        // 3. Nothing is claimed while it is suspended. Messages the broker still holds reach their consumers, and
        //    the claim refuses them. The waiting retries are not re-released, and the release cursor does not move.
        var releasedAtSuspension = Campaign().ReleasedThrough;
        await Task.Delay(TimeSpan.FromSeconds(4), token);
        var resumeAt = DateTimeOffset.UtcNow;
        var claimedWhileSuspended = Query(db => db.Set<GoldpathCampaignItem>().AsNoTracking()
            .Where(i => i.CampaignId == id && i.ClaimedAt > suspendedSeen)
            .Select(i => new { i.Seq, i.ClaimedAt }).ToList());
        Assert.Empty(claimedWhileSuspended);
        Assert.Equal(GoldpathCampaignState.Suspended, Campaign().State);
        Assert.Equal(releasedAtSuspension, Campaign().ReleasedThrough);
        Assert.DoesNotContain(FlakyTargetHandler.Calls, c => c.At > suspendedSeen.AddSeconds(1) && c.At < resumeAt);

        // 4. The target system recovers; the operator resumes; every item succeeds exactly once.
        FlakyTargetHandler.Failing = false;
        using (var scope = _host.Services.CreateScope())
        {
            var admin = scope.ServiceProvider.GetRequiredService<GoldpathCampaignAdminService<CampaignTests.CampDb>>();
            var resumed = await admin.ResumeAsync(id, "operator", token);
            Assert.True(resumed.Ok, resumed.Message);
        }

        Assert.Null(Campaign().SuspendedReason);
        while (Campaign().State is not (GoldpathCampaignState.Completed or GoldpathCampaignState.CompletedWithFailures))
        {
            Assert.NotEqual(GoldpathCampaignState.Suspended, Campaign().State);   // the old failures do not suspend it again
            await Task.Delay(250, token);
        }

        Assert.Equal(GoldpathCampaignState.Completed, Campaign().State);
        var items = Query(db => db.Set<GoldpathCampaignItem>().AsNoTracking().Where(i => i.CampaignId == id)
            .Select(i => i.State).ToList());
        Assert.Equal(Targets, items.Count);
        Assert.All(items, state => Assert.Equal(GoldpathCampaignItemState.Succeeded, state));
        Assert.Equal(Targets, FlakyTargetHandler.Succeeded.Count);
        Assert.All(FlakyTargetHandler.Succeeded.Values, count => Assert.Equal(1, count));
        Assert.Equal(Targets, Campaign().SucceededCount);
        _output.WriteLine($"S-OPS-03: {FlakyTargetHandler.Calls.Count} calls, {FlakyTargetHandler.Calls.Count(c => !c.Ok)} failed; "
            + $"{Targets} items succeeded once each after the resume.");
    }
}
