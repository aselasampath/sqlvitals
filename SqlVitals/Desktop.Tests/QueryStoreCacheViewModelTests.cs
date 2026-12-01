using System.IO;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Desktop.ViewModels.Windows;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;
using SqlVitals.Engine.Regressions;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Query Store reading through the cache (#259), on its view models: Over Time opened again reads
/// only the intervals since, and the source chip says it is partly cached and up to when; the
/// chip follows the tab on screen; Refresh reads the whole period again; a query's window says
/// which of its intervals came from the cache.
/// </summary>
public sealed class QueryStoreCacheViewModelTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("4b8e2f61-0c3a-4d7e-9b15-7a2c6e0d9f01");
    private static readonly DateTime Now = new(2026, 12, 1, 12, 30, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly ResultCache _cache;
    private readonly FakeRepository _server = new();
    private readonly List<QueryStorePeriod> _intervalReads = [];
    private readonly List<QueryStorePeriod> _queryIntervalReads = [];
    private readonly FakeDialogService _dialogs = new();
    private readonly QueryStoreStatus _status;
    private TaskCompletionSource<QueryStoreStatus>? _holdStatus;

    public QueryStoreCacheViewModelTests()
    {
        _cache = new ResultCache(new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), () => new CacheSettings(), _time);
        var health = new QueryStoreHealth("SalesDb", "READ_WRITE", "READ_WRITE", 0, 410, 1000, 41, 900, 60, 30, "AUTO", "AUTO", null,
                                          200, 1482, 1630, 0, Now.AddDays(-20), Now);
        _status = new QueryStoreStatus("SalesDb", health, QueryStoreFeatures.None);

        // The server: an interval an hour, with work in each, up to the one open now.
        _server.GetQueryStoreCacheStateAsync = (_, start) => Task.FromResult(new QueryStoreCacheState(
            5, Now.AddYears(-1), "READ_WRITE", 60, ServerNow, start is null ? null : true, 101, 0, null, "0x01"));
        _server.GetQueryStoreIntervalTotalsAsync = period =>
        {
            _intervalReads.Add(period);
            return Task.FromResult(new QueryStoreRows<QueryStoreIntervalTotals>(Intervals(period).ToList()));
        };
        _server.GetQueryStoreQueryIntervalsAsync = (_, period) =>
        {
            _queryIntervalReads.Add(period);
            return Task.FromResult<IReadOnlyList<QueryStorePlanInterval>>(
                Intervals(period).Select(i => new QueryStorePlanInterval(i.StartUtc, 11, 0, i.Totals, null, null, i.EndUtc)).ToList());
        };
        _server.GetQueryStoreQueryTextAsync  = _ => Task.FromResult<string?>("SELECT 1");
        _server.GetQueryStoreQueryPlansAsync = _ => Task.FromResult<IReadOnlyList<QueryStorePlanState>>([new(11, false, 0, null)]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    private DateTime ServerNow => _time.GetUtcNow().UtcDateTime;

    private IEnumerable<QueryStoreIntervalTotals> Intervals(QueryStorePeriod period)
    {
        var (from, to) = period.Resolve(ServerNow);
        for (var start = new DateTime(Now.Year, Now.Month, Now.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(-10); start <= ServerNow; start = start.AddHours(1))
            if (start >= from && start < to)
                yield return new QueryStoreIntervalTotals(start, start.AddHours(1), new QueryStoreTotals(10, 1_000, 2_000, 50, 0, 0, 0, 10, 0, 0));
    }

    // The page as the page factory makes it on a connection read through the cache: Query Store's
    // reads go through the decorator, the rest to the fake.
    private QueryStoreViewModel Page()
    {
        var caching = new CachingQueryStoreRepository(_server, _cache, Sales);
        var repo = new FakeRepository
        {
            GetQueryStoreStatusAsync          = () => _holdStatus?.Task ?? Task.FromResult(_status),
            GetQueryStoreTopQueriesAsync      = (_, _, _, _) => Task.FromResult(new QueryStoreRows<QueryStoreQueryRow>([])),
            GetQueryStoreRegressionStatsAsync = _ => Task.FromResult(new QueryStoreRegressionStats("SalesDb", "READ_WRITE", true, [])),
            GetQueryStoreOverTimeAsync        = (period, slot, origin) => caching.GetQueryStoreOverTimeAsync(period, slot, origin),
        };
        var model = new QueryStoreViewModel(repo, new ConnectionSettingsService(_dir), new FakeNavigator(), _dialogs, new FakeClipboard(), _time)
        {
            SourceClock = _time,
        };
        model.Connect("QueryStore", new FakeShellStatus(), new RefreshScheduler(_time, new FakeUiDispatcher()));
        return model;
    }

    // Opens Over Time for the last 7 days, then leaves; two hours pass.
    private async Task OverTimeOpenedTwoHoursAgo()
    {
        var first = Page();
        await first.OnNavigatedToAsync();
        await OpenOverTime7Days(first);
        first.OnNavigatedFrom();
        _time.Advance(TimeSpan.FromHours(2));
    }

    // The period first, so Over Time is read once, for it.
    private static async Task OpenOverTime7Days(QueryStoreViewModel page)
    {
        page.PeriodIndex = QueryStorePeriod.Presets.ToList().IndexOf(QueryStorePeriod.Last7Days);
        await page.TabLoaded;
        page.SelectedTab = (int)QueryStoreViewModel.Tab.OverTime;
        await page.TabLoaded;
    }

    [Fact]
    public async Task OverTimeOpenedAgain_ReadsOnlyTheIntervalsSince_AndTheChipSaysPartlyCachedUpToWhen()
    {
        await OverTimeOpenedTwoHoursAgo();
        var reads = _intervalReads.Count;

        var page = Page();
        await page.OnNavigatedToAsync();
        await OpenOverTime7Days(page);

        var since = Assert.Single(_intervalReads.Skip(reads));
        Assert.Equal(QueryStorePeriodKind.Since, since.Kind);
        Assert.Equal(Now.AddHours(-1), since.FromUtc);
        Assert.Equal(PageSourceState.PartlyCached, page.DataSource.State);
        Assert.Equal("Partly cached", page.DataSource.Text);
        var local = DateTime.SpecifyKind(Now.AddHours(-1), DateTimeKind.Utc).ToLocalTime();
        Assert.Contains($"Over Time: intervals that started before {local.ToString("g", System.Globalization.CultureInfo.CurrentCulture)}",
                        page.DataSource.ToolTip, StringComparison.Ordinal);
        Assert.Contains("from the cache, the rest read live", page.DataSource.ToolTip, StringComparison.Ordinal);
        Assert.StartsWith("SqlVitals: partly cached data, read from the server ", page.DataSource.CopyNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheChipFollowsTheTabOnScreen()
    {
        await OverTimeOpenedTwoHoursAgo();
        var page = Page();
        await page.OnNavigatedToAsync();
        // Top Queries is read live: nothing on screen came from the cache.
        Assert.Equal(PageSourceState.None, page.DataSource.State);

        page.SelectedTab = (int)QueryStoreViewModel.Tab.OverTime;
        await page.TabLoaded;
        Assert.Equal(PageSourceState.PartlyCached, page.DataSource.State);

        page.SelectedTab = (int)QueryStoreViewModel.Tab.Top;
        Assert.Equal(PageSourceState.None, page.DataSource.State);
        Assert.Null(page.DataSource.CopyNote);

        page.SelectedTab = (int)QueryStoreViewModel.Tab.OverTime;   // read already: no read, the chip says it again
        Assert.Equal(PageSourceState.PartlyCached, page.DataSource.State);
    }

    [Fact]
    public async Task Refresh_ReadsTheWholePeriodAgain()
    {
        await OverTimeOpenedTwoHoursAgo();
        var page = Page();
        await page.OnNavigatedToAsync();
        await OpenOverTime7Days(page);

        await page.RefreshAsync();

        Assert.Equal((QueryStorePeriodKind.Since, ServerNow.AddDays(-7)), (_intervalReads[^1].Kind, _intervalReads[^1].FromUtc));
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task AQuerysWindow_ReadsLive_AfterARefresh_OrWhenThePageAlwaysShowsLiveData()
    {
        var page = Page();
        await page.OnNavigatedToAsync();

        page.OpenQuery(1);
        await page.RefreshAsync();
        page.OpenQuery(1);
        await page.RereadAsync();   // a read that isn't live: the cache again
        page.OpenQuery(1);
        page.DataSource.ShowAlwaysLive(true);
        page.OpenQuery(1);

        Assert.Equal(["Query Store query 1", "Query Store query 1 (live)", "Query Store query 1", "Query Store query 1 (live)"], _dialogs.Shown);
    }

    [Fact]
    public async Task AQuerysWindowOpenedLive_ReadsTheWholePeriod()
    {
        var caching = new CachingQueryStoreRepository(_server, _cache, Sales);
        var repo = new FakeRepository { GetQueryStoreQueryDetailsAsync = (id, period) => caching.GetQueryStoreQueryDetailsAsync(id, period) };
        await new QueryStoreQueryViewModel(repo, 1, QueryStorePeriod.Last24Hours, _status, new FakeDialogService(), new FakeClipboard(), _time).LoadAsync();
        _time.Advance(TimeSpan.FromHours(2));

        var live = new QueryStoreQueryViewModel(repo, 1, QueryStorePeriod.Last24Hours, _status, new FakeDialogService(), new FakeClipboard(), _time, live: true);
        await live.LoadAsync();

        Assert.Equal((QueryStorePeriodKind.Since, ServerNow.AddDays(-1)), (_queryIntervalReads[^1].Kind, _queryIntervalReads[^1].FromUtc));
        Assert.DoesNotContain("from the cache", live.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATabReadOnItsOwnWhileThePageReads_IsShownWhenThatReadFails()
    {
        await OverTimeOpenedTwoHoursAgo();
        var page = Page();
        await page.OnNavigatedToAsync();
        Assert.Equal(PageSourceState.None, page.DataSource.State);

        // The page reads again, held on Query Store's settings; meanwhile Over Time is opened and read.
        _holdStatus = new TaskCompletionSource<QueryStoreStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = page.RereadAsync();
        page.SelectedTab = (int)QueryStoreViewModel.Tab.OverTime;
        await page.TabLoaded;
        Assert.Equal(PageSourceState.None, page.DataSource.State);

        _holdStatus.SetException(new InvalidOperationException("Execution Timeout Expired."));
        await reading;

        Assert.Equal(PageSourceState.PartlyCached, page.DataSource.State);
    }

    [Fact]
    public void AReadAllFromTheCache_DoesntSayTheRestWasReadLive()
    {
        var source = new PageSource(() => new DateTimeOffset(Now));
        source.Show(new Engine.Cache.CacheReadSummary(
            [new CacheRead(CacheKind.QueryStoreIntervals, CacheSource.Verified, Now.AddHours(-2), Now, CachedThroughUtc: Now.AddHours(-1))]));

        Assert.Contains("Over Time from cache", source.ToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("the rest read live", source.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQuerysWindow_SaysWhichIntervalsCameFromTheCache()
    {
        var caching = new CachingQueryStoreRepository(_server, _cache, Sales);
        var repo = new FakeRepository { GetQueryStoreQueryDetailsAsync = (id, period) => caching.GetQueryStoreQueryDetailsAsync(id, period) };
        var first = new QueryStoreQueryViewModel(repo, 1, QueryStorePeriod.Last24Hours, _status, new FakeDialogService(), new FakeClipboard(), _time);
        await first.LoadAsync();
        Assert.DoesNotContain("from the cache", first.Status, StringComparison.Ordinal);
        _time.Advance(TimeSpan.FromHours(2));

        var again = new QueryStoreQueryViewModel(repo, 1, QueryStorePeriod.Last24Hours, _status, new FakeDialogService(), new FakeClipboard(), _time);
        await again.LoadAsync();

        var local = DateTime.SpecifyKind(Now.AddHours(-1), DateTimeKind.Utc).ToLocalTime();
        Assert.EndsWith($" · intervals before {local.ToString("g", System.Globalization.CultureInfo.CurrentCulture)} from the cache", again.Status,
                        StringComparison.Ordinal);
        Assert.Equal("SELECT 1", again.QueryText);
    }
}
