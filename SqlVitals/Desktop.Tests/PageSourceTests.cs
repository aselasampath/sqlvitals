using System.IO;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Engine.Cache;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// A page's source chip (#257), on its view model: what it says in each state, its tooltip and its
/// name for a screen reader, its age as the clock moves, and a page's reads through the cache:
/// Refresh reads live and keeps the cached rows meanwhile, a failed live read says so, and a page
/// set to always show live data never uses the cache.
/// </summary>
public sealed class PageSourceTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTime Noon = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Noon));
    private readonly FakeShellStatus _shell = new();
    private readonly FakePolicy _policy = new();
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;

    public PageSourceTests() =>
        _cache = new ResultCache(new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), () => _settings, _time);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    // ── What it says ──────────────────────────────────────────────────────

    private PageSource Source() => new(() => _time.GetUtcNow()) { Connection = "Sales (prod)" };

    private static CacheReadSummary Summary(params CacheRead[] reads) => new(reads);

    [Fact]
    public void EachState_SaysWhereTheDataCameFrom_AndHowOld()
    {
        var source = Source();
        Assert.False(source.IsVisible);
        Assert.Equal(string.Empty, source.Text);

        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2))));
        Assert.Equal(PageSourceState.Cached, source.State);
        Assert.Equal("Cached · 2 h ago", source.Text);

        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Verified, Noon.AddHours(-5), Noon.AddMinutes(-1))));
        Assert.Equal("Cached · verified 1 min ago", source.Text);

        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-1)),
                            new CacheRead(CacheServiceTests.Text, CacheSource.Live, Noon)));
        Assert.Equal("Partly cached", source.Text);

        source.BeginLive();
        Assert.Equal(PageSourceState.GettingLive, source.State);
        Assert.Equal("Getting live data…", source.Text);

        source.LiveFailed();
        Assert.Equal("Live read failed · showing cached from 1 h ago", source.Text);
        Assert.True(source.IsWarning);

        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Live, Noon)));
        Assert.Equal("Live · just now", source.Text);
        Assert.False(source.IsWarning);

        // Nothing cacheable read: no chip.
        source.Show(CacheReadSummary.Empty);
        Assert.False(source.IsVisible);
    }

    [Fact]
    public void TheTooltip_HasTheExactTime_LocalAndUtc_TheConnection_AndWhatCameFromTheCache()
    {
        var source = Source();
        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2)),
                            new CacheRead(CacheServiceTests.Text, CacheSource.Partly, Noon.AddHours(-3), Note: "Intervals before 10:00 from cache, after that live")));

        Assert.Contains($"{Noon.AddHours(-3).ToLocalTime():g} (09:00 UTC)", source.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Connection: Sales (prod)", source.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Table sizes from cache", source.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Intervals before 10:00 from cache, after that live", source.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Click to get live data", source.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void AScreenReader_HearsTheStateAndTheAge()
    {
        var source = Source();
        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2))));
        Assert.Equal("Data source: Cached, 2 h ago. Press to get live data.", source.AutomationName);
    }

    [Fact]
    public void TheAge_MovesOnWithTheClock_WhileThePageIsOpen()
    {
        var source = Source();
        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon)));
        Assert.Equal("Cached · just now", source.Text);
        var changed = new List<string?>();
        source.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _time.Advance(TimeSpan.FromMinutes(5));
        source.Tick();
        Assert.Equal("Cached · 5 min ago", source.Text);
        Assert.Contains(nameof(PageSource.Text), changed);
        Assert.Contains(nameof(PageSource.AutomationName), changed);

        _time.Advance(TimeSpan.FromDays(3));
        source.Tick();
        Assert.Equal("Cached · 3 d ago", source.Text);
    }

    [Fact]
    public void TheCopyNote_IsThereOnlyWhileCachedDataIsShown()
    {
        var source = Source();
        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Live, Noon)));
        Assert.Null(source.CopyNote);

        source.Show(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2))));
        Assert.Equal($"SqlVitals: cached data, read from the server {Noon.AddHours(-2).ToLocalTime():g} (10:00 UTC).", source.CopyNote);

        source.BeginLive();
        source.LiveFailed();
        Assert.NotNull(source.CopyNote);
    }

    [Fact]
    public void TheReport_SaysWhatCameFromTheCache()
    {
        Assert.Null(ExportService.CacheNote(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Live, Noon))));
        var note = ExportService.CacheNote(Summary(new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2))));
        Assert.NotNull(note);
        Assert.Contains("Table sizes: read from the server 2026-11-30 10:00 UTC", note, StringComparison.Ordinal);
    }

    // ── A page reading through the cache ──────────────────────────────────

    private CachedViewModel Page(string tag = "TableStats")
    {
        var model = new CachedViewModel(_cache) { SourceClock = _time };
        model.Connect(tag, _shell, new RefreshScheduler(_time, new FakeUiDispatcher()), cache: _policy, connection: "Sales (prod)");
        return model;
    }

    [Fact]
    public async Task OpenedTwice_ItIsLiveThenCached()
    {
        var page = Page();
        await page.OnNavigatedToAsync();
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
        page.OnNavigatedFrom();

        _time.Advance(TimeSpan.FromMinutes(20));
        page.Value = "changed on the server";
        await page.OnNavigatedToAsync();

        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
        Assert.Equal("Cached · 20 min ago", page.DataSource.Text);
        Assert.Equal("first", page.Rows);
        Assert.Equal(1, page.LiveReads);
    }

    // Rule 1, and the cached rows stay while the live read runs.
    [Fact]
    public async Task Refresh_ReadsLive_KeepingTheCachedRowsMeanwhile_ThenReplacesThem()
    {
        var page = Page();
        await page.OnNavigatedToAsync();
        await page.RereadAsync();
        Assert.Equal(PageSourceState.Cached, page.DataSource.State);

        page.Value = "live";
        page.Hold = new TaskCompletionSource();
        var refresh = page.RefreshAsync();

        Assert.Equal(PageSourceState.GettingLive, page.DataSource.State);
        Assert.Equal("first", page.Rows);
        page.Hold.SetResult();
        await refresh;

        Assert.Equal(PageSourceState.Live, page.DataSource.State);
        Assert.Equal("live", page.Rows);
        Assert.Equal(2, page.LiveReads);
        // The entry was replaced: the next ordinary read is the live one's.
        await page.RereadAsync();
        Assert.Equal("live", page.Rows);
        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
    }

    [Fact]
    public async Task F5PressedThrice_DuringACachedRead_ReadsLiveOnceAfterIt()
    {
        var page = Page();
        await page.OnNavigatedToAsync();
        var hold = page.HoldLoad = new TaskCompletionSource();
        var reread = page.RereadAsync();

        var presses = new[] { page.RefreshAsync(), page.RefreshAsync(), page.RefreshAsync() };
        hold.SetResult();
        await reread;
        await Task.WhenAll(presses);
        await page.WhenIdle();

        Assert.Equal(2, page.LiveReads);
        Assert.Equal(3, page.Loads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task F5DuringTheFirstLoad_WhichUsedTheCache_ReadsLiveAfterIt()
    {
        await Page().OnNavigatedToAsync();
        var page = Page();
        var hold = page.HoldLoad = new TaskCompletionSource();
        var open = page.OnNavigatedToAsync();

        var refresh = page.RefreshAsync();
        hold.SetResult();
        await open;
        await refresh;

        Assert.Equal(1, page.LiveReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task F5DuringAReadThatUsedNoCache_JustJoinsIt_AsBefore()
    {
        var page = Page();
        page.Uncached = true;
        var hold = page.HoldLoad = new TaskCompletionSource();
        var open = page.OnNavigatedToAsync();

        var refresh = page.RefreshAsync();
        hold.SetResult();
        await open;
        await refresh;

        Assert.Equal(1, page.Loads);
    }

    [Fact]
    public async Task TheChip_GetsLiveData_ThroughItsCommand()
    {
        var page = Page();
        await page.OnNavigatedToAsync();
        await page.RereadAsync();

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)page.DataSource.GetLiveCommand!).ExecuteAsync(null);

        Assert.Equal(2, page.LiveReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task AFailedLiveRead_KeepsTheCachedRows_AndTheChipWarns()
    {
        var page = Page();
        await page.OnNavigatedToAsync();
        _time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromMinutes(1));
        _settings = _settings with { Freshness = CacheFreshness.Long };
        await page.RereadAsync();

        page.Fails = new TimeoutException("Execution Timeout Expired.");
        await page.RefreshAsync();

        Assert.Equal("first", page.Rows);
        Assert.Equal(PageSourceState.LiveReadFailed, page.DataSource.State);
        Assert.Equal("Live read failed · showing cached from 1 h ago", page.DataSource.Text);
        // The error is shown as on any page.
        Assert.NotNull(page.Status);
        Assert.Contains(_shell.Reports, r => r.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlwaysLive_NeverUsesTheCache_AndTickingItSavesItAndReadsLive()
    {
        var page = Page();
        await page.OnNavigatedToAsync();

        page.DataSource.AlwaysLive = true;
        await page.WhenIdle();
        Assert.Equal(["TableStats=True"], _policy.Set);
        Assert.Equal(2, page.LiveReads);

        await page.RereadAsync();
        await page.RereadAsync();
        Assert.Equal(4, page.LiveReads);
        Assert.Equal(PageSourceState.Live, page.DataSource.State);
    }

    [Fact]
    public async Task ThePagesSavedAlwaysLive_IsShownTicked_WithoutSavingItAgain()
    {
        _policy.Pages.Add("TableStats");
        var page = Page();
        Assert.True(page.DataSource.AlwaysLive);
        Assert.Empty(_policy.Set);

        await page.OnNavigatedToAsync();
        await page.RereadAsync();
        Assert.Equal(2, page.LiveReads);
    }

    [Fact]
    public async Task WithTheCacheOff_NoChipIsShown()
    {
        _settings = new CacheSettings(Enabled: false);
        var page = Page();
        await page.OnNavigatedToAsync();
        Assert.False(page.DataSource.IsVisible);
    }

    [Fact]
    public async Task APageThatReadsNothingCacheable_ShowsNoChip()
    {
        var page = Page();
        page.Uncached = true;
        await page.OnNavigatedToAsync();
        Assert.False(page.DataSource.IsVisible);
        Assert.Equal(PageSourceState.None, page.DataSource.State);
    }

    /// <summary>A page whose one read goes through the cache, as a caching repository's does.</summary>
    private sealed class CachedViewModel(ResultCache cache) : PageViewModel
    {
        public string Value { get; set; } = "first";
        public string? Rows { get; private set; }
        public int LiveReads { get; private set; }
        public TaskCompletionSource? Hold { get; set; }
        public Exception? Fails { get; set; }
        public bool Uncached { get; set; }
        public int Loads { get; private set; }

        /// <summary>Holds the next read, whatever it reads, until it is set; once.</summary>
        public TaskCompletionSource? HoldLoad { get; set; }

        protected override async Task LoadAsync(CancellationToken cancel)
        {
            Loads++;
            if (HoldLoad is { } held)
            {
                HoldLoad = null;
                await held.Task;
            }
            if (Uncached)
            {
                Rows = Value;
                return;
            }
            Rows = await cache.ReadAsync(new CacheKey(Sales, CacheServiceTests.Sizes, "Sales"), async _ =>
            {
                if (Hold is { } hold)
                    await hold.Task;
                if (Fails is { } fails)
                    throw fails;
                LiveReads++;
                return new Fresh<string>(Value, null);
            }, null, cancel);
        }

        public async Task WhenIdle()
        {
            while (IsBusy)
                await Task.Delay(10);
        }
    }

    private sealed class FakePolicy : IPageCachePolicy
    {
        public HashSet<string> Pages { get; } = [];
        public List<string> Set { get; } = [];

        public bool IsAlwaysLive(string page) => Pages.Contains(page);

        public void SetAlwaysLive(string page, bool alwaysLive)
        {
            Set.Add($"{page}={alwaysLive}");
            if (alwaysLive) Pages.Add(page);
            else            Pages.Remove(page);
        }
    }
}
