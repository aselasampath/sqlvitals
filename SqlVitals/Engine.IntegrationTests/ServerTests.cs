using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>What the server is, its waits, memory and live counters.</summary>
[Collection(SqlServerTestGroup.Name)]
public class ServerTests(SqlServerFixture server)
{
    private readonly IWaitStatsRepository _repo = server.NewRepository();

    [SqlServerFact]
    [Covers(nameof(IServerRepository.GetCapabilitiesAsync), nameof(IServerRepository.IsAzureSqlDatabaseAsync),
            nameof(IServerRepository.SupportsOnlineIndexRebuildAsync))]
    public async Task Capabilities_AreSqlServers_AndTheSysadminsPermissions()
    {
        var capabilities = await _repo.GetCapabilitiesAsync();

        Assert.Equal(AzureKind.None, capabilities.Azure);
        Assert.Equal(server.MajorVersion, capabilities.MajorVersion);
        Assert.True(capabilities.PermissionsKnown);
        Assert.Contains("VIEW SERVER STATE", capabilities.Permissions);
        Assert.False(await _repo.IsAzureSqlDatabaseAsync());
        Assert.Equal(capabilities.SupportsOnlineIndexRebuild, await _repo.SupportsOnlineIndexRebuildAsync());
    }

    [SqlServerFact]
    [Covers(nameof(IServerRepository.GetServerIdentityAsync))]
    public async Task Identity_IsTheVersionString_AndWhenTheInstanceStarted()
    {
        // The server-info cache's validator (#257): the same until an upgrade or a restart.
        var identity = await _repo.GetServerIdentityAsync();

        Assert.StartsWith("Microsoft SQL Server", identity.Version, StringComparison.Ordinal);
        Assert.True(identity.StartedAt is not null, "No tempdb create_date. " +
                    await server.DescribeAsync("SELECT name, create_date FROM sys.databases WHERE database_id = 2"));
        Assert.Equal(identity, await _repo.GetServerIdentityAsync());
        Assert.Equal($"{identity.Version}|{identity.StartedAt:O}", identity.Validator);
    }

    [SqlServerFact]
    [Covers(nameof(IServerRepository.GetDatabaseIdentityAsync))]
    public async Task DatabaseIdentity_IsTheConnectionsDatabase_AndItsCreateDate()
    {
        // The fragmentation cache's validator (#258): the same until the database is restored.
        var identity = await _repo.GetDatabaseIdentityAsync();

        Assert.Equal(SqlServerFixture.Database, identity.Name);
        var expected = await server.DescribeAsync($"SELECT database_id, create_date FROM sys.databases WHERE name = N'{SqlServerFixture.Database}'");
        Assert.True(identity.DatabaseId > 4, expected);
        Assert.True(identity.CreatedAt > new DateTime(2017, 1, 1), expected);
        Assert.Equal(identity, await _repo.GetDatabaseIdentityAsync());
    }

    [SqlServerFact]
    public async Task DatabaseIdentity_MovesOnForANewOrRebuiltIndex_AndItsStatisticsForAnUpdate()
    {
        // What the index cache relies on (#258): sys.objects.modify_date moves on when an index on a
        // table is created or altered, and STATS_DATE when its statistics are updated; an UPDATE
        // STATISTICS alone leaves the index results' validator as it was.
        const string Pause = "WAITFOR DELAY '00:00:00.100';";
        await server.DescribeAsync("""
            DROP TABLE IF EXISTS dbo.CacheSignals;
            CREATE TABLE dbo.CacheSignals (Id int NOT NULL PRIMARY KEY, V int NOT NULL);
            INSERT dbo.CacheSignals (Id, V) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_columns;
            """);
        try
        {
            var before = await _repo.GetDatabaseIdentityAsync();

            await server.DescribeAsync($"{Pause} CREATE INDEX IX_CacheSignals_V ON dbo.CacheSignals (V);");
            var created = await _repo.GetDatabaseIdentityAsync();
            Assert.True(created.SchemaChangedAt > before.SchemaChangedAt, $"{before} → {created}");

            await server.DescribeAsync($"{Pause} ALTER INDEX IX_CacheSignals_V ON dbo.CacheSignals REBUILD;");
            var rebuilt = await _repo.GetDatabaseIdentityAsync();
            Assert.True(rebuilt.SchemaChangedAt > created.SchemaChangedAt, $"{created} → {rebuilt}");

            await server.DescribeAsync($"{Pause} UPDATE STATISTICS dbo.CacheSignals WITH FULLSCAN;");
            var updated = await _repo.GetDatabaseIdentityAsync();
            Assert.True(updated.StatisticsUpdatedAt > rebuilt.StatisticsUpdatedAt, $"{rebuilt} → {updated}");
            Assert.Equal(rebuilt.Validator, updated.Validator);
        }
        finally
        {
            await server.DescribeAsync("DROP TABLE IF EXISTS dbo.CacheSignals;");
        }
    }

    [SqlServerFact]
    [Covers(nameof(IWaitsRepository.GetCumulativeWaitsAsync), nameof(IWaitsRepository.GetTopWaitTypesAsync),
            nameof(IWaitsRepository.GetSignalVsResourceAsync))]
    public async Task Waits_SinceTheServerStarted()
    {
        Assert.NotEmpty((await _repo.GetCumulativeWaitsAsync()).ToList());
        Assert.NotEmpty((await _repo.GetTopWaitTypesAsync()).ToList());
        Assert.NotNull(await _repo.GetSignalVsResourceAsync());
    }

    [SqlServerFact]
    [Covers(nameof(IWaitsRepository.GetActiveWaitsAsync))]
    public async Task ActiveWaits_HaveTheSessionWaitingOnALock()
    {
        var waits = (await _repo.GetActiveWaitsAsync()).ToList();

        var waiter = Assert.Single(waits, w => w.SessionId == server.WaiterSessionId);
        Assert.Equal(server.BlockerSessionId, waiter.BlockingSessionId);
        Assert.StartsWith("LCK_M_", waiter.WaitType, StringComparison.Ordinal);
    }

    [SqlServerFact]
    [Covers(nameof(IMemoryRepository.GetMemoryGrantsAsync))]
    public async Task MemoryGrants_ClerksAndCounters()
    {
        var (grants, clerks, counters) = await _repo.GetMemoryGrantsAsync();

        _ = grants.ToList();
        Assert.NotEmpty(clerks.ToList());
        Assert.NotEmpty(counters.ToList());
    }

    [SqlServerFact]
    [Covers(nameof(IMemoryRepository.GetMemorySnapshotAsync))]
    public async Task MemorySnapshot_HasTheServersMemory()
    {
        var snapshot = await _repo.GetMemorySnapshotAsync();

        Assert.True(snapshot.PhysicalMemoryKB > 0);
        Assert.True(snapshot.TotalServerMemoryKB > 0);
    }

    [SqlServerFact]
    [Covers(nameof(ILiveMetricsRepository.GetLiveMetricsAsync))]
    public async Task LiveMetrics_CountTheBlockedSession()
    {
        var metrics = await _repo.GetLiveMetricsAsync();

        Assert.True(metrics.BlockedSessions >= 1);
        Assert.True(metrics.PageLifeExpectancy >= 0);
    }

    [SqlServerFact]
    [Covers(nameof(ILiveMetricsRepository.GetLiveMetricsAsync))]
    public async Task LiveMetrics_ReadTheBufferPool_AndTheFullestLogsSizeAndReuseWait()
    {
        // What the health score judges page life expectancy and log space by (#173).
        var metrics = await _repo.GetLiveMetricsAsync();

        Assert.True(metrics.BufferPoolPages > 0, $"BufferPoolPages {metrics.BufferPoolPages}");
        Assert.False(string.IsNullOrEmpty(metrics.LogUsedDatabase));
        Assert.True(metrics.LogSizeMb > 0, $"LogSizeMb {metrics.LogSizeMb} for {metrics.LogUsedDatabase}");
        Assert.False(string.IsNullOrEmpty(metrics.LogReuseWait),
                     $"No reuse wait for {metrics.LogUsedDatabase}. " +
                     await server.DescribeAsync("SELECT name, log_reuse_wait_desc FROM sys.databases"));
    }

    [SqlServerFact]
    [Covers(nameof(ILiveMetricsRepository.GetLiveMetricsAsync))]
    public async Task LiveMetrics_NameTheOldestOpenTransaction_TheSleepingBlockers()
    {
        // The blocker sleeps with its UPDATE uncommitted (#252): the oldest open transaction that
        // holds log. The waiter's SELECT is a transaction too, but autocommit and without log: never it.
        var metrics = await _repo.GetLiveMetricsAsync();

        var open = metrics.OldestTransaction;
        Assert.True(open is not null, "No open transaction. " + await server.DescribeAsync(
            "SELECT st.session_id, st.is_user_transaction, at.transaction_begin_time, at.transaction_type FROM sys.dm_tran_session_transactions st " +
            "JOIN sys.dm_tran_active_transactions at ON at.transaction_id = st.transaction_id"));
        Assert.Equal(server.BlockerSessionId, open!.SessionId);
        Assert.NotEqual(server.WaiterSessionId, open.SessionId);
        Assert.Equal("sleeping", open.Status?.Trim(), ignoreCase: true);
        Assert.Equal(SqlServerFixture.Database, open.Database);
        Assert.Equal("SqlVitals integration tests", open.Program);
        Assert.False(string.IsNullOrEmpty(open.Login));
        Assert.False(string.IsNullOrEmpty(open.LogReuseWait));
        Assert.InRange(open.Seconds, 0, 24 * 3600);
    }

    [SqlServerFact]
    [Covers(nameof(ILiveMetricsRepository.GetLiveMetricsAsync))]
    public async Task LiveMetrics_OnSqlServer_HaveNoAzureResourceFigures()
    {
        // sys.dm_db_resource_stats is Azure SQL Database's (#234): elsewhere they are NULL, not 0 %.
        var metrics = await _repo.GetLiveMetricsAsync();

        Assert.Equal((null, null, null), (metrics.AzureDataIoPct, metrics.AzureLogWritePct, metrics.AzureDtuLimit));
    }

    [SqlServerFact]
    [Covers(nameof(ILiveMetricsRepository.GetPerfmonCountersAsync))]
    public async Task PerfmonCounters_AreRead()
    {
        Assert.NotEmpty((await _repo.GetPerfmonCountersAsync()).ToList());
    }

    [SqlServerFact]
    [Covers(nameof(ITempDbRepository.GetTempDbPressureAsync))]
    public async Task TempDb_HasItsFiles_AndTheSessionWithATempTable()
    {
        var (files, sessions, counters) = await _repo.GetTempDbPressureAsync();

        Assert.NotEmpty(files.ToList());
        var blocker = Assert.Single(sessions, s => s.SessionId == server.BlockerSessionId);
        // Idle between batches, holding its locks: no request, so nothing it waits on (#184).
        Assert.Equal((null, 0L), (blocker.WaitType, blocker.WaitTimeMs));
        Assert.All(sessions, s => Assert.True(s.WaitTimeMs >= 0));
        Assert.NotEmpty(counters.ToList());
    }
}
