using System.IO.Compression;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>
/// Query Store through the cache (#259): Over Time and a query's details keep the intervals that
/// had ended and read only those since; the merged result is what a full read gives on the same
/// data; QUERY_STORE CLEAR, a new interval length and a restore drop what was kept; query text and
/// plans are kept by id, and never when the privacy settings say not to.
/// </summary>
public sealed class CachingQueryStoreRepositoryTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("4b8e2f61-0c3a-4d7e-9b15-7a2c6e0d9f01");
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Hourly = TimeSpan.FromHours(1);
    private static readonly DateTimeOffset Utc = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string SecretText = "SELECT * FROM dbo.Payroll WHERE Ssn = '078-05-1120'";
    private const string PlanXml = "<ShowPlanXML><ParameterList><ColumnReference ParameterCompiledValue=\"'078-05-1120'\"/></ParameterList></ShowPlanXML>";

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Start);
    private CacheSettings _settings = new(QueryText: QueryTextStorage.Full);
    private readonly ResultCache _cache;
    private readonly FakeQueryStore _server;

    public CachingQueryStoreRepositoryTests()
    {
        _cache  = new ResultCache(_files.Store(time: _time), () => _settings, _time);
        _server = new FakeQueryStore(_time);
        // Eight days of work: two queries every 20 minutes, a third every hour.
        Work(TimeSpan.FromDays(8) + TimeSpan.FromMinutes(30));
    }

    public void Dispose() => _files.Dispose();

    // A new session's repository over the same cache.db.
    private CachingQueryStoreRepository Session() => new(_server, _cache, Sales);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // Moves the clock on, the workload running as it goes.
    private void Work(TimeSpan by)
    {
        var end = Now + by;
        while (Now < end)
        {
            var step = TimeSpan.FromMinutes(Math.Min(20, (end - Now).TotalMinutes));
            _time.Advance(step);
            var n = (long)(Now - Start.UtcDateTime).TotalMinutes;
            _server.Run(1, 11, cpu: 100 + n % 7);
            _server.Run(2, 21 + n % 2, cpu: 40 + n % 5);
            if (Now.Minute == 0)
                _server.Run(3, 31, cpu: 900);
        }
    }

    private static Task<QueryStoreRows<QueryStoreSlot>> OverTime(CachingQueryStoreRepository repo, QueryStorePeriod period) =>
        repo.GetQueryStoreOverTimeAsync(period, SlotFor(period), Utc);

    private static TimeSpan SlotFor(QueryStorePeriod period) => QueryStoreTimeSlots.SlotLength(period.Length, 60);

    // ── The acceptance criteria ───────────────────────────────────────────

    [Fact]
    public async Task Opening7DaysASecondTime_ReadsOnlyTheIntervalsSinceTheLastLoad()
    {
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        Work(TimeSpan.FromHours(2));

        using var scope = CacheScope.Begin(live: false);
        await OverTime(Session(), QueryStorePeriod.Last7Days);

        // The first read (at 00:30): the whole period. The second: since 23:30, one interval length
        // before the first read, so the interval open then (00:00) and any that started after are read again.
        Assert.Equal(2, _server.IntervalReads.Count);
        Assert.Equal((QueryStorePeriodKind.Since, Now.AddHours(-2).AddDays(-7)), (_server.IntervalReads[0].Kind, _server.IntervalReads[0].FromUtc));
        var since = _server.IntervalReads[1];
        Assert.Equal(QueryStorePeriodKind.Since, since.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc) - TimeSpan.FromMinutes(30), since.FromUtc);
        Assert.Equal(0, _server.OverTimeReads);

        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheKind.QueryStoreIntervals, CacheSource.Partly), (read.Kind, read.Source));
        Assert.Equal(since.FromUtc, read.CachedThroughUtc);
        Assert.Equal(CacheSummaryKind.PartlyCached, scope.Summary.Kind);
        Assert.Equal(Now, scope.Summary.LiveUtc);
    }

    [Fact]
    public async Task MergedResults_MatchAFullReadOfTheSameData()
    {
        var periods = new[]
        {
            QueryStorePeriod.LastHour, QueryStorePeriod.Last24Hours, QueryStorePeriod.Last7Days, QueryStorePeriod.Last30Days,
            QueryStorePeriod.Custom(Start.UtcDateTime.AddDays(2).AddMinutes(10), Start.UtcDateTime.AddDays(5)),
        };
        // Steps that land inside an interval, on its edge, and days later.
        foreach (var step in new[] { 17, 43, 60, 5, 300, 1440, 1, 59, 2880, 90 })
        {
            Work(TimeSpan.FromMinutes(step));
            foreach (var period in periods)
            {
                var merged = await OverTime(Session(), period);
                var full   = await _server.GetQueryStoreOverTimeAsync(period, SlotFor(period), Utc);
                Assert.Equal(full.Rows, merged.Rows);

                foreach (var query in new long[] { 1, 2, 3 })
                {
                    var details = await Session().GetQueryStoreQueryDetailsAsync(query, period);
                    var expected = await _server.GetQueryStoreQueryDetailsAsync(query, period);
                    Assert.Equal(expected.Query, details.Query);
                    Assert.Equal(expected.Intervals, details.Intervals);
                    Assert.Equal(expected.Plans, details.Plans);
                }
            }
        }
        // The long periods were never read whole: only what started since, or before what was kept.
        // A short one is, when it starts after the newest interval kept.
        Assert.DoesNotContain(_server.IntervalReadsAt, r => r.Period.Kind == QueryStorePeriodKind.Since && r.At - r.Period.FromUtc >= TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task TheIntervalOpenWhenRead_IsReadAgain_SoWorkRecordedInItLaterIsCounted()
    {
        await OverTime(Session(), QueryStorePeriod.Last24Hours);
        // More work in the interval that was open, before it ends.
        _time.Advance(TimeSpan.FromMinutes(15));
        _server.Run(1, 11, cpu: 5_000);

        var merged = await OverTime(Session(), QueryStorePeriod.Last24Hours);

        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last24Hours, Hourly, Utc)).Rows, merged.Rows);
        Assert.Contains(merged.Rows, s => s.Totals.CpuUs >= 5_000);
    }

    public static TheoryData<string> Invalidations => new() { "clear", "interval length", "restore" };

    [Theory]
    [MemberData(nameof(Invalidations))]
    public async Task ClearingQueryStore_ChangingTheIntervalLength_OrARestore_ReadsTheWholePeriodAgain(string change)
    {
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last7Days);
        switch (change)
        {
            case "clear":           _server.Clear(); break;
            case "interval length": _server.IntervalMinutes = 15; break;
            default:                _server.Created = _server.Created.AddYears(1); break;
        }
        Work(TimeSpan.FromHours(3));

        using var scope = CacheScope.Begin(live: false);
        var merged  = await OverTime(Session(), QueryStorePeriod.Last7Days);
        var details = await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last7Days);

        Assert.True(Whole(_server.IntervalReads[^1], TimeSpan.FromDays(7)));
        Assert.True(Whole(_server.QueryIntervalReads[^1], TimeSpan.FromDays(7)));
        Assert.All(scope.Summary.Reads.Where(r => r.Kind != CacheKind.QueryStoreText), r => Assert.Equal(CacheSource.Live, r.Source));
        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last7Days, Hourly, Utc)).Rows, merged.Rows);
        Assert.Equal((await _server.GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last7Days)).Intervals, details.Intervals);
    }

    [Fact]
    public async Task Refresh_ReadsTheWholePeriodAgain()
    {
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        Work(TimeSpan.FromHours(1));

        using (var live = CacheScope.Begin(live: true))
        {
            await OverTime(Session(), QueryStorePeriod.Last7Days);
            Assert.Equal(CacheSource.Live, Assert.Single(live.Summary.Reads).Source);
        }
        Assert.True(Whole(_server.IntervalReads[^1], TimeSpan.FromDays(7)));

        // What it read replaced what was kept: the next read starts after it.
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        Assert.Equal(QueryStorePeriodKind.Since, _server.IntervalReads[^1].Kind);
    }

    [Fact]
    public async Task AnIntervalStartingWhileTheStateIsRead_IsntKeptAsIfNothingRanInIt()
    {
        // The period's start on the state's clock falls 100 ms before an interval starts (01:00 a
        // week ago), and the server's clock moves on 200 ms before the intervals are read.
        _time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromMilliseconds(100));
        _server.LagAfterState = TimeSpan.FromMilliseconds(200);
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        _server.LagAfterState = TimeSpan.Zero;
        Work(TimeSpan.FromHours(1));

        var merged = await OverTime(Session(), QueryStorePeriod.Last30Days);

        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last30Days, SlotFor(QueryStorePeriod.Last30Days), Utc)).Rows, merged.Rows);
    }

    [Fact]
    public async Task RefreshingAShorterPeriod_KeepsTheLongerSpanKept()
    {
        await OverTime(Session(), QueryStorePeriod.Last30Days);
        Work(TimeSpan.FromHours(1));
        using (CacheScope.Begin(live: true))
            await OverTime(Session(), QueryStorePeriod.Last24Hours);
        var reads = _server.IntervalReads.Count;

        var merged = await OverTime(Session(), QueryStorePeriod.Last30Days);

        // Only what started since the Refresh: the 30 days kept before it are still kept.
        var since = Assert.Single(_server.IntervalReads.Skip(reads));
        Assert.Equal(QueryStorePeriodKind.Since, since.Kind);
        Assert.True(Now - since.FromUtc <= TimeSpan.FromHours(1), $"read since {since.FromUtc:O}");
        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last30Days, SlotFor(QueryStorePeriod.Last30Days), Utc)).Rows, merged.Rows);
    }

    [Fact]
    public async Task APlanRemovedFromAQuery_ReadsItsIntervalsAgain()
    {
        await Session().GetQueryStoreQueryDetailsAsync(2, QueryStorePeriod.Last7Days);
        // sp_query_store_remove_plan: the plan goes, and its runtime stats with it.
        _server.Runs.RemoveAll(r => r.PlanId == 21);

        var details = await Session().GetQueryStoreQueryDetailsAsync(2, QueryStorePeriod.Last7Days);

        Assert.True(Whole(_server.QueryIntervalReads[^1], TimeSpan.FromDays(7)));
        Assert.Equal((await _server.GetQueryStoreQueryDetailsAsync(2, QueryStorePeriod.Last7Days)).Intervals, details.Intervals);
        Assert.DoesNotContain(details.Intervals, i => i.PlanId == 21);
    }

    [Fact]
    public async Task QueryTextAndPlans_AreReusedById()
    {
        await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        await Session().GetQueryStorePlanAsync(11);

        var details = await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        var plan    = await Session().GetQueryStorePlanAsync(11);

        Assert.Equal(SecretText, details.Query!.QueryText);
        Assert.Equal(PlanXml, plan);
        Assert.Equal((1, 1), (_server.TextReads, _server.PlanReads));
        // Each is checked against its identity, which costs one cheap query.
        Assert.Equal(2, _server.PlanIdentityReads);
    }

    [Fact]
    public async Task APlanQueryStoreNoLongerHas_IsRemovedFromTheCache()
    {
        await Session().GetQueryStorePlanAsync(11);
        var key = new CacheKey(Sales, CacheKind.QueryStorePlan, "11");
        Assert.NotNull(_cache.Store.Get<string>(key));

        _server.Plans.Remove(11);

        Assert.Null(await Session().GetQueryStorePlanAsync(11));
        Assert.Null(_cache.Store.Get<string>(key));
        Assert.Equal(1, _server.PlanReads);
    }

    [Fact]
    public async Task APlanIdGivenToAnotherPlan_IsReadAgain()
    {
        await Session().GetQueryStorePlanAsync(11);
        _server.Plans[11] = ("5|2025-03-14|9|0xBEEF|2026-12-01", "<ShowPlanXML>another</ShowPlanXML>");

        Assert.Equal("<ShowPlanXML>another</ShowPlanXML>", await Session().GetQueryStorePlanAsync(11));
        Assert.Equal(2, _server.PlanReads);
    }

    [Fact]
    public async Task AQueryQueryStoreNoLongerHas_IsRemovedFromTheCache()
    {
        await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        var key = new CacheKey(Sales, CacheKind.QueryStoreQueryIntervals, "1");
        Assert.NotNull(_cache.Store.Get<ClosedIntervals<QueryStorePlanInterval>>(key));

        _server.Queries.Remove(1);
        var details = await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);

        Assert.Null(details.Query);
        Assert.Null(_cache.Store.Get<ClosedIntervals<QueryStorePlanInterval>>(key));
    }

    [Theory]
    [InlineData(QueryTextStorage.WithoutLiterals, true)]
    [InlineData(QueryTextStorage.Off, true)]
    [InlineData(QueryTextStorage.Full, false)]
    public async Task WithoutFullQueryText_OrSensitiveCachingOff_NoPlanXmlOrRawQueryTextIsWritten(QueryTextStorage text, bool sensitive)
    {
        _settings = new CacheSettings(CacheSensitive: sensitive, QueryText: text);
        var cache = new ResultCache(_files.Store(new PlainProtector(), _time), () => _settings, _time);
        var repo  = new CachingQueryStoreRepository(_server, cache, Sales);

        await repo.GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        await repo.GetQueryStorePlanAsync(11);
        await repo.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last24Hours, Hourly, Utc);

        var file = CacheFileText();
        Assert.DoesNotContain("Payroll", file, StringComparison.Ordinal);
        Assert.DoesNotContain("078-05-1120", file, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowPlanXML", file, StringComparison.Ordinal);
        // The intervals are numbers only, so they are kept.
        Assert.Contains("CpuUs", file, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithFullQueryText_TheTextAndThePlanAreKept()
    {
        var cache = new ResultCache(_files.Store(new PlainProtector(), _time), () => _settings, _time);
        var repo  = new CachingQueryStoreRepository(_server, cache, Sales);

        await repo.GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        await repo.GetQueryStorePlanAsync(11);

        var file = CacheFileText();
        Assert.Contains("Payroll", file, StringComparison.Ordinal);
        Assert.Contains("ShowPlanXML", file, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepingQueryTextLessFully_DropsTheTextAndPlans_ButNotTheIntervals()
    {
        await OverTime(Session(), QueryStorePeriod.Last24Hours);
        await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last24Hours);
        await Session().GetQueryStorePlanAsync(11);
        var before = _settings;
        _settings = before with { QueryText = QueryTextStorage.WithoutLiterals };

        _cache.ApplySettings(before, _settings);

        Assert.Null(_cache.Store.Get<string>(new CacheKey(Sales, CacheKind.QueryStoreText, "101")));
        Assert.Null(_cache.Store.Get<string>(new CacheKey(Sales, CacheKind.QueryStorePlan, "11")));
        Assert.NotNull(_cache.Store.Get<ClosedIntervals<QueryStoreIntervalTotals>>(new CacheKey(Sales, CacheKind.QueryStoreIntervals)));
        Assert.NotNull(_cache.Store.Get<ClosedIntervals<QueryStorePlanInterval>>(new CacheKey(Sales, CacheKind.QueryStoreQueryIntervals, "1")));
    }

    [Theory]
    [InlineData(QueryTextStorage.Full, true, true)]
    [InlineData(QueryTextStorage.WithoutLiterals, true, false)]
    [InlineData(QueryTextStorage.Off, true, false)]
    [InlineData(QueryTextStorage.Full, false, false)]
    public void RawQueryText_IsCachedOnlyWhenQueryTextIsKeptInFull(QueryTextStorage text, bool sensitive, bool allowed)
    {
        var settings = new CacheSettings(CacheSensitive: sensitive, QueryText: text);
        Assert.Equal(allowed, settings.Allows(CacheKind.QueryStoreText));
        Assert.Equal(allowed, settings.Allows(CacheKind.QueryStorePlan));
        Assert.True(settings.Allows(CacheKind.QueryStoreIntervals));
    }

    // ── Merging ───────────────────────────────────────────────────────────

    [Fact]
    public async Task APeriodWithinWhatIsKept_IsServedFromTheCache_CheckedAgainstTheServer()
    {
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        var custom = QueryStorePeriod.Custom(Start.UtcDateTime.AddDays(3), Start.UtcDateTime.AddDays(4));

        using var scope = CacheScope.Begin(live: false);
        var merged = await OverTime(Session(), custom);

        Assert.Single(_server.IntervalReads);
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal(CacheSource.Verified, read.Source);
        // Nothing was read live, so the chip has no "the rest read live" to say.
        Assert.Null(read.CachedThroughUtc);
        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(custom, Hourly, Utc)).Rows, merged.Rows);
    }

    [Fact]
    public async Task ALongerPeriod_ReadsOnlyWhatIsntKept_BeforeAndAfter()
    {
        await OverTime(Session(), QueryStorePeriod.Last24Hours);
        var first = Now;
        Work(TimeSpan.FromHours(2));

        var merged = await OverTime(Session(), QueryStorePeriod.Last7Days);

        Assert.Equal(3, _server.IntervalReads.Count);
        Assert.Equal((Now - TimeSpan.FromDays(7), first - TimeSpan.FromDays(1)), (_server.IntervalReads[1].FromUtc, _server.IntervalReads[1].ToUtc));
        Assert.Equal(QueryStorePeriodKind.Since, _server.IntervalReads[2].Kind);
        Assert.Equal((await _server.GetQueryStoreOverTimeAsync(QueryStorePeriod.Last7Days, Hourly, Utc)).Rows, merged.Rows);
    }

    [Fact]
    public async Task WhenQueryStoresStateCantBeRead_OverTimeIsReadAsWithoutTheCache()
    {
        await OverTime(Session(), QueryStorePeriod.Last7Days);
        _server.StateFails = new WaitStatsException("QueryStoreRepository", "GetQueryStoreCacheStateAsync",
            new InvalidOperationException("Invalid object name"), SqlFailure.Classify(208, "Invalid object name"));

        using var scope = CacheScope.Begin(live: false);
        await OverTime(Session(), QueryStorePeriod.Last7Days);

        Assert.Equal(1, _server.OverTimeReads);
        Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
    }

    [Fact]
    public async Task WithTheCacheOff_TheServerIsReadAsBefore()
    {
        _settings = new CacheSettings(Enabled: false);

        await OverTime(Session(), QueryStorePeriod.Last7Days);
        await Session().GetQueryStoreQueryDetailsAsync(1, QueryStorePeriod.Last7Days);
        await Session().GetQueryStorePlanAsync(11);

        Assert.Equal((1, 1, 1, 0, 0), (_server.OverTimeReads, _server.DetailsReads, _server.PlanReads, _server.StateReads, _server.PlanIdentityReads));
        Assert.False(File.Exists(_files.CachePath));
    }

    [Fact]
    public void Slots_SumEachIntervalIntoTheSlotItsStartFallsIn()
    {
        var totals = new QueryStoreTotals(1, 10, 20, 0, 0, 0, 0, 0, 0, 0);
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var slots = CachingQueryStoreRepository.Slots(
            [new(at, at.AddHours(1), totals), new(at.AddHours(5), at.AddHours(6), totals), new(at.AddDays(1).AddHours(2), at.AddDays(1).AddHours(3), totals)],
            TimeSpan.FromDays(1), Utc);

        Assert.Equal([new QueryStoreSlot(at, totals.Add(totals)), new QueryStoreSlot(at.AddDays(1), totals)], slots);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    // A read of a whole preset of this length, from the server's now: what isn't merged with anything kept.
    private bool Whole(QueryStorePeriod read, TimeSpan length) => read.Kind == QueryStorePeriodKind.Since && read.FromUtc == Now - length;

    // Every payload in cache.db, decompressed, and the file itself: what a scan of the file finds.
    private string CacheFileText()
    {
        var text = new StringBuilder(Encoding.UTF8.GetString(File.ReadAllBytes(_files.CachePath)));
        using var conn = new SqliteConnection($"Data Source={_files.CachePath};Pooling=False");
        conn.Open();
        foreach (var payload in conn.Query<byte[]>("SELECT payload FROM entries;"))
        {
            using var gzip = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            text.Append(reader.ReadToEnd());
        }
        return text.ToString();
    }

    // The payload as it is, so the scan sees what would be there without DPAPI.
    private sealed class PlainProtector : IPayloadProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] encrypted) => encrypted;
    }

    private sealed record Run(DateTime Start, DateTime End, long QueryId, long PlanId, QueryStoreTotals Totals);

    /// <summary>
    /// A Query Store as the SQL reads it: executions recorded in the interval open when they end,
    /// each read counting the intervals whose start falls in the period, on the server's clock.
    /// </summary>
    private sealed class FakeQueryStore(ManualTime time) : IQueryStoreRepository
    {
        public int IntervalMinutes { get; set; } = 60;
        public DateTime Created { get; set; } = new(2025, 3, 14, 9, 30, 0);
        public List<Run> Runs { get; } = [];
        public Dictionary<long, (long TextId, string Handle)> Queries { get; } = new() { [1] = (101, "0x01"), [2] = (102, "0x02"), [3] = (103, "0x03") };
        public Dictionary<long, string> Texts { get; } = new() { [101] = SecretText, [102] = "SELECT 2", [103] = "SELECT 3" };
        public Dictionary<long, (string Identity, string Xml)> Plans { get; } = new() { [11] = ("5|2025-03-14|1|0xABCD|2026-11-20", PlanXml) };
        public Exception? StateFails { get; set; }

        /// <summary>How far the server's clock moves on after the state is read, before the next query.</summary>
        public TimeSpan LagAfterState { get; set; }

        /// <summary>Each interval read, and the server's clock when it ran.</summary>
        public List<(QueryStorePeriod Period, DateTime At)> IntervalReadsAt { get; } = [];

        public List<QueryStorePeriod> IntervalReads { get; } = [];
        public List<QueryStorePeriod> QueryIntervalReads { get; } = [];
        public int OverTimeReads { get; private set; }
        public int DetailsReads { get; private set; }
        public int StateReads { get; private set; }
        public int TextReads { get; private set; }
        public int PlanReads { get; private set; }
        public int PlanIdentityReads { get; private set; }

        private DateTime Now => time.GetUtcNow().UtcDateTime;

        // An execution that ends now, recorded in the interval open now.
        public void Run(long queryId, long planId, double cpu)
        {
            var length = TimeSpan.FromMinutes(IntervalMinutes);
            var start = new DateTime(Now.Ticks / length.Ticks * length.Ticks, DateTimeKind.Utc);
            // An interval keeps the length it started with.
            var open = Runs.LastOrDefault(r => r.Start <= Now && r.End > Now);
            if (open is not null)
                start = open.Start;
            var end = open?.End ?? start + length;
            Runs.Add(new Run(start, end, queryId, planId, new QueryStoreTotals(1, cpu, cpu * 2, cpu / 4, 1, 0, 8, 3, 0, 0)));
        }

        // ALTER DATABASE ... SET QUERY_STORE CLEAR.
        public void Clear() => Runs.Clear();

        private List<Run> InPeriod(QueryStorePeriod period)
        {
            var (from, to) = period.Resolve(Now);
            return Runs.Where(r => r.Start >= from && r.Start < to).ToList();
        }

        private static QueryStoreTotals Sum(IEnumerable<Run> runs) => runs.Select(r => r.Totals).Aggregate((a, b) => a.Add(b));

        public Task<QueryStoreRows<QueryStoreSlot>> GetQueryStoreOverTimeAsync(QueryStorePeriod period, TimeSpan slotLength, DateTimeOffset origin, CancellationToken cancellationToken = default)
        {
            OverTimeReads++;
            return Task.FromResult(new QueryStoreRows<QueryStoreSlot>(InPeriod(period)
                .GroupBy(r => QueryStoreTimeSlots.SlotIndex(origin, slotLength, r.Start))
                .OrderBy(g => g.Key)
                .Select(g => new QueryStoreSlot(QueryStoreTimeSlots.SlotStartUtc(origin, slotLength, g.Key), Sum(g)))
                .ToList()));
        }

        public Task<QueryStoreRows<QueryStoreIntervalTotals>> GetQueryStoreIntervalTotalsAsync(QueryStorePeriod period, CancellationToken cancellationToken = default)
        {
            IntervalReads.Add(period);
            IntervalReadsAt.Add((period, Now));
            return Task.FromResult(new QueryStoreRows<QueryStoreIntervalTotals>(InPeriod(period)
                .GroupBy(r => (r.Start, r.End))
                .OrderBy(g => g.Key.Start)
                .Select(g => new QueryStoreIntervalTotals(g.Key.Start, g.Key.End, Sum(g)))
                .ToList()));
        }

        public Task<IReadOnlyList<QueryStorePlanInterval>> GetQueryStoreQueryIntervalsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default)
        {
            QueryIntervalReads.Add(period);
            return Task.FromResult(Intervals(queryId, period));
        }

        private IReadOnlyList<QueryStorePlanInterval> Intervals(long queryId, QueryStorePeriod period) =>
            InPeriod(period)
                .Where(r => r.QueryId == queryId)
                .GroupBy(r => (r.Start, r.End, r.PlanId))
                .OrderBy(g => g.Key.Start).ThenBy(g => g.Key.PlanId)
                .Select(g => new QueryStorePlanInterval(g.Key.Start, g.Key.PlanId, 0, Sum(g), null, null, g.Key.End))
                .ToList();

        private List<QueryStorePlanState> PlansOf(long queryId) =>
            Runs.Where(r => r.QueryId == queryId).Select(r => r.PlanId).Distinct().Order()
                .Select(p => new QueryStorePlanState(p, false, 0, null)).ToList();

        public Task<QueryStoreQueryDetails> GetQueryStoreQueryDetailsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default)
        {
            DetailsReads++;
            return Task.FromResult(Queries.TryGetValue(queryId, out var q)
                ? new QueryStoreQueryDetails(new QueryStoreQueryInfo(queryId, 0, null, Texts[q.TextId]), Intervals(queryId, period), PlansOf(queryId))
                : new QueryStoreQueryDetails(null, [], []));
        }

        public Task<QueryStoreCacheState> GetQueryStoreCacheStateAsync(long? queryId, DateTime? intervalStartUtc, CancellationToken cancellationToken = default)
        {
            StateReads++;
            if (StateFails is { } failure)
                return Task.FromException<QueryStoreCacheState>(failure);
            (long TextId, string Handle)? query = queryId is { } id && Queries.TryGetValue(id, out var q) ? q : null;
            var state = new QueryStoreCacheState(5, Created, "READ_WRITE", IntervalMinutes, Now,
                intervalStartUtc is { } start ? Runs.Any(r => r.Start == start) : null,
                query?.TextId, 0, null, query?.Handle);
            time.Advance(LagAfterState);
            return Task.FromResult(state);
        }

        public Task<string?> GetQueryStoreQueryTextAsync(long queryTextId, CancellationToken cancellationToken = default)
        {
            TextReads++;
            return Task.FromResult(Texts.GetValueOrDefault(queryTextId));
        }

        public Task<IReadOnlyList<QueryStorePlanState>> GetQueryStoreQueryPlansAsync(long queryId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<QueryStorePlanState>>(PlansOf(queryId));

        public Task<string?> GetQueryStorePlanIdentityAsync(long planId, CancellationToken cancellationToken = default)
        {
            PlanIdentityReads++;
            return Task.FromResult(Plans.TryGetValue(planId, out var p) ? p.Identity : null);
        }

        public Task<string?> GetQueryStorePlanAsync(long planId, CancellationToken cancellationToken = default)
        {
            PlanReads++;
            return Task.FromResult(Plans.TryGetValue(planId, out var p) ? p.Xml : null);
        }

        public Task<(QueryStoreHealth? Health, IEnumerable<QueryStoreTopQuery> TopQueries)> GetQueryStoreAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreStatus> GetQueryStoreStatusAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreRows<QueryStoreQueryRow>> GetQueryStoreTopQueriesAsync(QueryStorePeriod period, QueryStoreMetric metric, QueryStoreStatistic statistic, int top, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreRows<QueryStoreVariationRow>> GetQueryStoreHighVariationAsync(QueryStorePeriod period, QueryStoreMetric metric, int minExecutions, int top, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreRows<QueryStoreWaitCategory>> GetQueryStoreWaitCategoriesAsync(QueryStorePeriod period, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreRows<QueryStoreWaitQuery>> GetQueryStoreWaitQueriesAsync(QueryStorePeriod period, int category, int top, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");

        public Task<QueryStoreForcedPlans> GetQueryStoreForcedPlansAsync(QueryStorePeriod period, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not cached, not asked.");
    }
}
