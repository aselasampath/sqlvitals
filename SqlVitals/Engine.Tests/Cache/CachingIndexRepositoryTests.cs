using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>
/// Index Health and Stale Statistics through the cache (#258): everything is checked against the
/// connection's database (which one, a restore, an index created or rebuilt); the index lists and
/// stale statistics against the server's start time too, and stale statistics against the newest
/// statistics update.
/// </summary>
public sealed class CachingIndexRepositoryTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly Guid Hr    = Guid.Parse("0b6a3c1e-7d0f-4b52-8e33-9c1f2a7d4e02");
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Started = new(2026, 11, 1, 8, 0, 0);
    private static readonly DateTime Created = new(2025, 3, 14, 9, 30, 0);
    private static readonly DateTime Captured = new(2026, 12, 1, 13, 0, 0);

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Noon);
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;
    private readonly FakeIndexes _indexes = new();
    private readonly FakeServer _server = new();

    public CachingIndexRepositoryTests() =>
        _cache = new ResultCache(_files.Store(time: _time), () => _settings, _time);

    public void Dispose() => _files.Dispose();

    // A new session: a new connection's repositories, over the same cache.db.
    private CachingIndexRepository Session(Guid? connection = null) => new(_indexes, _server, _cache, connection ?? Sales);

    // Everything Index Health and Stale Statistics read, as opening both pages does.
    private static async Task ReadAll(CachingIndexRepository repo)
    {
        await repo.GetIndexHealthAsync();
        await repo.GetDuplicateIndexesAsync();
        await repo.GetIndexUsagePatternsAsync();
        await repo.GetIndexFragmentationAsync();
        await repo.GetStaleStatisticsAsync();
    }

    // ── The acceptance criteria ───────────────────────────────────────────

    [Fact]
    public async Task WithAValidEntry_OpeningIndexHealth_RunsNoFragmentationScan()
    {
        await ReadAll(Session());
        var (identities, databases) = (_server.IdentityReads, _server.DatabaseIdentityReads);

        using var scope = CacheScope.Begin(live: false);
        var rows = (await Session().GetIndexFragmentationAsync()).ToList();

        Assert.Equal(1, _indexes.FragmentationScans);
        Assert.Equal(_indexes.Fragmentation, rows);
        // Checked against the database, which costs one cheap query; not against the server.
        Assert.Equal((identities, databases + 1), (_server.IdentityReads, _server.DatabaseIdentityReads));
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheKind.IndexFragmentation, CacheSource.Verified, Noon.UtcDateTime), (read.Kind, read.Source, read.AsOfUtc));
    }

    [Fact]
    public async Task ARestart_ReadsMissingUnusedUsageAndStaleStatisticsAgain_ButNotTheFragmentation()
    {
        await ReadAll(Session());
        _server.StartedAt = Started.AddDays(30);

        await ReadAll(Session());

        Assert.Equal((2, 2, 2), (_indexes.HealthReads, _indexes.UsageReads, _indexes.StaleReads));
        Assert.Equal(2, _indexes.DuplicateReads);
        Assert.Equal(1, _indexes.FragmentationScans);
    }

    [Fact]
    public async Task SuggestionsNotCompared_AreShown_ButNotKept()
    {
        _indexes.Missing[0] = _indexes.Missing[0] with { Match = MissingIndexMatch.NotCompared };
        Assert.Single((await Session().GetIndexHealthAsync()).Missing);
        await Session().GetIndexHealthAsync();
        Assert.Equal(2, _indexes.HealthReads);

        _indexes.Missing[0] = _indexes.Missing[0] with { Match = MissingIndexMatch.New };
        await Session().GetIndexHealthAsync();
        await Session().GetIndexHealthAsync();
        Assert.Equal(3, _indexes.HealthReads);
    }

    [Fact]
    public async Task WhatDecidesAnAutomaticUpdate_Changed_ReadsTheStaleStatisticsAgain()
    {
        await ReadAll(Session());
        _server.AutoUpdateStatistics = false;
        await ReadAll(Session());
        _server.CompatibilityLevel = 120;
        await ReadAll(Session());

        Assert.Equal((1, 3), (_indexes.HealthReads, _indexes.StaleReads));
    }

    [Fact]
    public async Task ARestoreOfTheDatabase_ReadsEverythingAgain()
    {
        await ReadAll(Session());
        _server.CreatedAt = Created.AddYears(1);

        await ReadAll(Session());

        Assert.Equal((2, 2, 2, 2), (_indexes.HealthReads, _indexes.UsageReads, _indexes.FragmentationScans, _indexes.StaleReads));
    }

    [Fact]
    public async Task AnIndexCreatedOrRebuilt_ReadsEverythingAgain()
    {
        // sys.objects.modify_date of its table moves on.
        await ReadAll(Session());
        _server.SchemaChangedAt = Created.AddDays(600);

        await ReadAll(Session());

        Assert.Equal((2, 2, 2, 2), (_indexes.HealthReads, _indexes.UsageReads, _indexes.FragmentationScans, _indexes.StaleReads));
    }

    [Fact]
    public async Task AnUpdateStatistics_ReadsTheStaleStatisticsAgain_AndNothingElse()
    {
        await ReadAll(Session());
        _server.StatisticsUpdatedAt = Captured.AddMinutes(5);

        await ReadAll(Session());

        Assert.Equal(2, _indexes.StaleReads);
        Assert.Equal((1, 1, 1), (_indexes.HealthReads, _indexes.UsageReads, _indexes.FragmentationScans));
    }

    [Fact]
    public async Task AnIdentityQueryWithoutARow_ReadsLive_AndIsntReused()
    {
        _server.DatabaseIdentityFails = new InvalidOperationException("The server didn't list the connection's database.");
        await Session().GetIndexFragmentationAsync();
        await Session().GetStaleStatisticsAsync();
        await Session().GetIndexFragmentationAsync();
        await Session().GetStaleStatisticsAsync();
        Assert.Equal((2, 2), (_indexes.FragmentationScans, _indexes.StaleReads));
    }

    [Theory]
    [InlineData(1, 1)]   // its Records were always 0 (#316): scanned again, not shown
    [InlineData(2, 0)]   // the same entry in this version's shape is what's shown
    public async Task AFragmentationScanOfVersion1_IsReadAgain(int version, int scans)
    {
        var old = CacheKind.IndexFragmentation with { SchemaVersion = version };
        _cache.Store.Put(new CacheKey(Sales, old, CachingIndexRepository.FragmentationScope(10, 1000)), new List<IndexFragmentation> { Frag("IX_Old", 50) with { RecordCount = 0 } },
                         (await _server.GetDatabaseIdentityAsync()).Validator, Noon.UtcDateTime, _settings.SizeLimitBytes);

        var rows = (await Session().GetIndexFragmentationAsync()).ToList();

        Assert.Equal(scans, _indexes.FragmentationScans);
        Assert.Equal(scans == 0, rows.Exists(r => r.IndexName == "IX_Old"));
        Assert.Equal(scans == 0, rows.Exists(r => r.RecordCount == 0));
    }

    [Fact]
    public async Task ARestoreOfTheDatabase_ScansItAgain()
    {
        await Session().GetIndexFragmentationAsync();
        _server.CreatedAt = Created.AddYears(1);
        _indexes.Fragmentation = [Frag("IX_Orders_Date", 3.5)];

        var rows = (await Session().GetIndexFragmentationAsync()).ToList();

        Assert.Equal(2, _indexes.FragmentationScans);
        Assert.Equal(3.5, Assert.Single(rows).FragmentationPercent);
    }

    [Fact]
    public async Task AnotherDatabaseBehindTheConnection_ReadsEverythingAgain()
    {
        // A connection without a database follows the login's default, which can change.
        await ReadAll(Session());
        _server.Database = "SalesArchive";

        await ReadAll(Session());

        Assert.Equal((2, 2, 2, 2), (_indexes.HealthReads, _indexes.UsageReads, _indexes.FragmentationScans, _indexes.StaleReads));
    }

    [Fact]
    public async Task OtherCriteria_AreAnotherEntry()
    {
        await Session().GetIndexFragmentationAsync(10, 1000);
        await Session().GetIndexFragmentationAsync(30, 1000);
        await Session().GetIndexFragmentationAsync(10, 500);
        Assert.Equal(3, _indexes.FragmentationScans);

        // Back to the first: still kept.
        await Session().GetIndexFragmentationAsync(10, 1000);
        Assert.Equal(3, _indexes.FragmentationScans);
        Assert.Equal(new List<(double, long)> { (10, 1000), (30, 1000), (10, 500) }, _indexes.Criteria);
    }

    [Fact]
    public async Task ALiveRead_ScansTheServer_AndItsTimeIsWhatTheNextReadSays()
    {
        await Session().GetIndexFragmentationAsync();
        _time.Advance(TimeSpan.FromHours(3));

        using (var refresh = CacheScope.Begin(live: true))
        {
            await Session().GetIndexFragmentationAsync();
            Assert.Equal(CacheSource.Live, Assert.Single(refresh.Summary.Reads).Source);
        }
        Assert.Equal(2, _indexes.FragmentationScans);

        using var next = CacheScope.Begin(live: false);
        await Session().GetIndexFragmentationAsync();
        Assert.Equal(Noon.AddHours(3).UtcDateTime, Assert.Single(next.Summary.Reads).AsOfUtc);
        Assert.Equal(2, _indexes.FragmentationScans);
    }

    // ── Ages, settings, failures ──────────────────────────────────────────

    [Theory]
    [InlineData(11, 1)]
    [InlineData(13, 2)]
    public async Task TheScan_IsKeptForTwelveHours_ByDefault(int hours, int scans)
    {
        await Session().GetIndexFragmentationAsync();
        _time.Advance(TimeSpan.FromHours(hours));
        await Session().GetIndexFragmentationAsync();
        Assert.Equal(scans, _indexes.FragmentationScans);
    }

    [Theory]
    [InlineData(29, 1)]
    [InlineData(31, 2)]
    public async Task UsageAndStaleStatistics_AreKeptForThirtyMinutes_ByDefault(int minutes, int reads)
    {
        await ReadAll(Session());
        _time.Advance(TimeSpan.FromMinutes(minutes));
        await ReadAll(Session());
        Assert.Equal((reads, reads, reads), (_indexes.HealthReads, _indexes.UsageReads, _indexes.StaleReads));
    }

    [Fact]
    public async Task WhatComesBack_IsWhatWasRead()
    {
        var first = Session();
        var (missing, unused) = await first.GetIndexHealthAsync();
        await ReadAll(first);

        var second = Session();
        var (cachedMissing, cachedUnused) = await second.GetIndexHealthAsync();

        Assert.Equal(missing, cachedMissing);
        Assert.Equal(unused, cachedUnused);
        Assert.Equal(_indexes.Duplicates, await second.GetDuplicateIndexesAsync());
        Assert.Equal(1, _indexes.DuplicateReads);
        Assert.Equal(_indexes.Usage, await second.GetIndexUsagePatternsAsync());
        Assert.Equal(_indexes.Stale, await second.GetStaleStatisticsAsync());
        Assert.Equal(1, _indexes.HealthReads);
    }

    [Fact]
    public async Task EachConnection_HasItsOwnEntries()
    {
        await ReadAll(Session(Sales));
        await ReadAll(Session(Hr));
        Assert.Equal(2, _indexes.FragmentationScans);
        Assert.Equal(2, _indexes.StaleReads);
    }

    [Fact]
    public async Task WithTheCacheOff_ItReadsTheServerAsBefore_WithoutTheValidators()
    {
        _settings = new CacheSettings(Enabled: false);
        await ReadAll(Session());
        await ReadAll(Session());
        Assert.Equal((2, 2, 2, 2), (_indexes.HealthReads, _indexes.UsageReads, _indexes.FragmentationScans, _indexes.StaleReads));
        Assert.Equal((0, 0), (_server.IdentityReads, _server.DatabaseIdentityReads));
    }

    [Fact]
    public async Task AQueryErrorReadingTheDatabase_ScansLive_AndTheScanIsntReused()
    {
        _server.DatabaseIdentityFails = Failure(-2, "Execution Timeout Expired.");
        await Session().GetIndexFragmentationAsync();
        await Session().GetIndexFragmentationAsync();
        Assert.Equal(2, _indexes.FragmentationScans);

        // Once it can be read again, the scan made then is kept.
        _server.DatabaseIdentityFails = null;
        await Session().GetIndexFragmentationAsync();
        await Session().GetIndexFragmentationAsync();
        Assert.Equal(3, _indexes.FragmentationScans);
    }

    [Fact]
    public async Task AServerThatCantBeReached_FailsOnce_WithoutScanning()
    {
        _server.DatabaseIdentityFails = Failure(53, "A network-related or instance-specific error occurred.");
        await Assert.ThrowsAsync<WaitStatsException>(() => Session().GetIndexFragmentationAsync());
        Assert.Equal(0, _indexes.FragmentationScans);
    }

    [Fact]
    public async Task AFailedCheck_OnAHit_ReadsTheDatabaseIdentityOnce()
    {
        await Session().GetIndexFragmentationAsync();
        _server.DatabaseIdentityFails = Failure(-2, "Execution Timeout Expired.");

        await Session().GetIndexFragmentationAsync();

        Assert.Equal(2, _indexes.FragmentationScans);
        Assert.Equal(2, _server.DatabaseIdentityReads);
    }

    [Fact]
    public async Task APermissionFailure_ForgetsThatConnectionsScans()
    {
        await Session().GetIndexFragmentationAsync(10, 1000);
        await Session().GetIndexFragmentationAsync(30, 1000);
        _indexes.ScanFails = new WaitStatsException("IndexRepository", "GetIndexFragmentationAsync",
            new InvalidOperationException("VIEW DATABASE STATE permission denied"), SqlFailure.Classify(297, "permission denied"));

        using (CacheScope.Begin(live: true))
            await Assert.ThrowsAsync<WaitStatsException>(() => Session().GetIndexFragmentationAsync(10, 1000));

        _indexes.ScanFails = null;
        await Session().GetIndexFragmentationAsync(30, 1000);
        Assert.Equal(4, _indexes.FragmentationScans);
    }

    [Fact]
    public void TheScope_IsTheCriteria_InvariantAndExact()
    {
        Assert.Equal("10|1000", CachingIndexRepository.FragmentationScope(10, 1000));
        Assert.Equal("12.5|250", CachingIndexRepository.FragmentationScope(12.5, 250));
        Assert.NotEqual(CachingIndexRepository.FragmentationScope(0.1 + 0.2, 1), CachingIndexRepository.FragmentationScope(0.3, 1));
    }

    [Fact]
    public void TheDatabaseValidator_JoinsItsIdNameAndCreateDate()
    {
        Assert.Equal("5|Sales|2025-03-14T09:30:00.0000000|-", new DatabaseIdentity(5, "Sales", Created).Validator);
        var identity = new DatabaseIdentity(5, "Sales", Created, Created.AddDays(1), Created.AddDays(2));
        Assert.Equal("5|Sales|2025-03-14T09:30:00.0000000|2025-03-15T09:30:00.0000000", identity.Validator);
        Assert.Equal($"{identity.Validator}|2025-03-16T09:30:00.0000000|-|-", identity.StatisticsValidator);
        Assert.Equal($"{identity.Validator}|2025-03-16T09:30:00.0000000|160|True", (identity with { CompatibilityLevel = 160, AutoUpdateStatistics = true }).StatisticsValidator);
    }

    [Fact]
    public void TheKinds_AreKnown_AndShownByTheirPages()
    {
        CacheKind[] kinds = [CacheKind.IndexHealth, CacheKind.IndexDuplicates, CacheKind.IndexUsage, CacheKind.IndexFragmentation, CacheKind.StaleStatistics];
        Assert.All(kinds, k => Assert.Same(k, CacheKind.Find(k.Name)));
        Assert.All(kinds, k => Assert.True(k.Shown));
        Assert.Equal(CacheAgeClass.FragmentationScan, CacheKind.IndexFragmentation.Age);
        Assert.Equal(new[] { CacheAgeClass.UsageStats }, kinds.Where(k => k != CacheKind.IndexFragmentation).Select(k => k.Age).Distinct());
    }

    [Fact]
    public void WaitStatsRepository_HandsIndexCallsToItsDecorator()
    {
        IIndexRepository? made = null;
        var repo = new WaitStatsRepository(new SqlTarget(""), new ServerCapabilitiesCache(),
            new RepositoryDecorators(Index: (inner, server) => made = new CachingIndexRepository(inner, server, _cache, Sales)));
        Assert.NotNull(repo);
        Assert.IsType<CachingIndexRepository>(made);
    }

    private static WaitStatsException Failure(int number, string message) =>
        new("ServerRepository", "GetDatabaseIdentityAsync", new InvalidOperationException(message), SqlFailure.Classify(number, message));

    private static IndexFragmentation Frag(string index, double pct) =>
        new("dbo", "Orders", index, "NONCLUSTERED INDEX", pct, 120_000, 48_000_000, "Sales", pct >= 30 ? "Rebuild" : "Reorganize", Captured);

    /// <summary>The index DMVs: what each read returns, and how often each was read.</summary>
    private sealed class FakeIndexes : IIndexRepository
    {
        public List<MissingIndex> Missing { get; } =
            [new("Sales", "dbo", "Orders", "[CustomerId]", null, "[Total]", 12, 31_000, 4, Captured, null, 41.2, 88.5, 1_129_000, "CRITICAL",
                 "CREATE INDEX IX ON dbo.Orders ([CustomerId]) INCLUDE ([Total]);", Captured) { Match = MissingIndexMatch.Extend, ExistingIndex = "IX_Mine", KeyColumnsToAdd = "[CustomerId]", IncludeColumnsToAdd = "[Total]", OverlappingOthers = 1 }];
        public List<UnusedIndex> Unused { get; } =
            [new("Sales", "dbo", "Orders", "IX_Orders_Legacy", "NONCLUSTERED", false, false, false, 0, 0, 0, 912_000, null, null, Captured, 0, 48_000_000, Captured)];
        public List<DuplicateIndex> Duplicates { get; } =
            [new("Sales", "dbo", "Orders", "IX_A", IndexRedundancy.Duplicate, "IX_B", "Keep IX_B.", "[Customer]", null, "([Open]=(1))", 2048, 5, 90,
                 "[Customer]", null, 1024, 9, 90, true, Captured)];
        public List<IndexUsagePattern> Usage { get; } =
            [new("Orders", "PK_Orders", "CLUSTERED", 4_000_000, 120, 0, 900_000, Captured, Captured, null, Captured, "Healthy", "Sales", Captured)];
        public List<IndexFragmentation> Fragmentation { get; set; } = [Frag("IX_Orders_Date", 41.5), Frag("IX_Orders_Cust", 18)];
        public List<StaleStatistic> Stale { get; } =
            [new("dbo", "Orders", "_WA_Sys_00000002", null, null, null, null, 0, 120_000, false, true, false, "Sales", Captured) { CompatibilityLevel = 150, AutoUpdateOn = false, NoRecompute = true }];

        public int HealthReads { get; private set; }
        public int UsageReads { get; private set; }
        public int DuplicateReads { get; private set; }
        public int FragmentationScans { get; private set; }
        public int StaleReads { get; private set; }
        public List<(double, long)> Criteria { get; } = [];
        public WaitStatsException? ScanFails { get; set; }

        public Task<(IEnumerable<MissingIndex> Missing, IEnumerable<UnusedIndex> Unused)> GetIndexHealthAsync(CancellationToken cancellationToken = default)
        {
            HealthReads++;
            return Task.FromResult<(IEnumerable<MissingIndex>, IEnumerable<UnusedIndex>)>((Missing, Unused));
        }

        public Task<IEnumerable<DuplicateIndex>> GetDuplicateIndexesAsync(CancellationToken cancellationToken = default)
        {
            DuplicateReads++;
            return Task.FromResult<IEnumerable<DuplicateIndex>>(Duplicates);
        }

        public Task<IEnumerable<IndexUsagePattern>> GetIndexUsagePatternsAsync(CancellationToken cancellationToken = default)
        {
            UsageReads++;
            return Task.FromResult<IEnumerable<IndexUsagePattern>>(Usage);
        }

        public Task<IEnumerable<IndexFragmentation>> GetIndexFragmentationAsync(double minFragmentationPercent = 10, long minPageCount = 1000,
                                                                               CancellationToken cancellationToken = default)
        {
            FragmentationScans++;
            if (!Criteria.Contains((minFragmentationPercent, minPageCount)))
                Criteria.Add((minFragmentationPercent, minPageCount));
            return ScanFails is { } failure
                ? Task.FromException<IEnumerable<IndexFragmentation>>(failure)
                : Task.FromResult<IEnumerable<IndexFragmentation>>(Fragmentation);
        }

        public Task<IEnumerable<StaleStatistic>> GetStaleStatisticsAsync(CancellationToken cancellationToken = default)
        {
            StaleReads++;
            return Task.FromResult<IEnumerable<StaleStatistic>>(Stale);
        }
    }

    /// <summary>The server's and the database's identity, and how often each was asked.</summary>
    private sealed class FakeServer : IServerRepository
    {
        public DateTime? StartedAt { get; set; } = Started;
        public string Database { get; set; } = "Sales";
        public DateTime CreatedAt { get; set; } = Created;
        public DateTime? SchemaChangedAt { get; set; } = Created.AddDays(30);
        public DateTime? StatisticsUpdatedAt { get; set; } = Captured;
        public int CompatibilityLevel { get; set; } = 150;
        public bool AutoUpdateStatistics { get; set; } = true;
        public int IdentityReads { get; private set; }
        public int DatabaseIdentityReads { get; private set; }
        public Exception? DatabaseIdentityFails { get; set; }

        public Task<ServerIdentity> GetServerIdentityAsync(CancellationToken cancellationToken = default)
        {
            IdentityReads++;
            return Task.FromResult(new ServerIdentity("Microsoft SQL Server 2022 (RTM-CU15)", StartedAt));
        }

        public Task<DatabaseIdentity> GetDatabaseIdentityAsync(CancellationToken cancellationToken = default)
        {
            DatabaseIdentityReads++;
            return DatabaseIdentityFails is { } failure
                ? Task.FromException<DatabaseIdentity>(failure)
                : Task.FromResult(new DatabaseIdentity(Database == "Sales" ? 5 : 9, Database, CreatedAt, SchemaChangedAt, StatisticsUpdatedAt,
                                                         CompatibilityLevel, AutoUpdateStatistics));
        }

        public Task<ServerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The index cache never asks for the capabilities.");

        public Task<bool> IsAzureSqlDatabaseAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The index cache never asks for the edition.");

        public Task<bool> SupportsOnlineIndexRebuildAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The index cache never asks for the edition.");

        public Task<PermissionProbe> CheckPermissionsAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The index cache never checks permissions.");
    }
}
