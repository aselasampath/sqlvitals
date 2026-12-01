using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.TableStatistics;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>
/// Table Statistics through the cache (#260), against a real server: the validators it reads say the
/// same thing twice, so the second open is served from the cache; UPDATE STATISTICS and a new table
/// change them; and a table under a schema change still says Locked, quickly, whatever was kept.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class TableStatisticsCacheTests(SqlServerFixture server) : IDisposable
{
    private static readonly Guid Connection = Guid.Parse("8a1e4c27-3b6d-4f90-a2c5-7d1e9b0f3a04");
    private const string Table = "stats.CacheHistogram";
    private const string Statistics = "S_CacheHistogram_V";

    private readonly string _folder = Directory.CreateTempSubdirectory("SqlVitalsTableCache").FullName;
    private readonly IWaitStatsRepository _live = server.NewRepository();

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* still open */ }
    }

    private ResultCache NewCache() =>
        new(new ResultCacheStore(Path.Combine(_folder, "cache.db"), new PlainProtector()), () => new CacheSettings());

    // A new session's repository over the same cache.db, as the app's repository factory makes it.
    private IWaitStatsRepository Session(ResultCache cache) =>
        new WaitStatsRepository(server.Target, new ServerCapabilitiesCache(), new RepositoryDecorators(
            TableStatistics: tables => new CachingTableStatisticsRepository(tables, cache, Connection)));

    [SqlServerFact]
    public async Task AfterUpdateStatistics_TheNextOpen_ShowsTheNewHistogram()
    {
        await ExecuteAsync($"""
            IF OBJECT_ID(N'{Table}') IS NOT NULL DROP TABLE {Table};
            CREATE TABLE {Table} (Id int IDENTITY PRIMARY KEY, V int NOT NULL);
            INSERT {Table} (V) SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;
            CREATE STATISTICS {Statistics} ON {Table} (V) WITH FULLSCAN;
            """);
        try
        {
            var cache = NewCache();
            var objectId = await ObjectIdAsync(Table);
            var statsId = (await _live.GetTableStatisticsAsync(null, objectId)).Statistics.Single(s => s.Name == Statistics).StatsId;

            StatisticsDetails first;
            using (var scope = CacheScope.Begin(live: false))
            {
                first = await Session(cache).GetStatisticsDetailsAsync(SqlServerFixture.Database, objectId, statsId);
                Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
            }
            Assert.Equal("100", first.Histogram[^1].Key);

            using (var scope = CacheScope.Begin(live: false))
            {
                var again = await Session(cache).GetStatisticsDetailsAsync(SqlServerFixture.Database, objectId, statsId);
                Assert.Equal(CacheSource.Verified, Assert.Single(scope.Summary.Reads).Source);
                Assert.Equal(first.Histogram, again.Histogram);
                Assert.Equal(first.Density, again.Density);
                Assert.Equal(first.Properties, again.Properties);
            }

            await ExecuteAsync($"""
                INSERT {Table} (V) SELECT TOP (1000) 1000 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
                UPDATE STATISTICS {Table} {Statistics} WITH FULLSCAN;
                """);

            using (var scope = CacheScope.Begin(live: false))
            {
                var updated = await Session(cache).GetStatisticsDetailsAsync(SqlServerFixture.Database, objectId, statsId);
                Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
                Assert.Equal("2000", updated.Histogram[^1].Key);
                Assert.Equal(1_100, updated.Properties!.Rows);
                Assert.Equal((await _live.GetStatisticsDetailsAsync(SqlServerFixture.Database, objectId, statsId)).Histogram, updated.Histogram);
            }
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE IF EXISTS {Table};");
        }
    }

    [SqlServerFact]
    public async Task TheTableListAndATablesIndexes_AreServedFromTheCache_TheSecondTime()
    {
        var cache = NewCache();
        var orders = await ObjectIdAsync("dbo.Orders");

        foreach (var database in new[] { null, SqlServerFixture.Database })
        {
            TableSizeList list;
            TableIndexList indexes;
            using (CacheScope.Begin(live: false))
            {
                list = await Session(cache).GetTableSizesAsync(database);
                indexes = await Session(cache).GetTableIndexesAsync(database, orders);
            }

            using var scope = CacheScope.Begin(live: false);
            Assert.Equal(list.Tables, (await Session(cache).GetTableSizesAsync(database)).Tables);
            Assert.Equal(indexes.Indexes, (await Session(cache).GetTableIndexesAsync(database, orders)).Indexes);
            Assert.Equal([CacheSource.Verified, CacheSource.Verified], scope.Summary.Reads.Select(r => r.Source));
            Assert.Empty(list.Failures);
            Assert.Empty(indexes.Failures);
        }
    }

    [SqlServerFact]
    public async Task ANewTable_IsSeen_ByTheNextOpen()
    {
        var cache = NewCache();
        await Session(cache).GetTableSizesAsync(SqlServerFixture.Database);
        await ExecuteAsync("CREATE TABLE stats.CacheNewTable (Id int NOT NULL);");
        try
        {
            using var scope = CacheScope.Begin(live: false);
            var list = await Session(cache).GetTableSizesAsync(SqlServerFixture.Database);

            Assert.Contains(list.Tables, t => t.TableName == "CacheNewTable");
            Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
        }
        finally
        {
            await ExecuteAsync("DROP TABLE IF EXISTS stats.CacheNewTable;");
        }
    }

    [SqlServerTheory]
    [InlineData("ALTER TABLE stats.CacheLocked ADD Extra int NULL")]
    [InlineData("TRUNCATE TABLE stats.CacheLocked")]
    [InlineData("ALTER INDEX ALL ON stats.CacheLocked REBUILD")]
    public async Task ALockedTable_StillShowsLocked_WhateverWasKept(string change)
    {
        // A table of its own, with rows before its index, so its statistics have a histogram to keep.
        await ExecuteAsync("""
            DROP TABLE IF EXISTS stats.CacheLocked;
            CREATE TABLE stats.CacheLocked (Id int NOT NULL CONSTRAINT PK_CacheLocked PRIMARY KEY, V int NOT NULL);
            INSERT stats.CacheLocked SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 10 FROM sys.all_objects;
            CREATE INDEX IX_CacheLocked_V ON stats.CacheLocked (V);
            """);
        try
        {
            await LockedAsync(change);
        }
        finally
        {
            await ExecuteAsync("DROP TABLE IF EXISTS stats.CacheLocked;");
        }
    }

    private async Task LockedAsync(string change)
    {
        var cache = NewCache();
        var locked = await ObjectIdAsync("stats.CacheLocked");
        var statsId = (await _live.GetTableStatisticsAsync(null, locked)).Statistics.Single(s => s.Name == "IX_CacheLocked_V").StatsId;

        // Kept while it wasn't locked.
        var kept = await Session(cache).GetStatisticsDetailsAsync(null, locked, statsId);
        Assert.NotEmpty(kept.Histogram);
        await Session(cache).GetTableSizesAsync(null);
        await Session(cache).GetTableIndexesAsync(null, locked);

        await using var holder = new SqlConnection(server.Target.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var hold = new SqlCommand(change, holder, transaction))
            await hold.ExecuteNonQueryAsync();

        var clock = Stopwatch.StartNew();
        var details = await Session(cache).GetStatisticsDetailsAsync(null, locked, statsId);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"The details took {clock.Elapsed}");
        Assert.True(details.IsLocked);
        Assert.Empty(details.Histogram);

        clock.Restart();
        var list = await Session(cache).GetTableSizesAsync(null);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"The list took {clock.Elapsed}");
        var table = list.Tables.Single(t => t.ObjectId == locked);
        Assert.True(table.IsLocked);
        Assert.Null(table.TotalPages);

        var indexes = await Session(cache).GetTableIndexesAsync(null, locked);
        Assert.True(indexes.IsLocked);

        await transaction.RollbackAsync();

        // Once it is gone, what was kept is used again.
        using var scope = CacheScope.Begin(live: false);
        Assert.Equal(kept.Histogram, (await Session(cache).GetStatisticsDetailsAsync(null, locked, statsId)).Histogram);
        Assert.Equal(CacheSource.Verified, Assert.Single(scope.Summary.Reads).Source);
    }

    private async Task<int> ObjectIdAsync(string table)
    {
        await using var conn = new SqlConnection(server.Target.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT OBJECT_ID(N'{table}')", conn);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new SqlConnection(server.Target.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    // The payload as it is, so this test is about the server and the validators, not DPAPI (which CI's Linux lacks).
    private sealed class PlainProtector : IPayloadProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] encrypted) => encrypted;
    }
}
