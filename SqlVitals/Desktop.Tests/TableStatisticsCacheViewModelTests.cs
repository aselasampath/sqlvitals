using System.IO;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.TableStatistics;
using static SqlVitals.Desktop.Tests.TableStatisticsDetailsTests;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Table Statistics through the cache (#260), on its view model: an expired table list shows at
/// once and is read again in the background under the selection and filters, the chip saying it is
/// getting live data until it arrives; a statistic opened again shows its histogram as
/// "Cached · verified" without reading it; a locked table still says Locked.
/// </summary>
public sealed class TableStatisticsCacheViewModelTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private const int Orders = 1, Lines = 2;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Noon));
    private readonly ResultCache _cache;
    private readonly Source _source = new();

    public TableStatisticsCacheViewModelTests() =>
        _cache = new ResultCache(new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), () => new CacheSettings(), _time);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    // A page as the page factory makes it on a connection read through the cache: a new one each visit.
    private TableStatisticsViewModel Page()
    {
        var model = new TableStatisticsViewModel(new CachingTableStatisticsRepository(_source, _cache, Sales), new FakeNavigator(),
                                                 new FakeDialogService(), _time) { SourceClock = _time };
        model.Connect("TableStats", new FakeShellStatus(), new RefreshScheduler(_time, new FakeUiDispatcher()));
        return model;
    }

    private static async Task<TableStatisticsViewModel> OnTheTab(TableStatisticsViewModel model)
    {
        await model.OnNavigatedToAsync();
        model.DetailTab = TableStatisticsViewModel.StatisticsTab;
        model.SelectedTable = model.Tables.Single(t => t.Table.ObjectId == Orders);
        await Until(() => model.Statistics.ChartSteps.Count > 0 || model.Statistics.Problem is not null);
        return model;
    }

    [Fact]
    public async Task AnExpiredTableList_ShowsAtOnce_AndIsReadAgainInTheBackground_KeepingTheSelectionAndFilters()
    {
        var first = Page();
        await first.OnNavigatedToAsync();
        first.OnNavigatedFrom();
        Assert.Equal(1, _source.SizeReads);

        _time.Advance(TimeSpan.FromHours(2));
        _source.OrdersPages = 9_000;
        var hold = new TaskCompletionSource();
        _source.HoldSizes = hold;

        var page = Page();
        await page.OnNavigatedToAsync();

        // From the cache, at once, saying live data is on its way.
        Assert.Equal(2, page.Tables.Count);
        Assert.Equal(100, page.Tables.Single(t => t.Table.ObjectId == Orders).DataPages);
        Assert.Equal(PageSourceState.GettingLive, page.DataSource.State);
        Assert.Equal("Getting live data…", page.DataSource.Text);

        // Meanwhile the user picks a table and filters the list.
        page.SelectedTable = page.Tables.Single(t => t.Table.ObjectId == Orders);
        page.Schema.Items.Single(i => i.Value == "dbo").IsChecked = true;
        var filter = page.Schema.Values;
        await Until(() => page.Indexes.Count > 0);
        Assert.Equal("Getting live data…", page.DataSource.Text);

        hold.SetResult();
        await page.ExpiredRead;

        Assert.Equal(2, _source.SizeReads);
        var orders = page.Tables.Single(t => t.Table.ObjectId == Orders);
        Assert.Equal(9_000, orders.DataPages);
        Assert.Same(orders, page.SelectedTable);
        Assert.Equal(filter, page.Schema.Values);
        Assert.NotNull(filter);
        // Its details weren't read again for it.
        Assert.Equal(1, _source.IndexReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
        Assert.Equal("Live · just now", page.DataSource.Text);
    }

    [Fact]
    public async Task ATableListWithinItsAge_IsntReadAgain()
    {
        await Page().OnNavigatedToAsync();
        _time.Advance(TimeSpan.FromMinutes(10));

        var page = Page();
        await page.OnNavigatedToAsync();
        await page.ExpiredRead;

        Assert.Equal(1, _source.SizeReads);
        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
    }

    [Fact]
    public async Task LeavingWhileTheListIsReadAgain_StopsIt_AndTheChipSaysCached()
    {
        await Page().OnNavigatedToAsync();
        _time.Advance(TimeSpan.FromHours(2));
        var hold = new TaskCompletionSource();
        _source.HoldSizes = hold;
        var page = Page();
        await page.OnNavigatedToAsync();

        page.OnNavigatedFrom();
        hold.SetResult();
        await page.ExpiredRead;

        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
    }

    [Fact]
    public async Task RefreshWhileTheListIsReadAgain_ReadsEverythingLive_AndEndsLive()
    {
        await Page().OnNavigatedToAsync();
        _time.Advance(TimeSpan.FromHours(2));
        var hold = new TaskCompletionSource();
        _source.HoldSizes = hold;
        var page = Page();
        await page.OnNavigatedToAsync();

        var refresh = page.RefreshAsync();
        hold.SetResult();
        await refresh;
        await page.ExpiredRead;

        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task AStatisticOpenedAgain_ShowsCachedVerified_AndItsHistogramIsntRead()
    {
        var first = await OnTheTab(Page());
        Assert.Null(first.Statistics.HistogramSource);
        first.OnNavigatedFrom();

        var page = await OnTheTab(Page());

        Assert.Equal((2, 1), (_source.HeaderReads, _source.BodyReads));
        Assert.Equal(Sample().Histogram, page.Statistics.ChartSteps);
        Assert.StartsWith("Histogram and density: Cached · verified.", page.Statistics.HistogramSource);
        Assert.Contains("Histogram and density from cache", page.DataSource.ToolTip);
    }

    [Fact]
    public async Task ALockedTable_StillSaysLocked_NotTheHistogramKept()
    {
        (await OnTheTab(Page())).OnNavigatedFrom();
        _source.Locked = true;

        var page = await OnTheTab(Page());

        Assert.Contains("under a schema change", page.Statistics.Problem);
        Assert.Empty(page.Statistics.ChartSteps);
        Assert.Null(page.Statistics.HistogramSource);
        Assert.Equal(1, _source.BodyReads);
    }

    // ── The page's side, on a page of its own ─────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadStoppedOrFailedAfterShowingAnExpiredList_StillReadsItAgain(bool stopped)
    {
        var page = new ExpiredPage(Noon) { SourceClock = _time };
        page.Connect("Expired", new FakeShellStatus(), new RefreshScheduler(_time, new FakeUiDispatcher()));
        page.Fails = !stopped;

        var opening = page.OnNavigatedToAsync();
        if (stopped)
            page.StopReading();
        page.Hold.SetResult();
        await opening;
        await page.ExpiredRead;

        Assert.Equal(1, page.ExpiredReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task APartReadWhileTheListIsReadAgain_IsntLost_WhenThePageIsLeft()
    {
        var page = new ExpiredPage(Noon) { SourceClock = _time };
        page.Connect("Expired", new FakeShellStatus(), new RefreshScheduler(_time, new FakeUiDispatcher()));
        page.Hold.SetResult();
        page.HoldExpired = new TaskCompletionSource();
        await page.OnNavigatedToAsync();
        Assert.Equal(PageSourceState.GettingLive, page.DataSource.State);

        page.ShowIndexesFromCache();
        Assert.Equal(PageSourceState.GettingLive, page.DataSource.State);
        page.OnNavigatedFrom();
        await page.ExpiredRead;

        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
        Assert.Contains("Index sizes and usage from cache", page.DataSource.ToolTip);
    }

    /// <summary>A page whose read shows an expired table list, then waits, and stops or fails as a test says.</summary>
    private sealed class ExpiredPage(DateTime now) : PageViewModel
    {
        public TaskCompletionSource Hold { get; } = new();
        public TaskCompletionSource? HoldExpired { get; set; }
        public bool Fails { get; set; }
        public int ExpiredReads { get; private set; }

        protected override bool RefreshesExpired => true;

        protected override async Task LoadAsync(CancellationToken cancel)
        {
            CacheScope.Current!.Record(new CacheRead(CacheKind.TableSizes, CacheSource.Cache, now.AddHours(-3), Expired: true));
            await Hold.Task.WaitAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if (Fails)
                throw new InvalidOperationException("Execution Timeout Expired.");
        }

        protected override async Task ReadExpiredAsync(IReadOnlyList<CacheKind> expired, CancellationToken cancel)
        {
            ExpiredReads++;
            if (HoldExpired is { } hold)
                await hold.Task.WaitAsync(cancel);
            CacheScope.Current!.Record(new CacheRead(CacheKind.TableSizes, CacheSource.Live, now));
        }

        public void ShowIndexesFromCache() =>
            ShowPartSource(new CacheReadSummary([new CacheRead(CacheKind.TableIndexes, CacheSource.Cache, now.AddMinutes(-5))]));
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition(), "It didn't happen in time.");
    }

    /// <summary>The server, as the cache sees it: counts what it reads, and can hold the table list.</summary>
    private sealed class Source : ITableStatisticsCacheSource
    {
        public int SizeReads, IndexReads, HeaderReads, BodyReads;
        public long OrdersPages = 100;
        public bool Locked;
        public TaskCompletionSource? HoldSizes;

        private readonly TableCacheState _state = new(5, new DateTime(2025, 3, 14), 2, new DateTime(2026, 11, 1), new HashSet<int>(),
                                                      new DateTime(2026, 10, 1), 2, 42, new DateTime(2026, 11, 1, 8, 0, 0));

        public Task<TableDatabases> GetTableDatabasesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableDatabases("SalesDb", ["AuditDb", "SalesDb"], true));

        public async Task<TableSizeList> GetTableSizesAsync(string? database, CancellationToken cancellationToken = default)
        {
            SizeReads++;
            if (HoldSizes is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            return new TableSizeList([new TableSize(Orders, "dbo", "Orders", 1_000, OrdersPages, 50, false),
                                      new TableSize(Lines, "sales", "Lines", 500, 40, 10, false)], []);
        }

        public Task<TableIndexList> GetTableIndexesAsync(string? database, int objectId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref IndexReads);
            return Task.FromResult(new TableIndexList([new TableIndexSize(1, "PK", "CLUSTERED", true, 1_000, 100, 100, 5, 1)], false, null, []));
        }

        public Task<TableHealthBatch> GetTableStatisticsHealthAsync(string? database, IReadOnlyList<int> objectIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableHealthBatch(
                objectIds.Select(id => new TableStatisticsHealth(id, StatisticsHealthState.Rated, StatisticsRating.Good, 1, null)).ToList(), []));

        public Task<TableStatisticsList> GetTableStatisticsAsync(string? database, int objectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableStatisticsList([Pk, Status, Region], Locked));

        public async Task<StatisticsDetails> GetStatisticsDetailsAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
        {
            var header = await GetStatisticsHeaderAsync(database, objectId, statsId, cancellationToken);
            return header.ReadsBody ? await GetStatisticsBodyAsync(database, objectId, statsId, header.Details, cancellationToken) : header.Details;
        }

        public Task<TableCacheState> GetTableCacheStateAsync(string? database, int? objectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_state with { LockedTables = Locked ? new HashSet<int> { Orders } : new HashSet<int>() });

        public Task<StatisticsHeader> GetStatisticsHeaderAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref HeaderReads);
            return Task.FromResult(Locked
                ? new StatisticsHeader(new StatisticsDetails(null, [], [], 160, true, []), false)
                : new StatisticsHeader(Sample() with { Histogram = [], Density = [] }, true));
        }

        public Task<StatisticsDetails> GetStatisticsBodyAsync(string? database, int objectId, int statsId, StatisticsDetails header,
                                                              CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref BodyReads);
            return Task.FromResult(header with { Histogram = Sample().Histogram, Density = Sample().Density });
        }
    }
}
