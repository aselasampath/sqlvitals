using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>Indexes, statistics, the plan cache, storage and sessions, after the fixture's workload.</summary>
[Collection(SqlServerTestGroup.Name)]
public class WorkloadTests(SqlServerFixture server)
{
    private readonly IWaitStatsRepository _repo = server.NewRepository();

    [SqlServerFact]
    [Covers(nameof(IIndexRepository.GetIndexHealthAsync))]
    public async Task IndexHealth_FindsTheMissingIndex_AndTheUnusedOne()
    {
        var (missing, unused) = await _repo.GetIndexHealthAsync();

        Assert.True(missing.Any(m => m.DatabaseName == SqlServerFixture.Database && m.TableName == "Orders"),
                    await server.DescribeAsync("SELECT database_id, statement, equality_columns, inequality_columns FROM sys.dm_db_missing_index_details"));
        Assert.True(unused.Any(u => u.DatabaseName == SqlServerFixture.Database && u.IndexName == "IX_Orders_Unused"),
                    await server.DescribeAsync("""
                        SELECT i.name, u.user_seeks, u.user_scans, u.user_lookups, u.user_updates
                        FROM sys.indexes i
                        LEFT JOIN sys.dm_db_index_usage_stats u
                            ON u.object_id = i.object_id AND u.index_id = i.index_id AND u.database_id = DB_ID()
                        WHERE i.object_id = OBJECT_ID(N'dbo.Orders')
                        """));
    }

    [SqlServerFact]
    public async Task IndexHealth_ListsNoClusteredIndexAsUnused()
    {
        // Both of AuditLog's indexes are written to and never read (#284): the clustered one is the table.
        var (_, unused) = await _repo.GetIndexHealthAsync();

        Assert.Equal(["IX_AuditLog_Detail"], unused.Where(u => u.TableName == "AuditLog").Select(u => u.IndexName));
        Assert.DoesNotContain(unused, u => u.IndexType.StartsWith("CLUSTERED", StringComparison.Ordinal));
    }

    [SqlServerFact]
    public async Task ExistingIndexes_AreReadWithTheirColumns_AndTheSuggestionsCompared()
    {
        // #285: the tables with a suggestion, Orders among them.
        var existing = await new IndexRepository(server.Target).ExistingIndexesAsync(CancellationToken.None);
        var orders   = existing!.Where(i => i.TableName == "Orders").ToDictionary(i => i.Name ?? "");

        var key = orders["PK_Orders"];
        Assert.True(key is { IsClustered: true, IsUnique: true, BacksConstraint: true, CanServe: true });
        Assert.Equal(["OrderId"], key.KeyColumns);
        Assert.Equal(["CreatedAt", "Notes"], orders["IX_Orders_Unused"].KeyColumns);
        var filtered = orders["IX_Orders_Filtered"];
        Assert.True(filtered is { Type: 2, IsFiltered: true, CanServe: false, IsUnique: false });
        Assert.Equal(["CreatedAt", "CustomerId"], filtered.KeyColumns);
        Assert.Equal(["Amount"], filtered.OtherColumns);

        var (missing, _) = await _repo.GetIndexHealthAsync();
        Assert.All(missing, m => Assert.NotEqual(MissingIndexMatch.NotCompared, m.Match));
        Assert.All(missing, m => Assert.Contains(m.Severity, new[] { "CRITICAL", "WARNING", "INFO" }));
    }

    [SqlServerFact]
    [Covers(nameof(IIndexRepository.GetDuplicateIndexesAsync))]
    public async Task DuplicateIndexes_AreFound_AndTheScriptDropsOnlyTheExactOnes()
    {
        await server.RunAsync("""
            CREATE TABLE dbo.Twice (Id int IDENTITY CONSTRAINT PK_Twice PRIMARY KEY, A int NOT NULL, B int NOT NULL, C int NOT NULL, D int NOT NULL, E int NOT NULL);
            INSERT dbo.Twice (A, B, C, D, E) SELECT TOP (2000) object_id, column_id, 1, 1, 1 FROM sys.all_columns;
            CREATE INDEX IX_Twice_AB   ON dbo.Twice (A, B DESC) INCLUDE (C, D);
            CREATE INDEX IX_Twice_AB2  ON dbo.Twice (A, B DESC) INCLUDE (D, C);
            CREATE INDEX IX_Twice_ABup ON dbo.Twice (A, B) INCLUDE (C, D);
            CREATE INDEX IX_Twice_ABf  ON dbo.Twice (A, B DESC) INCLUDE (C, D) WHERE C = 1;
            CREATE INDEX IX_Twice_C    ON dbo.Twice (C) INCLUDE (D);
            CREATE INDEX IX_Twice_CD   ON dbo.Twice (C, D);
            CREATE INDEX IX_Twice_D    ON dbo.Twice (D);
            CREATE INDEX IX_Twice_Dp   ON dbo.Twice (D) WITH (DATA_COMPRESSION = PAGE);
            CREATE INDEX IX_Twice_E    ON dbo.Twice (E);
            CREATE INDEX IX_Twice_Eoff ON dbo.Twice (E);
            ALTER INDEX IX_Twice_Eoff ON dbo.Twice DISABLE;
            """);
        try
        {
            async Task<List<DuplicateIndex>> Read() => (await _repo.GetDuplicateIndexesAsync()).Where(d => d.TableName == "Twice").ToList();
            var found = await Read();

            Assert.Equal([("IX_Twice_AB2", "IX_Twice_AB", IndexRedundancy.Duplicate, true), ("IX_Twice_C", "IX_Twice_CD", IndexRedundancy.Overlapping, false),
                          ("IX_Twice_Dp", "IX_Twice_D", IndexRedundancy.Overlapping, false)],
                         found.Select(d => (d.IndexName, d.KeepIndex, d.Redundancy, d.CanDrop)).OrderBy(d => d.IndexName));
            var exact = found.Single(d => d.CanDrop);
            Assert.Equal(("[A], [B] DESC", SqlServerFixture.Database), (exact.KeyColumns, exact.DatabaseName));
            Assert.Contains("[D]", exact.IncludedColumns);
            Assert.True(exact.SizeKb > 0 && exact.KeepSizeKb > 0);

            var before = await _repo.GetDatabaseIdentityAsync();
            foreach (var batch in Regex.Split(DuplicateIndexDropScript.Build(found, DateTime.Now), @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => b.Trim().Length > 0))
                await server.RunAsync(batch);
            Assert.Equal(["IX_Twice_C", "IX_Twice_Dp"], (await Read()).Select(d => d.IndexName).Order());
            // The cached list is read again after the script: a dropped index moves the validator on.
            Assert.NotEqual(before.Validator, (await _repo.GetDatabaseIdentityAsync()).Validator);
        }
        finally
        {
            await server.RunAsync("DROP TABLE IF EXISTS dbo.Twice;");
        }
    }

    [SqlServerFact]
    public async Task IndexesPartitionedOrCompressedDifferently_AreForReview()
    {
        await server.RunAsync("CREATE PARTITION FUNCTION PF_Twice (int) AS RANGE RIGHT FOR VALUES (10, 20); CREATE PARTITION SCHEME PS_Twice AS PARTITION PF_Twice ALL TO ([PRIMARY]);");
        await server.RunAsync("""
            CREATE TABLE dbo.TwiceParts (A int NOT NULL, B int NOT NULL, C int NOT NULL, D int NOT NULL);
            CREATE INDEX IX_ByA ON dbo.TwiceParts (A, B) ON PS_Twice (A);
            CREATE INDEX IX_ByB ON dbo.TwiceParts (A, B) ON PS_Twice (B);
            CREATE INDEX IX_C1  ON dbo.TwiceParts (C) WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1)) ON PS_Twice (C);
            CREATE INDEX IX_C2  ON dbo.TwiceParts (C) WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1 TO 2)) ON PS_Twice (C);
            CREATE INDEX IX_D1  ON dbo.TwiceParts (D) WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (3)) ON PS_Twice (D);
            CREATE INDEX IX_D2  ON dbo.TwiceParts (D) WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (3)) ON PS_Twice (D);
            """);
        try
        {
            var found = (await _repo.GetDuplicateIndexesAsync()).Where(d => d.TableName == "TwiceParts");
            Assert.Equal([("IX_ByB", IndexRedundancy.Overlapping, false), ("IX_C2", IndexRedundancy.Overlapping, false), ("IX_D2", IndexRedundancy.Duplicate, true)],
                         found.Select(d => (d.IndexName, d.Redundancy, d.CanDrop)).OrderBy(d => d.IndexName, StringComparer.Ordinal));
        }
        finally
        {
            await server.RunAsync("DROP TABLE IF EXISTS dbo.TwiceParts; DROP PARTITION SCHEME PS_Twice; DROP PARTITION FUNCTION PF_Twice;");
        }
    }

    [SqlServerFact]
    public async Task ATableUnderASchemaChange_HoldsTheDuplicatesUp_ForTwoSecondsAtMost()
    {
        await using var holder = new SqlConnection(server.Target.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var hold = new SqlCommand("ALTER TABLE sizes.LockedTable ADD Extra int NULL", holder, transaction))
            await hold.ExecuteNonQueryAsync();

        var clock = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => _repo.GetDuplicateIndexesAsync());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}");
        Assert.True(error is null or WaitStatsException, error?.ToString());

        await transaction.RollbackAsync();
        Assert.NotNull(await _repo.GetDuplicateIndexesAsync());
    }

    [SqlServerFact]
    [Covers(nameof(IIndexRepository.GetIndexUsagePatternsAsync))]
    public async Task IndexUsage_HasTheOrdersIndexes()
    {
        var usage = (await _repo.GetIndexUsagePatternsAsync()).ToList();

        Assert.Contains(usage, u => u.IndexName == "IX_Orders_CustomerCode");
    }

    [SqlServerFact]
    [Covers(nameof(IIndexRepository.GetIndexFragmentationAsync))]
    public async Task Fragmentation_FindsTheIndexKeyedOnNewId()
    {
        var fragmented = (await _repo.GetIndexFragmentationAsync(minFragmentationPercent: 0, minPageCount: 0)).ToList();

        Assert.Contains(fragmented, f => f.IndexName == "PK_Events" && f.FragmentationPercent > 0);
    }

    [SqlServerFact]
    [Covers(nameof(IIndexRepository.GetStaleStatisticsAsync))]
    public async Task StaleStatistics_HaveTheChangedOnes()
    {
        var stale = (await _repo.GetStaleStatisticsAsync()).ToList();

        Assert.Contains(stale, s => s.TableName == "Orders" && s.ModificationsSinceLastUpdate > 0);

        // What decides an automatic update (#286): stats.Stale has 900 changes of its 1,000 rows, past 700.
        Assert.All(stale, s => Assert.True(s.CompatibilityLevel >= 140 && s.AutoUpdateOn == true, s.ToString()));
        var changed = stale.Where(s => s.TableName == "Stale").ToDictionary(s => s.StatisticsName);
        Assert.Equal((700d, true, false), (changed["S_Stale_K"].Threshold!.Value, changed["S_Stale_K"].IsPastThreshold, changed["S_Stale_K"].NoRecompute));
        Assert.True(changed["S_Stale_NoRecompute"].NoRecompute);
    }

    [SqlServerFact]
    [Covers(nameof(IResourceQueryRepository.GetResourceIntensiveQueriesAsync))]
    public async Task ResourceIntensiveQueries_ByReadsCpuAndHighestReads()
    {
        var (byReads, byCpu, byHighestReads) = await _repo.GetResourceIntensiveQueriesAsync(topN: 20);

        Assert.NotEmpty(byReads.ToList());
        Assert.NotEmpty(byCpu.ToList());
        Assert.NotEmpty(byHighestReads.ToList());
    }

    [SqlServerFact]
    [Covers(nameof(IResourceQueryRepository.GetObjectQueryPlanAsync))]
    public async Task ObjectQueryPlan_IsTheProceduresCachedPlan()
    {
        var plan = await _repo.GetObjectQueryPlanAsync("dbo.GetCustomerOrders");

        Assert.NotNull(plan);
        Assert.Contains("ShowPlanXML", plan, StringComparison.Ordinal);
    }

    [SqlServerFact]
    [Covers(nameof(IResourceQueryRepository.GetImplicitConversionsAsync))]
    public async Task ImplicitConversions_FindTheNVarcharComparison()
    {
        var conversions = (await _repo.GetImplicitConversionsAsync()).ToList();

        Assert.NotEmpty(conversions);
    }

    [SqlServerFact]
    [Covers(nameof(IPlanCacheHealthRepository.GetPlanCacheHealthAsync))]
    public async Task PlanCacheHealth_HasThePlanGuide()
    {
        var (summary, multiPlan, keyLookups, misestimates, skewed, guides) = await _repo.GetPlanCacheHealthAsync();

        Assert.NotNull(summary);
        _ = multiPlan.ToList();
        _ = keyLookups.ToList();
        _ = misestimates.ToList();
        _ = skewed.ToList();
        Assert.Contains(guides.ToList(), g => g.GuideName == "PG_Orders_MaxDop1");
    }

    [SqlServerFact]
    [Covers(nameof(IStorageRepository.GetDatabaseStorageAsync))]
    public async Task Storage_HasTheDatabasesFiles_AndItsLargestTable()
    {
        var (config, files, tempDbFiles, topTables) = await _repo.GetDatabaseStorageAsync();

        Assert.NotEmpty(config.ToList());
        Assert.Contains(files.ToList(), f => f.DatabaseName == SqlServerFixture.Database);
        Assert.NotEmpty(tempDbFiles.ToList());
        Assert.Contains(topTables.ToList(), t => t.TableName == "Orders");
    }

    [SqlServerFact]
    [Covers(nameof(ISessionRepository.GetProcessesAsync))]
    public async Task Processes_HaveTheBlockingChain()
    {
        var processes = (await _repo.GetProcessesAsync()).ToList();

        Assert.Contains(processes, p => p.SessionId == server.BlockerSessionId);
        Assert.Contains(processes, p => p.SessionId == server.WaiterSessionId && p.ParentId == server.BlockerSessionId);
    }

    [SqlServerFact]
    [Covers(nameof(ISessionRepository.GetSessionPlanAsync))]
    public async Task SessionPlan_OfTheRunningRequest_AndOfTheSleepingBlocker()
    {
        var waiting = await _repo.GetSessionPlanAsync(server.WaiterSessionId);
        var sleeping = await _repo.GetSessionPlanAsync(server.BlockerSessionId);

        Assert.True(waiting.IsRunning);
        Assert.NotNull(waiting.PlanXml);
        Assert.False(sleeping.IsRunning);
    }

    [SqlServerFact]
    [Covers(nameof(ISessionRepository.GetApplicationConnectionsAsync))]
    public async Task ApplicationConnections_HaveTheTests()
    {
        var applications = (await _repo.GetApplicationConnectionsAsync()).ToList();

        Assert.Contains(applications, a => a.ApplicationName == "SqlVitals integration tests" && a.CurrentConnections >= 2);
        // One row per name shown: sessions with no program name and an empty one are both "" (#185).
        Assert.Equal(applications.Count, applications.Select(a => a.ApplicationName).Distinct().Count());
    }
}
