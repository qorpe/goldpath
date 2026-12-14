using System.Diagnostics;
using System.Globalization;
using Goldpath.FileExchange.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace Goldpath.Tests.Integration;

/// <summary>
/// FileExchange's first benchmark table (GA gate G13 Part 2/4, #632; scripts/bench-fileexchange.sh →
/// packages/Goldpath.FileExchange/ops/fileexchange-benchmarks.md). The FileExchange RFC §6 names lag, quarantine depth and
/// reprocess counts as the rail's operational signals, and §7 the replay and quarantine-continues proofs; these facts put
/// the first numbers behind them. Everything runs through the public <see cref="GoldpathFileRailEngine"/> on
/// <see cref="GoldpathEfFileLedger{TContext}"/> over a real PostgreSQL, with one declared rail. Trait-gated: evidence, not
/// regression tests. No accepted RFC declares a FileExchange budget, so nothing here asserts a time; each fact asserts
/// only that the work it timed was the work it claims (every row applied, every replayed row skipped, the stated rows
/// quarantined and only they retried).
/// </summary>
[Trait("Category", "Bench")]
[Collection(FileExchangeBenchCollection.Name)]
public sealed class FileExchangeBenchTests : IAsyncLifetime
{
    /// <summary>Data rows per file (GOLDPATH_BENCH_FILEEXCHANGE_N overrides it for a quick local run).</summary>
    private static readonly int N = int.TryParse(
        Environment.GetEnvironmentVariable("GOLDPATH_BENCH_FILEEXCHANGE_N"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
        ? n
        : 10_000;

    /// <summary>Every 100th row names an account the reference data does not know yet: 1% of the file quarantines.</summary>
    private const int QuarantineEvery = 100;

    private const string Rail = "payments-daily";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly HashSet<string> _knownAccounts = new(StringComparer.Ordinal) { "ACC-OK" };
    private int _applied;
    private ServiceProvider _provider = null!;
    private GoldpathFileRailEngine _engine = null!;

    private sealed record Row(string Reference, string Account, decimal Amount);

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _provider = new ServiceCollection()
            .AddDbContext<EfFileLedgerFacts.LedgerDbContext>(b => b.UseNpgsql(_postgres.GetConnectionString()))
            .BuildServiceProvider(true);
        using (var scope = _provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EfFileLedgerFacts.LedgerDbContext>().Database.EnsureCreatedAsync();
        }

        // One declared rail: a header line, a parser, a row rule that reads reference data (so a row can quarantine today
        // and apply after the reference data is fixed, the reprocess the runbook describes), and a handler that counts.
        _engine = new GoldpathFileRailEngine(
            new GoldpathFileExchangeOptions().AddRail<Row>(Rail, rail => rail
                .Header(1)
                .ParseLine(line =>
                {
                    var parts = line.Split(';');
                    return new Row(parts[0], parts[1], decimal.Parse(parts[2], CultureInfo.InvariantCulture));
                })
                .ValidateRow(row => _knownAccounts.Contains(row.Account) ? null : "unknown account")
                .Handle((_, _) =>
                {
                    _applied++;
                    return Task.CompletedTask;
                })),
            new GoldpathEfFileLedger<EfFileLedgerFacts.LedgerDbContext>(_provider.GetRequiredService<IServiceScopeFactory>()),
            NullLogger<GoldpathFileRailEngine>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    /// <summary>A header and <see cref="N"/> data rows; with <paramref name="withUnknownAccounts"/>, every 100th names an unknown account.</summary>
    private static List<string> File(bool withUnknownAccounts)
    {
        var lines = new List<string>(N + 1) { "reference;account;amount" };
        for (var i = 1; i <= N; i++)
        {
            var account = withUnknownAccounts && i % QuarantineEvery == 0 ? $"ACC-NEW-{i}" : "ACC-OK";
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"PAY-{i};{account};{100 + (i % 997)}.50"));
        }

        return lines;
    }

    [Fact]
    public async Task Bench_a_clean_file_then_its_replay()
    {
        var file = File(withUnknownAccounts: false);

        var watch = Stopwatch.StartNew();
        var clean = await _engine.ProcessAsync(Rail, "payments-clean.csv", file);
        watch.Stop();
        Assert.Null(clean.FileRejectedReason);
        Assert.Equal(N, clean.Processed);
        Assert.Equal(N, _applied);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-FILEEXCHANGE clean rows={N} seconds={watch.Elapsed.TotalSeconds:F1} rows-per-second={N / watch.Elapsed.TotalSeconds:F0} ms-per-row={watch.Elapsed.TotalMilliseconds / N:F2} processed={clean.Processed}"));

        // The measured path is the guarded one: the replay applies nothing because the ledger answers every line as
        // already processed (with its content hash). With that check bypassed, this fact fails on the next two asserts.
        watch.Restart();
        var replay = await _engine.ProcessAsync(Rail, "payments-clean.csv", file);
        watch.Stop();
        Assert.Equal(0, replay.Processed);
        Assert.Equal(N, replay.SkippedAsDuplicate);
        Assert.Equal(N, _applied);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-FILEEXCHANGE replay rows={N} seconds={watch.Elapsed.TotalSeconds:F1} rows-per-second={N / watch.Elapsed.TotalSeconds:F0} applied={replay.Processed} skipped={replay.SkippedAsDuplicate}"));
    }

    [Fact]
    public async Task Bench_a_file_with_one_percent_quarantined_then_its_reprocess_after_the_fix()
    {
        var file = File(withUnknownAccounts: true);
        var expected = N / QuarantineEvery;

        var watch = Stopwatch.StartNew();
        var first = await _engine.ProcessAsync(Rail, "payments-mixed.csv", file);
        watch.Stop();
        Assert.Null(first.FileRejectedReason);
        Assert.Equal(expected, first.Quarantined.Count);
        Assert.Equal(N - expected, first.Processed);   // the batch continued past every quarantined row
        Assert.Equal(expected, await QuarantineDepthAsync("payments-mixed.csv"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-FILEEXCHANGE quarantine rows={N} quarantined={first.Quarantined.Count} applied={first.Processed} seconds={watch.Elapsed.TotalSeconds:F1} rows-per-second={N / watch.Elapsed.TotalSeconds:F0}"));

        // The fix: the reference data learns the accounts. The same file again retries only what quarantined.
        foreach (var row in first.Quarantined)
        {
            _knownAccounts.Add(file[row.Line - 1].Split(';')[1]);
        }

        watch.Restart();
        var reprocess = await _engine.ProcessAsync(Rail, "payments-mixed.csv", file);
        watch.Stop();
        Assert.Equal(expected, reprocess.Processed);
        Assert.Equal(N - expected, reprocess.SkippedAsDuplicate);
        Assert.Empty(reprocess.Quarantined);
        Assert.Equal(0, await QuarantineDepthAsync("payments-mixed.csv"));
        Assert.Equal(N, _applied);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH-FILEEXCHANGE reprocess rows={N} retried={reprocess.Processed} skipped={reprocess.SkippedAsDuplicate} quarantine-depth-after=0 seconds={watch.Elapsed.TotalSeconds:F1}"));
    }

    /// <summary>The quarantine depth the runbook watches, read from the ledger's table.</summary>
    private async Task<int> QuarantineDepthAsync(string file)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<EfFileLedgerFacts.LedgerDbContext>()
            .Set<GoldpathFileQuarantineRow>().CountAsync(q => q.Rail == Rail && q.File == file);
    }
}

/// <summary>
/// Runs <see cref="FileExchangeBenchTests"/> alone, like <see cref="ApprovalsBenchCollection"/>: the monthly
/// <c>bench.yml</c> runs every <c>Category=Bench</c> class in one process, and a table measured beside another bench's
/// load would not be this module's number.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FileExchangeBenchCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "fileexchange-bench";
}
