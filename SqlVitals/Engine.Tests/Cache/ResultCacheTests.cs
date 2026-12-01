using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>Reading through the cache (#257): when the server is read, and what the read's scope is told.</summary>
public sealed class ResultCacheTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly CacheKind Sizes    = new("table-sizes", 1, CacheAgeClass.CatalogSnapshot);
    private static readonly CacheKind Text     = new("query-text", 1, CacheAgeClass.Immutable, CacheSensitivity.QueryText);
    private static readonly CacheKind Plans    = new("plans", 1, CacheAgeClass.Immutable, CacheSensitivity.Plan);
    private static readonly CacheKind Steps    = new("histogram", 1, CacheAgeClass.Immutable, CacheSensitivity.StatisticsValues);
    private static readonly CacheKind Internal = new("internal", 1, CacheAgeClass.ServerInfo, Shown: false);
    private static readonly IReadOnlyList<CacheKind> Kinds = [Sizes, Text, Plans, Steps, Internal];
    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Noon);
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;
    private int _liveReads;
    private int _validatorReads;
    private string? _validator = "v1";
    private string _value = "first";

    public ResultCacheTests() =>
        _cache = new ResultCache(_files.Store(time: _time), () => _settings, _time);

    public void Dispose() => _files.Dispose();

    private Task<Fresh<string>> Live(CancellationToken _)
    {
        _liveReads++;
        return Task.FromResult(new Fresh<string>(_value, _validator));
    }

    private Task<string?> Validator(CancellationToken _)
    {
        _validatorReads++;
        return Task.FromResult<string?>(_validator);
    }

    private Task<string> Read(CacheKind kind, bool validated = false, string scope = "") =>
        _cache.ReadAsync(new CacheKey(Sales, kind, scope), Live, validated ? Validator : null, CancellationToken.None);

    [Fact]
    public async Task AMiss_ReadsTheServer_AndKeepsIt_ThenAHitDoesnt()
    {
        Assert.Equal("first", await Read(Sizes));
        _value = "second";
        Assert.Equal("first", await Read(Sizes));
        Assert.Equal(1, _liveReads);
    }

    [Fact]
    public async Task TheScopeSays_LiveThenCached_WithWhenItWasRead()
    {
        using (var first = CacheScope.Begin(live: false))
        {
            await Read(Sizes);
            Assert.Equal(CacheSummaryKind.Live, first.Summary.Kind);
            Assert.Equal(Noon.UtcDateTime, first.Summary.LiveUtc);
        }

        _time.Advance(TimeSpan.FromMinutes(20));
        using var second = CacheScope.Begin(live: false);
        await Read(Sizes);
        Assert.Equal(CacheSummaryKind.Cached, second.Summary.Kind);
        Assert.Equal(Noon.UtcDateTime, second.Summary.OldestCachedUtc);
    }

    // Rule 1: Refresh.
    [Fact]
    public async Task ALiveScope_ReadsTheServer_AndReplacesTheEntry()
    {
        await Read(Sizes);
        _value = "refreshed";
        _time.Advance(TimeSpan.FromMinutes(5));

        using (var refresh = CacheScope.Begin(live: true))
        {
            Assert.Equal("refreshed", await Read(Sizes));
            Assert.Equal(CacheSummaryKind.Live, refresh.Summary.Kind);
        }
        _value = "not read";
        using var after = CacheScope.Begin(live: false);
        Assert.Equal("refreshed", await Read(Sizes));
        Assert.Equal(Noon.UtcDateTime.AddMinutes(5), after.Summary.OldestCachedUtc);
        Assert.Equal(2, _liveReads);
    }

    // Rule 2: the validator.
    [Fact]
    public async Task AMatchingValidator_ServesTheCache_AsVerified()
    {
        await Read(Sizes, validated: true);
        _time.Advance(TimeSpan.FromMinutes(1));

        using var scope = CacheScope.Begin(live: false);
        Assert.Equal("first", await Read(Sizes, validated: true));
        Assert.Equal(CacheSummaryKind.Verified, scope.Summary.Kind);
        Assert.Equal(Noon.UtcDateTime.AddMinutes(1), scope.Summary.VerifiedUtc);
        Assert.Equal(1, _liveReads);
        Assert.Equal(1, _validatorReads);
    }

    [Fact]
    public async Task AValidatorThatChanged_ReadsTheServerAgain()
    {
        await Read(Sizes, validated: true);
        _validator = "v2";
        _value     = "after the restart";

        Assert.Equal("after the restart", await Read(Sizes, validated: true));
        Assert.Equal(2, _liveReads);
        // Kept with the new validator.
        Assert.Equal("after the restart", await Read(Sizes, validated: true));
        Assert.Equal(2, _liveReads);
    }

    [Fact]
    public async Task AValidatorThatCouldntBeRead_NeverServesTheCache_EvenAnEntryKeptWithoutOne()
    {
        // Kept when the validator couldn't be read (#258): no hash to compare.
        _validator = null;
        await Read(Sizes, validated: true);
        _value = "second";

        Assert.Equal("second", await Read(Sizes, validated: true));
        Assert.Equal(2, _liveReads);
    }

    // Rule 3: the maximum age.
    [Theory]
    [InlineData(CacheFreshness.Short, 14, false)]
    [InlineData(CacheFreshness.Short, 16, true)]
    [InlineData(CacheFreshness.Normal, 59, false)]
    [InlineData(CacheFreshness.Normal, 61, true)]
    [InlineData(CacheFreshness.Long, 359, false)]
    [InlineData(CacheFreshness.Long, 361, true)]
    public async Task AnEntryPastItsKindsMaximumAge_IsNeverShown_TheServerIsRead(CacheFreshness freshness, int minutes, bool readAgain)
    {
        _settings = new CacheSettings(Freshness: freshness);
        await Read(Sizes);
        _time.Advance(TimeSpan.FromMinutes(minutes));
        _value = "newer";

        Assert.Equal(readAgain ? "newer" : "first", await Read(Sizes));
        Assert.Equal(readAgain ? 2 : 1, _liveReads);
    }

    [Fact]
    public async Task AnImmutableKind_NeverExpires()
    {
        await Read(Text);
        _time.Advance(TimeSpan.FromDays(400));
        Assert.Equal("first", await Read(Text));
        Assert.Equal(1, _liveReads);
    }

    // Rule 5: a permission failure.
    [Fact]
    public async Task APermissionFailure_DropsThatConnectionsEntriesOfTheKind()
    {
        await Read(Sizes, scope: "Sales");
        await Read(Sizes, scope: "HR");
        await Read(Text);

        using (CacheScope.Begin(live: true))
            await Assert.ThrowsAsync<WaitStatsException>(() => _cache.ReadAsync<string>(
                new CacheKey(Sales, Sizes, "Sales"), _ => throw PermissionDenied(), null, CancellationToken.None));

        Assert.Null(_cache.Store.Get<string>(new CacheKey(Sales, Sizes, "HR")));
        Assert.NotNull(_cache.Store.Get<string>(new CacheKey(Sales, Text)));
    }

    private static WaitStatsException PermissionDenied() =>
        new("IndexRepository", "GetIndexHealthAsync", new InvalidOperationException("VIEW SERVER STATE permission was denied"),
            SqlFailure.Classify(300, "VIEW SERVER STATE permission was denied on object 'server', database 'master'."));

    [Fact]
    public async Task AnotherFailure_KeepsTheEntries_AndIsThrown()
    {
        await Read(Sizes);
        using (CacheScope.Begin(live: true))
            await Assert.ThrowsAsync<TimeoutException>(() => _cache.ReadAsync<string>(
                new CacheKey(Sales, Sizes), _ => throw new TimeoutException(), null, CancellationToken.None));
        Assert.NotNull(_cache.Store.Get<string>(new CacheKey(Sales, Sizes)));
    }

    // ── Settings ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Off_ReadsTheServer_WritesNothing_AndTellsTheScopeNothing()
    {
        _settings = new CacheSettings(Enabled: false);
        using var scope = CacheScope.Begin(live: false);
        await Read(Sizes);
        await Read(Sizes);

        Assert.Equal(2, _liveReads);
        Assert.False(File.Exists(_files.CachePath));
        Assert.Null(scope.Summary.Kind);
    }

    [Theory]
    [InlineData(QueryTextStorage.Full, true, true, true, true)]
    [InlineData(QueryTextStorage.WithoutLiterals, true, true, false, true)]
    [InlineData(QueryTextStorage.Off, true, false, false, true)]
    [InlineData(QueryTextStorage.Full, false, false, false, false)]
    public void WhatIsCached_FollowsTheQueryTextSetting_AndCacheSensitive(QueryTextStorage text, bool sensitive,
                                                                          bool queryText, bool plans, bool steps)
    {
        var settings = new CacheSettings(CacheSensitive: sensitive, QueryText: text);
        Assert.True(settings.Allows(Sizes));
        Assert.Equal(queryText, settings.Allows(Text));
        Assert.Equal(plans, settings.Allows(Plans));
        Assert.Equal(steps, settings.Allows(Steps));
    }

    [Fact]
    public async Task AKindTheSettingsDontAllow_IsReadLive_AndNotKept()
    {
        _settings = new CacheSettings(CacheSensitive: false);
        await Read(Text);
        await Read(Text);
        Assert.Equal(2, _liveReads);
        Assert.Equal(0, _cache.Store.Count);
    }

    // Rule 6: stricter privacy drops the affected entries straight away.
    [Theory]
    [InlineData(QueryTextStorage.Full, true, QueryTextStorage.WithoutLiterals, true, new[] { "query-text", "plans" })]
    [InlineData(QueryTextStorage.WithoutLiterals, true, QueryTextStorage.Off, true, new[] { "query-text", "plans" })]
    [InlineData(QueryTextStorage.Full, true, QueryTextStorage.Full, false, new[] { "query-text", "plans", "histogram" })]
    [InlineData(QueryTextStorage.WithoutLiterals, true, QueryTextStorage.Full, true, new string[0])]
    public async Task StricterPrivacy_DeletesWhatItNoLongerAllows(QueryTextStorage textBefore, bool sensitiveBefore,
                                                                  QueryTextStorage textAfter, bool sensitiveAfter, string[] deleted)
    {
        _settings = new CacheSettings(QueryText: QueryTextStorage.Full);
        foreach (var kind in Kinds)
            await Read(kind);

        _cache.ApplySettings(new CacheSettings(CacheSensitive: sensitiveBefore, QueryText: textBefore),
                             new CacheSettings(CacheSensitive: sensitiveAfter, QueryText: textAfter), Kinds);

        foreach (var kind in Kinds)
            Assert.Equal(!deleted.Contains(kind.Name), _cache.Store.Get<string>(new CacheKey(Sales, kind)) is not null);
    }

    [Fact]
    public async Task TurnedOffWhileItRead_ItsResultIsntKept()
    {
        var result = await _cache.ReadAsync(new CacheKey(Sales, Sizes), _ =>
        {
            // Settings → Cache turned off (and cache.db cleared) while the server was being read.
            _settings = new CacheSettings(Enabled: false);
            return Task.FromResult(new Fresh<string>("rows", null));
        }, null, CancellationToken.None);

        Assert.Equal("rows", result);
        Assert.Equal(0, _cache.Store.Count);
    }

    [Fact]
    public async Task TurningItOff_DeletesCacheDb()
    {
        await Read(Sizes);
        Assert.True(File.Exists(_files.CachePath));
        _cache.ApplySettings(new CacheSettings(), new CacheSettings(Enabled: false), Kinds);
        Assert.False(File.Exists(_files.CachePath));
    }

    [Fact]
    public async Task AShorterFreshness_PurgesWhatIsNowTooOld()
    {
        await Read(Sizes);
        _time.Advance(TimeSpan.FromMinutes(30));
        _cache.ApplySettings(new CacheSettings(), new CacheSettings(Freshness: CacheFreshness.Short), Kinds);
        Assert.Equal(0, _cache.Store.Count);
    }

    // Rule 4: the connection is deleted or its server changed.
    [Fact]
    public async Task ForgetConnection_DropsItsEntries()
    {
        await Read(Sizes);
        await Read(Text);
        await _cache.ForgetConnectionAsync(Sales);
        Assert.Equal(0, _cache.Store.Count);
    }

    [Fact]
    public async Task AKindNoPageShows_IsCached_ButTheScopeIsntTold()
    {
        using var scope = CacheScope.Begin(live: false);
        await Read(Internal);
        await Read(Internal);
        Assert.Equal(1, _liveReads);
        Assert.Null(scope.Summary.Kind);
    }

    [Fact]
    public void Ages_AreTheStorysTable()
    {
        Assert.Equal(TimeSpan.FromDays(7), CacheAges.MaxAge(CacheAgeClass.ServerInfo, CacheFreshness.Normal));
        Assert.Equal(TimeSpan.FromDays(1), CacheAges.MaxAge(CacheAgeClass.ServerInfo, CacheFreshness.Short));
        Assert.Equal(TimeSpan.FromDays(30), CacheAges.MaxAge(CacheAgeClass.ServerInfo, CacheFreshness.Long));
        Assert.Equal(TimeSpan.FromHours(12), CacheAges.MaxAge(CacheAgeClass.FragmentationScan, CacheFreshness.Normal));
        Assert.Equal(TimeSpan.FromHours(1), CacheAges.MaxAge(CacheAgeClass.CatalogSnapshot, CacheFreshness.Normal));
        Assert.Equal(TimeSpan.FromMinutes(30), CacheAges.MaxAge(CacheAgeClass.UsageStats, CacheFreshness.Normal));
        Assert.Null(CacheAges.MaxAge(CacheAgeClass.Immutable, CacheFreshness.Short));
        Assert.Equal("7 d", CacheAges.Describe(TimeSpan.FromDays(7)));
        Assert.Equal("12 h", CacheAges.Describe(TimeSpan.FromHours(12)));
        Assert.Equal("15 min", CacheAges.Describe(TimeSpan.FromMinutes(15)));
        Assert.Equal(200, CacheSettings.NormalizeSizeLimit(null));
        Assert.Equal(200, CacheSettings.NormalizeSizeLimit(10));
        Assert.Equal(2000, CacheSettings.NormalizeSizeLimit(2000));
    }

    [Fact]
    public void AScope_IsCurrentOnlyUntilDisposed_AndRecordsNothingAfter()
    {
        Assert.Null(CacheScope.Current);
        var scope = CacheScope.Begin(live: true);
        Assert.Same(scope, CacheScope.Current);
        scope.Dispose();
        Assert.Null(CacheScope.Current);
        scope.Record(new CacheRead(Sizes, CacheSource.Cache, Noon.UtcDateTime));
        Assert.Null(scope.Summary.Kind);
    }

    [Fact]
    public void TheSummary_IsPartlyCached_WhenSomeCameFromTheServer()
    {
        var at = Noon.UtcDateTime;
        Assert.Equal(CacheSummaryKind.PartlyCached, new CacheReadSummary(
            [new(Sizes, CacheSource.Cache, at), new(Text, CacheSource.Live, at)]).Kind);
        Assert.Equal(CacheSummaryKind.PartlyCached, new CacheReadSummary([new(Sizes, CacheSource.Partly, at)]).Kind);
        Assert.Equal(CacheSummaryKind.Cached, new CacheReadSummary(
            [new(Sizes, CacheSource.Cache, at), new(Text, CacheSource.Verified, at, at)]).Kind);
    }
}
