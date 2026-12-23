using System.IO.Compression;
using System.Text;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.TableStatistics;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>
/// Table Statistics through the cache (#260): a statistic's histogram and density are kept until
/// its last_updated changes, and its header is always read live, so a locked table says Locked; the
/// table list is checked against the database, shown past its maximum age while the page reads it
/// again, and never keeps a lock; a table's indexes are checked against the table and the server's start.
/// </summary>
public sealed class CachingTableStatisticsRepositoryTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Db = "SalesDb";
    private const int Orders = 101, Customers = 102, Stats = 2;

    // A real value from the table: an email in a histogram step.
    private const string SecretKey = "ada.lovelace@example.com";

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Noon);
    private readonly RecordingProtector _protector = new();
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;
    private readonly FakeTables _server = new();

    public CachingTableStatisticsRepositoryTests() =>
        _cache = new ResultCache(_files.Store(_protector, _time), () => _settings, _time);

    public void Dispose() => _files.Dispose();

    // A new session: a new connection's repositories, over the same cache.db.
    private CachingTableStatisticsRepository Session() => new(_server, _cache, Sales);

    private Task<StatisticsDetails> Open(CachingTableStatisticsRepository? repo = null) =>
        (repo ?? Session()).GetStatisticsDetailsAsync(Db, Orders, Stats);

    // ── Histogram and density ─────────────────────────────────────────────

    [Fact]
    public async Task ReopeningAStatistic_ThatHasntBeenUpdated_ReadsNoHistogramOrDensity()
    {
        var first = await Open();

        using var scope = CacheScope.Begin(live: false);
        var again = await Open();

        Assert.Equal(1, _server.BodyReads);
        Assert.Equal(2, _server.HeaderReads);
        Assert.Equal(first.Histogram, again.Histogram);
        Assert.Equal(first.Density, again.Density);
        // The header is the server's now: its modifications moved on, and the page shows them.
        Assert.Equal(_server.Properties, again.Properties);
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheKind.StatisticsHistogram, CacheSource.Verified, Noon.UtcDateTime), (read.Kind, read.Source, read.AsOfUtc));
    }

    [Fact]
    public async Task AfterUpdateStatistics_TheNextOpen_ReadsTheNewHistogram()
    {
        await Open();
        _server.Properties = _server.Properties with { LastUpdated = _server.Properties.LastUpdated!.Value.AddHours(1), Rows = 2_000 };
        _server.Histogram = [new HistogramStep(1, "zz", 0, 2_000, 0, 1)];

        using var scope = CacheScope.Begin(live: false);
        var again = await Open();

        Assert.Equal(2, _server.BodyReads);
        Assert.Equal(_server.Histogram, again.Histogram);
        Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);

        // And that one is kept in its place.
        await Open();
        Assert.Equal(2, _server.BodyReads);
    }

    [Fact]
    public async Task ALockedTable_ShowsLocked_NotTheHistogramFromBefore_AndKeepsIt()
    {
        await Open();
        _server.Locked = true;

        var locked = await Open();

        Assert.True(locked.IsLocked);
        Assert.Empty(locked.Histogram);
        Assert.Empty(locked.Density);
        Assert.Equal(1, _server.BodyReads);

        // Once the lock is gone, what was kept still holds.
        _server.Locked = false;
        using var scope = CacheScope.Begin(live: false);
        Assert.NotEmpty((await Open()).Histogram);
        Assert.Equal(1, _server.BodyReads);
        Assert.Equal(CacheSource.Verified, Assert.Single(scope.Summary.Reads).Source);
    }

    [Fact]
    public async Task Refresh_ReadsTheHistogram_AndReplacesWhatWasKept()
    {
        await Open();

        using (CacheScope.Begin(live: true))
            await Open();

        Assert.Equal(2, _server.BodyReads);
    }

    [Fact]
    public async Task AHistogramWithAPartThatFailed_IsShown_ButNotKept()
    {
        _server.DensityFails = true;
        var first = await Open();
        Assert.Single(first.Failures);

        _server.DensityFails = false;
        await Open();
        await Open();

        Assert.Equal(2, _server.BodyReads);
    }

    [Fact]
    public async Task StatisticsNeverBuilt_AreNotKept()
    {
        _server.Properties = _server.Properties with { LastUpdated = null };

        await Open();
        await Open();

        Assert.Equal(2, _server.BodyReads);
    }

    [Fact]
    public async Task WithStatisticsValuesOff_NoHistogramKeyIsWrittenToCacheDb()
    {
        _settings = new CacheSettings(CacheSensitive: false);

        await Open();
        await Open();
        // Something else is kept, so there is a file to look in.
        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.BodyReads);
        Assert.DoesNotContain(_protector.Plaintexts, p => p.Contains(SecretKey, StringComparison.Ordinal));
        AssertNotInFile(SecretKey);
    }

    [Fact]
    public async Task WithStatisticsValuesOn_TheKeyIsKept_OnlyEncrypted()
    {
        await Open();

        // The control for the test above: on, the key does go into a payload, and never into the file as it is.
        Assert.Contains(_protector.Plaintexts, p => p.Contains(SecretKey, StringComparison.Ordinal));
        AssertNotInFile(SecretKey);
    }

    [Fact]
    public async Task TurningStatisticsValuesOff_DeletesTheHistogramsKept()
    {
        await Open();
        var before = _settings;
        _settings = before with { CacheSensitive = false };
        _cache.ApplySettings(before, _settings);
        _settings = before;

        await Open();

        Assert.Equal(2, _server.BodyReads);
    }

    // ── The table list ────────────────────────────────────────────────────

    [Fact]
    public async Task ATableListOpenedAgain_IsCheckedAgainstTheDatabase_NotRead()
    {
        var first = await Session().GetTableSizesAsync(Db);

        using var scope = CacheScope.Begin(live: false);
        var again = await Session().GetTableSizesAsync(Db);

        Assert.Equal(1, _server.SizeReads);
        Assert.Equal(first.Tables, again.Tables);
        Assert.Equal(_server.OrdersIdentity, again.Tables.Single(t => t.ObjectId == Orders).Identity);
        Assert.Equal(CacheSource.Verified, Assert.Single(scope.Summary.Reads).Source);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("new table")]
    [InlineData("altered")]
    public async Task ATableListOfADatabaseThatChanged_IsReadAgain(string change)
    {
        await Session().GetTableSizesAsync(Db);
        _server.State = change switch
        {
            "restore"   => _server.State with { CreatedAt = _server.State.CreatedAt.AddDays(1) },
            "new table" => _server.State with { UserTables = 3 },
            _           => _server.State with { TablesChangedAt = Noon.UtcDateTime },
        };

        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
    }

    [Fact]
    public async Task EachDatabase_HasItsOwnList_AndNoDatabaseNameIsWritten()
    {
        await Session().GetTableSizesAsync(Db);
        await Session().GetTableSizesAsync("Other");
        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
        AssertNotInFile(Db);
    }

    [Fact]
    public async Task AListReadWhileATableWasLocked_IsShown_ButNotKept()
    {
        _server.LockedTables = new HashSet<int> { Customers };
        var locked = await Session().GetTableSizesAsync(Db);
        Assert.True(locked.Tables.Single(t => t.ObjectId == Customers).IsLocked);

        _server.LockedTables = new HashSet<int>();
        await Session().GetTableSizesAsync(Db);
        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
    }

    [Fact]
    public async Task AListWithAnIdentityColumnItCouldntRead_IsShown_ButNotKept()
    {
        // A schema change that ended before the locked tables were listed, or that this login can't see (#291).
        var read = _server.OrdersIdentity;
        _server.OrdersIdentity = read with { Seed = null, Increment = null, LastValue = null };
        await Session().GetTableSizesAsync(Db);

        _server.OrdersIdentity = read;
        Assert.Equal(read, (await Session().GetTableSizesAsync(Db)).Tables.Single(t => t.ObjectId == Orders).Identity);
        Assert.Equal(2, _server.SizeReads);
    }

    [Fact]
    public async Task ATableLockedSinceTheListWasKept_ShowsLocked_AndLast()
    {
        await Session().GetTableSizesAsync(Db);
        _server.LockedTables = new HashSet<int> { Orders };

        var list = await Session().GetTableSizesAsync(Db);

        Assert.Equal(1, _server.SizeReads);
        var orders = list.Tables[^1];
        Assert.Equal(Orders, orders.ObjectId);
        Assert.True(orders.IsLocked);
        Assert.Null(orders.TotalPages);
    }

    [Fact]
    public async Task AListPastItsMaximumAge_IsShownAtOnce_ForThePageToReadAgain()
    {
        await Session().GetTableSizesAsync(Db);
        _time.Advance(TimeSpan.FromHours(2));

        using var scope = CacheScope.Begin(live: false, refreshesExpired: true);
        var list = await Session().GetTableSizesAsync(Db);

        Assert.Equal(1, _server.SizeReads);
        Assert.NotEmpty(list.Tables);
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheSource.Cache, true), (read.Source, read.Expired));
        Assert.Equal([CacheKind.TableSizes], scope.Summary.Expired);
    }

    [Fact]
    public async Task AListPastItsMaximumAge_IsReadLive_WhenNothingWouldReadItAgain()
    {
        await Session().GetTableSizesAsync(Db);
        _time.Advance(TimeSpan.FromHours(2));

        using (CacheScope.Begin(live: false))
            await Session().GetTableSizesAsync(Db);
        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
    }

    [Fact]
    public async Task AnExpiredListOfADatabaseThatChanged_IsntShown()
    {
        await Session().GetTableSizesAsync(Db);
        _time.Advance(TimeSpan.FromHours(2));
        _server.State = _server.State with { UserTables = 7 };

        using var scope = CacheScope.Begin(live: false, refreshesExpired: true);
        await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
        Assert.Empty(scope.Summary.Expired);
    }

    [Fact]
    public async Task AListPastHowLongItIsKept_IsReadLive()
    {
        await Session().GetTableSizesAsync(Db);
        _time.Advance(TimeSpan.FromDays(8));

        using (CacheScope.Begin(live: false, refreshesExpired: true))
            await Session().GetTableSizesAsync(Db);

        Assert.Equal(2, _server.SizeReads);
    }

    [Fact]
    public async Task TheDatabaseList_IsKeptByAge()
    {
        await Session().GetTableDatabasesAsync();
        await Session().GetTableDatabasesAsync();
        Assert.Equal(1, _server.DatabaseReads);

        _time.Advance(TimeSpan.FromHours(2));
        using (var scope = CacheScope.Begin(live: false, refreshesExpired: true))
        {
            await Session().GetTableDatabasesAsync();
            Assert.Equal([CacheKind.TableDatabases], scope.Summary.Expired);
        }
        using (CacheScope.Begin(live: true))
            await Session().GetTableDatabasesAsync();

        Assert.Equal(2, _server.DatabaseReads);
    }

    // ── A table's indexes ─────────────────────────────────────────────────

    [Fact]
    public async Task ATablesIndexes_AreCheckedAgainstTheTable_NotRead()
    {
        await Session().GetTableIndexesAsync(Db, Orders);

        using var scope = CacheScope.Begin(live: false);
        await Session().GetTableIndexesAsync(Db, Orders);

        Assert.Equal(1, _server.IndexReads);
        Assert.Equal(CacheSource.Verified, Assert.Single(scope.Summary.Reads).Source);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("index created")]
    [InlineData("table altered")]
    public async Task ATablesIndexes_AreReadAgain_WhenTheyMayHaveChanged(string change)
    {
        await Session().GetTableIndexesAsync(Db, Orders);
        _server.State = change switch
        {
            "restart"       => _server.State with { ServerStarted = Noon.UtcDateTime },
            "index created" => _server.State with { IndexCount = 4, IndexesChecksum = 99 },
            _               => _server.State with { TableChangedAt = Noon.UtcDateTime },
        };

        await Session().GetTableIndexesAsync(Db, Orders);

        Assert.Equal(2, _server.IndexReads);
    }

    [Fact]
    public async Task ALockedTablesIndexes_AreReadLive_AndSayItIsLocked()
    {
        await Session().GetTableIndexesAsync(Db, Orders);
        _server.LockedTables = new HashSet<int> { Orders };

        var locked = await Session().GetTableIndexesAsync(Db, Orders);

        Assert.True(locked.IsLocked);
        Assert.Equal(2, _server.IndexReads);

        // Not kept: once unlocked, what was kept before is used.
        _server.LockedTables = new HashSet<int>();
        Assert.False((await Session().GetTableIndexesAsync(Db, Orders)).IsLocked);
        Assert.Equal(2, _server.IndexReads);
    }

    [Fact]
    public async Task WhenTheStateCantBeRead_NothingCachedIsUsed()
    {
        await Session().GetTableSizesAsync(Db);
        await Session().GetTableIndexesAsync(Db, Orders);
        _server.StateFails = true;

        await Session().GetTableSizesAsync(Db);
        await Session().GetTableIndexesAsync(Db, Orders);

        Assert.Equal((2, 2), (_server.SizeReads, _server.IndexReads));
    }

    [Fact]
    public async Task HealthAndTheListOfStatistics_AreAlwaysRead()
    {
        await Session().GetTableStatisticsAsync(Db, Orders);
        await Session().GetTableStatisticsAsync(Db, Orders);
        await Session().GetTableStatisticsHealthAsync(Db, [Orders]);
        await Session().GetTableStatisticsHealthAsync(Db, [Orders]);

        Assert.Equal((2, 2), (_server.ListReads, _server.HealthReads));
    }

    // ── Settings ──────────────────────────────────────────────────────────

    [Fact]
    public void TheTableList_IsKeptPastItsMaximumAge_ForAsLongAsServerInfo()
    {
        var settings = new CacheSettings();
        Assert.Equal(TimeSpan.FromHours(1), settings.MaxAge(CacheKind.TableSizes));
        Assert.Equal(TimeSpan.FromDays(7), settings.KeepFor(CacheKind.TableSizes));
        Assert.Equal(TimeSpan.FromDays(1), (settings with { Freshness = CacheFreshness.Short }).KeepFor(CacheKind.TableDatabases));
        Assert.Equal(TimeSpan.FromMinutes(30), settings.KeepFor(CacheKind.TableIndexes));
        Assert.Null(settings.KeepFor(CacheKind.StatisticsHistogram));
        Assert.False(new CacheSettings(CacheSensitive: false).Allows(CacheKind.StatisticsHistogram));
    }

    [Fact]
    public async Task Purge_KeepsAnExpiredTableList_UntilHowLongItIsKept()
    {
        await Session().GetTableSizesAsync(Db);
        await Session().GetTableIndexesAsync(Db, Orders);
        _time.Advance(TimeSpan.FromHours(2));

        Assert.Equal(1, _cache.Purge());
        Assert.NotNull(_cache.Store.Get<TableSizeList>(new CacheKey(Sales, CacheKind.TableSizes, CachingTableStatisticsRepository.DatabaseScope(Db))));

        _time.Advance(TimeSpan.FromDays(7));
        Assert.Equal(1, _cache.Purge());
    }

    private void AssertNotInFile(string text)
    {
        var bytes = File.ReadAllBytes(_files.CachePath);
        foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
            Assert.Equal(-1, bytes.AsSpan().IndexOf(encoding.GetBytes(text)));
    }

    /// <summary>The fake's state: every validator's part, so a test changes one at a time.</summary>
    private sealed class FakeTables : ITableStatisticsCacheSource
    {
        public int DatabaseReads, SizeReads, IndexReads, HeaderReads, BodyReads, ListReads, HealthReads;
        public bool Locked, DensityFails, StateFails;
        public IReadOnlySet<int> LockedTables = new HashSet<int>();

        public StatisticsProperties Properties = new(new DateTime(2026, 11, 30, 9, 0, 0), 1_000, 1_000, 2, 17);

        public IReadOnlyList<HistogramStep> Histogram =
            [new HistogramStep(1, "a@example.com", 0, 10, 0, 1), new HistogramStep(2, SecretKey, 400, 20, 40, 10)];

        public TableCacheState State = new(5, new DateTime(2025, 3, 14), 2, new DateTime(2026, 11, 1), new HashSet<int>(),
                                           new DateTime(2026, 10, 1), 3, 42, new DateTime(2026, 11, 1, 8, 0, 0));

        /// <summary>Larger than a .NET decimal, to be kept as it is.</summary>
        public IdentityColumn OrdersIdentity = new("OrderID", "decimal", 38, "1", "1", "99999999999999999999999999999999999999");

        public Task<TableDatabases> GetTableDatabasesAsync(CancellationToken cancellationToken = default)
        {
            DatabaseReads++;
            return Task.FromResult(new TableDatabases(Db, [Db, "Other"], true));
        }

        public Task<TableSizeList> GetTableSizesAsync(string? database, CancellationToken cancellationToken = default)
        {
            SizeReads++;
            var tables = new List<(int, string, string)> { (Orders, "dbo", "Orders"), (Customers, "dbo", "Customers") };
            var sizes = new Dictionary<int, (long, long, long)> { [Orders] = (1_000, 800, 200), [Customers] = (50, 10, 0) };
            return Task.FromResult(new TableSizeList(TableSpace.Merge(tables, sizes, LockedTables, new Dictionary<int, IdentityColumn> { [Orders] = OrdersIdentity }), []));
        }

        public Task<TableIndexList> GetTableIndexesAsync(string? database, int objectId, CancellationToken cancellationToken = default)
        {
            IndexReads++;
            return Task.FromResult(LockedTables.Contains(objectId)
                ? new TableIndexList([new TableIndexSize(1, "PK_Orders", "CLUSTERED", true, null, null, null, null, null)], true, null, [])
                : new TableIndexList([new TableIndexSize(1, "PK_Orders", "CLUSTERED", true, 1_000, 800, 790, 50, 5)], false, State.ServerStarted, []));
        }

        public Task<TableHealthBatch> GetTableStatisticsHealthAsync(string? database, IReadOnlyList<int> objectIds, CancellationToken cancellationToken = default)
        {
            HealthReads++;
            return Task.FromResult(new TableHealthBatch([], []));
        }

        public Task<TableStatisticsList> GetTableStatisticsAsync(string? database, int objectId, CancellationToken cancellationToken = default)
        {
            ListReads++;
            return Task.FromResult(new TableStatisticsList([new StatisticsObject(Stats, "IX_Orders_Email", true, false, false, "Email")], false));
        }

        public async Task<StatisticsDetails> GetStatisticsDetailsAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
        {
            var header = await GetStatisticsHeaderAsync(database, objectId, statsId, cancellationToken);
            return header.ReadsBody ? await GetStatisticsBodyAsync(database, objectId, statsId, header.Details, cancellationToken) : header.Details;
        }

        public Task<TableCacheState> GetTableCacheStateAsync(string? database, int? objectId, CancellationToken cancellationToken = default) =>
            StateFails
                ? Task.FromException<TableCacheState>(new WaitStatsException("TableStatisticsRepository", "GetTableCacheStateAsync", new InvalidOperationException("Lock request time out period exceeded."), SqlFailure.Classify(1222, "Lock request time out period exceeded.")))
                : Task.FromResult(State with { LockedTables = LockedTables, ServerStarted = objectId is null ? null : State.ServerStarted });

        public Task<StatisticsHeader> GetStatisticsHeaderAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
        {
            HeaderReads++;
            return Task.FromResult(Locked
                ? new StatisticsHeader(new StatisticsDetails(null, [], [], 160, true, []), false)
                : new StatisticsHeader(new StatisticsDetails(Properties, [], [], 160, false, []), true));
        }

        public Task<StatisticsDetails> GetStatisticsBodyAsync(string? database, int objectId, int statsId, StatisticsDetails header,
                                                              CancellationToken cancellationToken = default)
        {
            BodyReads++;
            return Task.FromResult(header with
            {
                Histogram = Histogram,
                Density = DensityFails ? [] : [new DensityEntry("Email", 0.001, 24)],
                Failures = DensityFails ? [new TableReadFailure("the density vector", "Deadlock.", null)] : [],
            });
        }
    }

    /// <summary>Encrypts as the tests' XOR does, and keeps what it was given, unzipped, to look for a key in.</summary>
    private sealed class RecordingProtector : IPayloadProtector
    {
        private readonly XorProtector _xor = new();

        public List<string> Plaintexts { get; } = [];

        public byte[] Protect(byte[] plain)
        {
            using var input = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
            using var text = new StreamReader(input, Encoding.UTF8);
            lock (Plaintexts)
                Plaintexts.Add(text.ReadToEnd());
            return _xor.Protect(plain);
        }

        public byte[] Unprotect(byte[] encrypted) => _xor.Unprotect(encrypted);
    }
}
