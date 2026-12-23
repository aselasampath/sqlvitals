using System.IO;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Index Health and Stale Statistics reading through the cache (#258), on their view models: opened
/// again they show the last scan and say how old it is, without scanning; the fragmentation's own
/// Refresh and the page's Refresh scan the server, and the ages follow.
/// </summary>
public sealed class IndexCacheViewModelTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Captured = new(2026, 12, 1, 12, 0, 0);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Noon));
    private readonly FakeUiDispatcher _ui = new();
    private readonly ResultCache _cache;
    private readonly FakeRepository _server = new();
    private int _scans, _healthReads, _staleReads;
    private readonly List<(double, long)> _criteria = [];
    private TaskCompletionSource? _holdHealth;
    private bool _healthFails, _scanFails;

    public IndexCacheViewModelTests()
    {
        _cache = new ResultCache(new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), () => new CacheSettings(), _time);
        _server.GetIndexHealthAsync = async () =>
        {
            _healthReads++;
            if (_holdHealth is { } hold)
                await hold.Task;
            if (_healthFails)
                throw new InvalidOperationException("Execution Timeout Expired.");
            return ([], []);
        };
        _server.GetDuplicateIndexesAsync = () => Task.FromResult<IEnumerable<DuplicateIndex>>([]);
        _server.GetIndexUsagePatternsAsync = () => Task.FromResult<IEnumerable<IndexUsagePattern>>([]);
        _server.SupportsOnlineIndexRebuildAsync = () => Task.FromResult(true);
        _server.GetIndexFragmentationAsync = (minFrag, minPages) =>
        {
            _scans++;
            _criteria.Add((minFrag, minPages));
            if (_scanFails)
                return Task.FromException<IEnumerable<IndexFragmentation>>(new InvalidOperationException("Execution Timeout Expired."));
            return Task.FromResult<IEnumerable<IndexFragmentation>>(
                [new("dbo", "Orders", "IX_Orders_Date", "NONCLUSTERED INDEX", 41.5, 120_000, 71.2, 48_000_000, "Sales", "Rebuild", Captured)]);
        };
        _server.GetStaleStatisticsAsync = () =>
        {
            _staleReads++;
            return Task.FromResult<IEnumerable<StaleStatistic>>(
                [new("dbo", "Orders", "_WA_Sys_00000002", Captured.AddDays(-40), 40, 1_000, 1_000, 100, 900, false, true, false, "Sales", Captured)]);
        };
        _server.GetServerIdentityAsync = () => Task.FromResult(new ServerIdentity("Microsoft SQL Server 2022", Noon.AddDays(-30)));
        _server.GetDatabaseIdentityAsync = () => Task.FromResult(new DatabaseIdentity(5, "Sales", Noon.AddYears(-1)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    // A page as the page factory makes it on a connection read through the cache.
    private IndexHealthViewModel IndexHealth()
    {
        var model = new IndexHealthViewModel(new CachingIndexRepository(_server, _server, _cache, Sales), _server,
                                             new FakeDialogService(), new FakeNavigator(), _time) { SourceClock = _time };
        model.Connect("IndexHealth", new FakeShellStatus(), new RefreshScheduler(_time, _ui));
        return model;
    }

    // Opens Index Health, then leaves it three hours later: its results are in the cache.
    private async Task OpenedThreeHoursAgo()
    {
        var first = IndexHealth();
        await first.OnNavigatedToAsync();
        first.OnNavigatedFrom();
        _time.Advance(TimeSpan.FromHours(3));
    }

    [Fact]
    public async Task OpenedAgain_ItShowsTheLastScan_SaysHowOld_AndDoesntScan()
    {
        await OpenedThreeHoursAgo();

        var page = IndexHealth();
        await page.OnNavigatedToAsync();

        Assert.Equal(1, _scans);
        Assert.Single(page.Fragmentation);
        Assert.Equal("1 index with ≥ 10% fragmentation and ≥ 1,000 pages · scanned 3 h ago", page.FragmentationStatus);
        // The missing and unused indexes are past their 30 minutes: read again, so the page is partly cached.
        Assert.Equal(2, _healthReads);
        Assert.Equal(PageSourceState.PartlyCached, page.DataSource.State);
        Assert.Contains("Index fragmentation from cache", page.DataSource.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScansAge_MovesOnWhileThePageIsShown()
    {
        await OpenedThreeHoursAgo();
        var page = IndexHealth();
        await page.OnNavigatedToAsync();

        _time.Advance(TimeSpan.FromHours(1));
        _ui.RunPosted();

        Assert.EndsWith("· scanned 4 h ago", page.FragmentationStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFragmentationsOwnRefresh_ScansTheServer_AndTheChipTakesItIn()
    {
        await OpenedThreeHoursAgo();
        var page = IndexHealth();
        await page.OnNavigatedToAsync();

        await page.RefreshFragmentationCommand.ExecuteAsync(null);

        Assert.Equal(2, _scans);
        Assert.StartsWith("1 index with ≥ 10% fragmentation and ≥ 1,000 pages · updated ", page.FragmentationStatus, StringComparison.Ordinal);
        // Everything on the page is live now: the scan, and the lists read again on opening.
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task OtherCriteria_ScanTheServer_ForThem()
    {
        await OpenedThreeHoursAgo();
        var page = IndexHealth();
        await page.OnNavigatedToAsync();

        page.MinFragText = "30";
        await page.RefreshFragmentationCommand.ExecuteAsync(null);

        Assert.Equal(2, _scans);
        Assert.Equal((30d, 1000L), _criteria[^1]);
        Assert.EndsWith("· updated " + _time.GetLocalNow().ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture), page.FragmentationStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePagesRefresh_ScansTheServer_AndTheAgeIsNow()
    {
        await OpenedThreeHoursAgo();
        var page = IndexHealth();
        await page.OnNavigatedToAsync();

        await page.RefreshAsync();

        Assert.Equal(2, _scans);
        Assert.Contains("· updated ", page.FragmentationStatus, StringComparison.Ordinal);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);

        // Opened again a minute later: the scan Refresh made, a minute old.
        page.OnNavigatedFrom();
        _time.Advance(TimeSpan.FromMinutes(1));
        var next = IndexHealth();
        await next.OnNavigatedToAsync();
        Assert.Equal(2, _scans);
        Assert.EndsWith("· scanned 1 min ago", next.FragmentationStatus, StringComparison.Ordinal);
    }

    // Opened, then again ten minutes later: everything on screen is from the cache.
    private async Task<IndexHealthViewModel> AllFromTheCache()
    {
        var first = IndexHealth();
        await first.OnNavigatedToAsync();
        first.OnNavigatedFrom();
        _time.Advance(TimeSpan.FromMinutes(10));
        var page = IndexHealth();
        await page.OnNavigatedToAsync();
        Assert.Equal(PageSourceState.Verified, page.DataSource.State);
        return page;
    }

    [Fact]
    public async Task ARefreshThatFailsPartway_StillCountsWhatItPutOnScreen()
    {
        var page = await AllFromTheCache();

        // Missing, unused and usage are read live and shown; the scan fails.
        _scanFails = true;
        await page.RefreshAsync();
        Assert.Equal(PageSourceState.LiveReadFailed, page.DataSource.State);
        Assert.DoesNotContain("Missing and unused indexes from cache", page.DataSource.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Index fragmentation from cache", page.DataSource.ToolTip, StringComparison.Ordinal);

        // The scan's own Refresh then works: nothing on screen is from the cache any more.
        _scanFails = false;
        await page.RefreshFragmentationCommand.ExecuteAsync(null);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
        Assert.Null(page.DataSource.CopyNote);
    }

    [Fact]
    public async Task TheScansOwnRefresh_DuringAPageReadThatFails_StillReachesTheChip()
    {
        var page = await AllFromTheCache();

        _holdHealth = new TaskCompletionSource();
        _healthFails = true;
        var refresh = page.RefreshAsync();
        await page.RefreshFragmentationCommand.ExecuteAsync(null);
        Assert.StartsWith("1 index with ≥ 10% fragmentation and ≥ 1,000 pages · updated ", page.FragmentationStatus, StringComparison.Ordinal);
        _holdHealth.SetResult();
        await refresh;

        // The grid shows the live scan, and so does the chip; missing, unused and usage are still cached.
        Assert.Equal(PageSourceState.LiveReadFailed, page.DataSource.State);
        Assert.DoesNotContain("Index fragmentation from cache", page.DataSource.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Missing and unused indexes from cache", page.DataSource.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScansOwnRefresh_DuringAPageReadThatScansToo_IsLeftToThatRead()
    {
        var page = await AllFromTheCache();

        _holdHealth = new TaskCompletionSource();
        var refresh = page.RefreshAsync();
        await page.RefreshFragmentationCommand.ExecuteAsync(null);
        _holdHealth.SetResult();
        await refresh;

        Assert.Equal(PageSourceState.Live, page.DataSource.State);
        // Scanned on opening the first time, by its own Refresh, and by the page's.
        Assert.Equal(3, _scans);
    }

    [Fact]
    public async Task StaleStatistics_OpenedAgainWithinItsAge_IsServedFromTheCache()
    {
        StaleStatisticsViewModel Page()
        {
            var model = new StaleStatisticsViewModel(new CachingIndexRepository(_server, _server, _cache, Sales), new FakeDialogService(),
                                                     new FakeNavigator(), _time) { SourceClock = _time };
            model.Connect("StaleStats", new FakeShellStatus(), new RefreshScheduler(_time, _ui));
            return model;
        }

        await Page().OnNavigatedToAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        var page = Page();
        await page.OnNavigatedToAsync();

        Assert.Equal(1, _staleReads);
        Assert.Single(page.Statistics);
        Assert.Equal("Cached · verified just now", page.DataSource.Text);

        await page.RefreshAsync();
        Assert.Equal(2, _staleReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }
}
