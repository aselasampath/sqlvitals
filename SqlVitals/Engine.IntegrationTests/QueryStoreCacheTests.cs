using Microsoft.Data.SqlClient;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>
/// Query Store through the cache (#259), against a real server: the reads the cache makes on their
/// own, a merged Over Time and query details that match a full read for the intervals that had
/// ended, query text and plans kept by id, and QUERY_STORE CLEAR seen by the newest kept interval
/// going. SqlVitalsIT's intervals are a minute long, so a test waits at most about a minute for one to end.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class QueryStoreCacheTests(SqlServerFixture server) : IDisposable
{
    private static readonly Guid Connection = Guid.Parse("8c1f4a27-3e6b-4d90-a2f5-1b7e9c0d3a04");
    private static readonly QueryStorePeriod Period = QueryStorePeriod.Last24Hours;
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Utc = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Directory.CreateTempSubdirectory("SqlVitalsQueryStoreCache").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* still open */ }
    }

    private ResultCache NewCache() =>
        new(new ResultCacheStore(Path.Combine(_folder, $"{Guid.NewGuid():N}.db"), new PlainProtector()), () => new CacheSettings(QueryText: QueryTextStorage.Full));

    // A session's repositories, as the app's repository factory makes them.
    private static IWaitStatsRepository Session(SqlTarget target, ResultCache cache) =>
        new WaitStatsRepository(target, new ServerCapabilitiesCache(), new RepositoryDecorators(
            QueryStore: queryStore => new CachingQueryStoreRepository(queryStore, cache, Connection)));

    [SqlServerFact]
    [Covers(nameof(IQueryStoreRepository.GetQueryStoreCacheStateAsync), nameof(IQueryStoreRepository.GetQueryStoreIntervalTotalsAsync),
            nameof(IQueryStoreRepository.GetQueryStoreQueryTextAsync), nameof(IQueryStoreRepository.GetQueryStoreQueryPlansAsync),
            nameof(IQueryStoreRepository.GetQueryStoreQueryIntervalsAsync), nameof(IQueryStoreRepository.GetQueryStorePlanIdentityAsync))]
    public async Task TheCachesOwnReads_SayWhatTheyShould()
    {
        var repo = server.NewRepository();
        await WaitForAnEndedIntervalAsync(repo);
        var top = (await repo.GetQueryStoreTopQueriesAsync(Period, QueryStoreMetric.Executions, QueryStoreStatistic.Total, top: 1)).Rows[0];

        var state = await repo.GetQueryStoreCacheStateAsync(top.QueryId, null);
        Assert.Equal("READ_WRITE", state.ActualState);
        Assert.Equal(1, state.IntervalLengthMinutes);
        Assert.Null(state.IntervalFound);
        Assert.NotNull(state.QueryTextId);
        Assert.StartsWith("0x", state.TextHandle, StringComparison.Ordinal);
        Assert.InRange(state.ServerNowUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(top.QueryText, await repo.GetQueryStoreQueryTextAsync(state.QueryTextId!.Value));
        Assert.Null((await repo.GetQueryStoreCacheStateAsync(-1, null)).QueryTextId);

        // Each interval's totals, summed per slot, are Over Time's.
        var intervals = await repo.GetQueryStoreIntervalTotalsAsync(Period);
        Assert.Null(intervals.Unavailable);
        var ended = intervals.Rows.Where(i => i.EndUtc <= state.ServerNowUtc).ToList();
        Assert.NotEmpty(ended);
        Assert.All(intervals.Rows, i => Assert.Equal(Minute, i.EndUtc - i.StartUtc));
        var newest = ended.Max(i => i.StartUtc);
        Assert.True((await repo.GetQueryStoreCacheStateAsync(null, newest)).IntervalFound);
        Assert.False((await repo.GetQueryStoreCacheStateAsync(null, newest.AddSeconds(17))).IntervalFound);

        var overTime = await repo.GetQueryStoreOverTimeAsync(Period, TimeSpan.FromHours(1), Utc);
        var before = state.ServerNowUtc - Minute;
        AssertSameSlots(overTime.Rows, CachingQueryStoreRepository.Slots(intervals.Rows, TimeSpan.FromHours(1), Utc), before, hourly: true);

        var plans = await repo.GetQueryStoreQueryPlansAsync(top.QueryId);
        Assert.NotEmpty(plans);
        var queryIntervals = await repo.GetQueryStoreQueryIntervalsAsync(top.QueryId, Period);
        Assert.NotEmpty(queryIntervals);
        Assert.All(queryIntervals, i => Assert.Equal(i.StartUtc + Minute, i.EndUtc));

        Assert.NotNull(await repo.GetQueryStorePlanIdentityAsync(plans[0].PlanId));
        Assert.Null(await repo.GetQueryStorePlanIdentityAsync(-1));
    }

    [SqlServerFact]
    public async Task MergedResults_MatchAFullRead_ForTheIntervalsThatHadEnded()
    {
        var plain = server.NewRepository();
        await WaitForAnEndedIntervalAsync(plain);
        var cache = NewCache();
        var top = (await plain.GetQueryStoreTopQueriesAsync(Period, QueryStoreMetric.Executions, QueryStoreStatistic.Total, top: 1)).Rows[0];

        using (var first = CacheScope.Begin(live: false))
        {
            await Session(server.Target, cache).GetQueryStoreOverTimeAsync(Period, Minute, Utc);
            await Session(server.Target, cache).GetQueryStoreQueryDetailsAsync(top.QueryId, Period);
            Assert.All(first.Summary.Reads.Where(r => r.Kind != CacheKind.QueryStoreText), r => Assert.Equal(CacheSource.Live, r.Source));
        }
        await server.RunProceduresAsync(5);
        await Task.Delay(TimeSpan.FromSeconds(2));

        using var second = CacheScope.Begin(live: false);
        var state   = await plain.GetQueryStoreCacheStateAsync(null, null);
        var merged  = await Session(server.Target, cache).GetQueryStoreOverTimeAsync(Period, Minute, Utc);
        var details = await Session(server.Target, cache).GetQueryStoreQueryDetailsAsync(top.QueryId, Period);
        var full        = await plain.GetQueryStoreOverTimeAsync(Period, Minute, Utc);
        var fullDetails = await plain.GetQueryStoreQueryDetailsAsync(top.QueryId, Period);

        var over = second.Summary.Reads.Single(r => r.Kind == CacheKind.QueryStoreIntervals);
        Assert.Equal(CacheSource.Partly, over.Source);
        Assert.NotNull(over.CachedThroughUtc);
        // What we and the procedures ran since lands in the interval open now: compare those that had ended.
        var before = state.ServerNowUtc - Minute;
        AssertSameSlots(full.Rows, merged.Rows, before, hourly: false);
        Assert.Equal(fullDetails.Query, details.Query);
        Assert.Equal(fullDetails.Plans, details.Plans);
        Assert.Equal(fullDetails.Intervals.Where(i => i.StartUtc < before).Select(Rounded),
                     details.Intervals.Where(i => i.StartUtc < before).Select(Rounded));

        // A plan, kept by id, is the server's.
        var planId = fullDetails.Plans[0].PlanId;
        var plan = await plain.GetQueryStorePlanAsync(planId);
        Assert.Equal(plan, await Session(server.Target, cache).GetQueryStorePlanAsync(planId));
        using var third = CacheScope.Begin(live: false);
        Assert.Equal(plan, await Session(server.Target, cache).GetQueryStorePlanAsync(planId));
        Assert.Equal(CacheSource.Verified, Assert.Single(third.Summary.Reads).Source);
    }

    [SqlServerFact]
    public async Task ClearingQueryStore_DeletesTheNewestKeptInterval_SoNothingKeptIsUsed()
    {
        const string name = "SqlVitalsITClear";
        var admin = new SqlConnectionStringBuilder(server.Target.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var target = server.Target with { ConnectionString = new SqlConnectionStringBuilder(admin) { InitialCatalog = name }.ConnectionString };
        await ExecuteAsync(admin,
            $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name}; END; " +
            $"CREATE DATABASE {name};");
        try
        {
            await ExecuteAsync(admin, $"ALTER DATABASE {name} SET QUERY_STORE = ON; " +
                                      $"ALTER DATABASE {name} SET QUERY_STORE (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL, INTERVAL_LENGTH_MINUTES = 1);");
            await ExecuteAsync(target.ConnectionString, "CREATE TABLE dbo.Work (Id int NOT NULL); INSERT dbo.Work VALUES (1), (2), (3);");
            await ExecuteAsync(target.ConnectionString, Work);
            var plain = new WaitStatsRepository(target);
            await WaitForAnEndedIntervalAsync(plain);

            var cache = NewCache();
            await Session(target, cache).GetQueryStoreOverTimeAsync(Period, Minute, Utc);
            var kept = cache.Store.Get<ClosedIntervals<QueryStoreIntervalTotals>>(new CacheKey(Connection, CacheKind.QueryStoreIntervals));
            Assert.NotNull(kept?.Value.NewestStartUtc);
            Assert.True((await plain.GetQueryStoreCacheStateAsync(null, kept!.Value.NewestStartUtc)).IntervalFound);

            await ExecuteAsync(admin, $"ALTER DATABASE {name} SET QUERY_STORE CLEAR;");
            await ExecuteAsync(target.ConnectionString, Work);

            Assert.False((await plain.GetQueryStoreCacheStateAsync(null, kept.Value.NewestStartUtc)).IntervalFound,
                         await server.DescribeAsync("SELECT COUNT(*) AS Intervals FROM " + name + ".sys.query_store_runtime_stats_interval"));
            using var scope = CacheScope.Begin(live: false);
            var after = await Session(target, cache).GetQueryStoreOverTimeAsync(Period, Minute, Utc);
            Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
            Assert.DoesNotContain(after.Rows, s => s.StartUtc <= kept.Value.NewestStartUtc);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync(admin, $"ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name};");
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    // A query Query Store records in the scratch database.
    private const string Work = "SELECT COUNT(*) FROM dbo.Work WHERE Id > 1;";

    // Until an interval with work in it has ended, so there is something to keep: a minute at most.
    private static async Task WaitForAnEndedIntervalAsync(IQueryStoreRepository repo)
    {
        for (var tries = 0; tries < 50; tries++)
        {
            var now = (await repo.GetQueryStoreCacheStateAsync(null, null)).ServerNowUtc;
            if ((await repo.GetQueryStoreIntervalTotalsAsync(Period)).Rows.Any(i => i.EndUtc <= now))
                return;
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        Assert.Fail("No Query Store interval with work in it ended within 100 seconds.");
    }

    // The slots that started before `before` are the same; sums in another order may differ in the last bits.
    private static void AssertSameSlots(IReadOnlyList<QueryStoreSlot> expected, IReadOnlyList<QueryStoreSlot> actual, DateTime before, bool hourly)
    {
        var cut = hourly ? new DateTime(before.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc) : before;
        var e = expected.Where(s => s.StartUtc < cut).ToList();
        var a = actual.Where(s => s.StartUtc < cut).ToList();
        Assert.Equal(e.Select(s => s.StartUtc), a.Select(s => s.StartUtc));
        foreach (var (x, y) in e.Zip(a))
        {
            Assert.Equal(x.Totals.Executions, y.Totals.Executions);
            Assert.Equal(x.Totals.CpuUs, y.Totals.CpuUs, 6);
            Assert.Equal(x.Totals.DurationUs, y.Totals.DurationUs, 6);
            Assert.Equal(x.Totals.LogicalReads, y.Totals.LogicalReads, 6);
        }
    }

    private static (DateTime, long, long, double) Rounded(QueryStorePlanInterval i) =>
        (i.StartUtc, i.PlanId, i.Totals.Executions, Math.Round(i.Totals.DurationUs, 3));

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var command = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    // The payload as it is, so this test is about the server, not DPAPI (which CI's Linux lacks).
    private sealed class PlainProtector : IPayloadProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] encrypted) => encrypted;
    }
}
