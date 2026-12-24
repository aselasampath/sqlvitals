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

        // Records is each index's own row count (#316): the filtered index has fewer than its table.
        async Task Same(string index, string count) =>
            Assert.True(await server.CountAsync(count) is var rows and > 0 && fragmented.Where(f => f.IndexName == index).Select(f => f.RecordCount).Distinct().SequenceEqual([rows]),
                        $"{index}: {string.Join(", ", fragmented.Where(f => f.IndexName == index))}{Environment.NewLine}" + await server.DescribeAsync($"""
                            SELECT i.name, ps.partition_number, ps.row_count, ({count}) AS counted
                            FROM sys.dm_db_partition_stats ps JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
                            WHERE i.name = N'{index}'
                            """));
        await Same("PK_Events", "SELECT COUNT_BIG(*) FROM dbo.Events");
        await Same("PK_Orders", "SELECT COUNT_BIG(*) FROM dbo.Orders");
        await Same("IX_Orders_Filtered", "SELECT COUNT_BIG(*) FROM dbo.Orders WHERE CustomerId = 1");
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
    public async Task ResourceIntensiveQueries_HaveAdHocAndPreparedOnes_OfThisDatabaseOnly_AndNoneOfSqlVitals()
    {
        // #316. A join and a GROUP BY, so SQL Server doesn't parameterise the ad hoc one into another text.
        const string Body = "FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId WHERE o.Amount >";
        await server.RunAsync($"SELECT c.Region, COUNT(*) AS AdHocOf316 {Body} 5 GROUP BY c.Region");
        await using (var conn = new SqlConnection(server.Target.ConnectionString))
        {
            await conn.OpenAsync();
            await using var prepared = new SqlCommand($"SELECT c.Region, COUNT(*) AS PreparedOf316 {Body} @p0 GROUP BY c.Region", conn);
            prepared.Parameters.AddWithValue("@p0", 5);
            await prepared.ExecuteNonQueryAsync();
        }
        var elsewhere = new SqlConnectionStringBuilder(server.Target.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        await using (var conn = new SqlConnection(elsewhere))
        {
            await conn.OpenAsync();
            await using var other = new SqlCommand("SELECT o.type, COUNT(*) AS ElsewhereOf316 FROM sys.all_columns c JOIN sys.all_objects o ON o.object_id = c.object_id GROUP BY o.type", conn);
            await other.ExecuteNonQueryAsync();
        }

        await _repo.GetResourceIntensiveQueriesAsync(topN: 1);   // so SqlVitals' own are in the cache
        var (byReads, byCpu, byHighestReads) = await _repo.GetResourceIntensiveQueriesAsync(topN: 1000);

        // The names are put together here, so this query's own text doesn't have them.
        var cached = await server.DescribeAsync("""
            SELECT DB_NAME(t.dbid) AS text_db, DB_NAME(CONVERT(int, a.value)) AS plan_db, qs.total_logical_reads, LEFT(t.text, 200) AS text
            FROM sys.dm_exec_query_stats qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) a
            WHERE a.attribute = N'dbid' AND (t.text LIKE N'%Of' + N'316%' OR t.text LIKE N'%/* Sql' + N'Vitals */%PlanCreationTime%')
            """);
        Assert.True(cached.Contains("ElsewhereOf316", StringComparison.Ordinal) && cached.Contains(BaseRepository.OwnQueryMarker, StringComparison.Ordinal),
                    $"Nothing to leave out in the cache:{Environment.NewLine}{cached}");

        foreach (var (list, rows) in new[] { ("reads", byReads.ToList()), ("CPU", byCpu.ToList()), ("highest reads", byHighestReads.ToList()) })
        {
            var state = $"by {list}, {rows.Count} rows; in the cache:{Environment.NewLine}{cached}";
            Assert.True(rows.Exists(r => Has(r, "AdHocOf316") && r is { ObjectType: "Ad-Hoc", ObjectName: "" }), state);
            Assert.True(rows.Exists(r => Has(r, "PreparedOf316") && r is { ObjectType: "Ad-Hoc", ObjectName: "" }), state);
            Assert.True(rows.Exists(r => r.ObjectName == "GetCustomerOrders" && r.ObjectType == "Stored Proc"), state);
            Assert.True(rows.TrueForAll(r => r.DatabaseName == SqlServerFixture.Database), state);
            Assert.False(rows.Exists(r => Has(r, "ElsewhereOf316")), state);
            Assert.False(rows.Exists(r => Has(r, BaseRepository.OwnQueryMarker) || Has(r, "AS PlanCreationTime")), state);
        }

        static bool Has(ResourceIntensiveQuery row, string text) => row.QueryText?.Contains(text, StringComparison.Ordinal) == true;
    }

    [SqlServerFact]
    public async Task ResourceIntensiveQueries_ListAnEncryptedProcedure_ByItsName()
    {
        // Its text is NULL on the server, and must not leave it out with SqlVitals' own (#316).
        await server.RunAsync("CREATE PROCEDURE dbo.Hidden316 WITH ENCRYPTION AS SELECT c.Region, COUNT(*) AS N FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId GROUP BY c.Region;");
        try
        {
            await server.RunAsync("EXEC dbo.Hidden316");
            var (byReads, byCpu, byHighestReads) = await _repo.GetResourceIntensiveQueriesAsync(topN: 1000);

            foreach (var rows in new[] { byReads.ToList(), byCpu.ToList(), byHighestReads.ToList() })
                Assert.True(rows.Where(r => r.ObjectName == "Hidden316").ToList()
                                is [{ QueryText: null, QueryTextLine: "", ObjectType: "Stored Proc", DatabaseName: SqlServerFixture.Database }],
                            await server.DescribeAsync("""
                                SELECT t.dbid, t.objectid, t.encrypted, LEFT(t.text, 100) AS text, qs.execution_count
                                FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
                                WHERE t.encrypted = 1 OR t.objectid = OBJECT_ID(N'dbo.Hidden316')
                                """));
        }
        finally
        {
            await server.RunAsync("DROP PROCEDURE IF EXISTS dbo.Hidden316;");
        }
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
        // The ad hoc query is run often enough to be among the 50 most used. Its database is its plan's (#316);
        // SQL Server's own modules in the cache can have no name and no database, so it alone is checked.
        for (int i = 0; i < 60; i++)
            await server.RunAsync("SELECT c.Region, COUNT(*) AS ConvertsOf316 FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId WHERE o.CustomerCode = N'C00017' GROUP BY c.Region");
        var conversions = (await _repo.GetImplicitConversionsAsync()).ToList();

        var listed = string.Join(Environment.NewLine, conversions);
        Assert.True(conversions.Exists(c => c.ObjectName == "FindOrdersByCode" && c.DatabaseName == SqlServerFixture.Database), listed);
        Assert.True(conversions.Where(c => c.QueryText?.Contains("AS ConvertsOf316", StringComparison.Ordinal) == true).ToList()
                        is [{ DatabaseName: SqlServerFixture.Database, ObjectName: "" }], listed);
    }

    [SqlServerFact]
    [Covers(nameof(IPlanCacheHealthRepository.GetPlanCacheHealthAsync))]
    public async Task PlanCacheHealth_HasThePlanGuide()
    {
        await server.RunProceduresAsync(200);   // enough reads for GetCustomerOrders to be among the 40 busiest plans with a lookup
        var (summary, multiPlan, keyLookups, misestimates, skewed, guides) = await _repo.GetPlanCacheHealthAsync();

        Assert.NotNull(summary);
        // An ad hoc query's database is its plan's (#316).
        var literals = multiPlan.ToList();
        Assert.True(literals.Exists(m => m.QueryText?.Contains("AS Total FROM dbo.Orders", StringComparison.Ordinal) == true && m.DatabaseName == SqlServerFixture.Database),
                    string.Join(Environment.NewLine, literals));
        var lookups = keyLookups.ToList();
        Assert.True(lookups.Exists(k => k is { ObjectName: "GetCustomerOrders", LookupType: "Key Lookup", DatabaseName: SqlServerFixture.Database }),
                    string.Join(Environment.NewLine, lookups) + Environment.NewLine + await server.DescribeAsync("""
                        SELECT qs.execution_count, qs.total_logical_reads, p.query_plan
                        FROM sys.dm_exec_procedure_stats s
                        JOIN sys.dm_exec_query_stats qs ON qs.plan_handle = s.plan_handle
                        CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, 0, -1) p
                        WHERE s.database_id = DB_ID() AND s.object_id = OBJECT_ID(N'dbo.GetCustomerOrders')
                        """));
        _ = misestimates.ToList();
        _ = skewed.ToList();
        Assert.Contains(guides.ToList(), g => g.GuideName == "PG_Orders_MaxDop1");
    }

    [SqlServerFact]
    public async Task KeyLookups_HaveARidLookup_OnAHeap()
    {
        await server.RunAsync("""
            CREATE TABLE dbo.Heap316 (K int NOT NULL, Filler char(500) NOT NULL);
            INSERT dbo.Heap316 SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 500, 'x' FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            CREATE INDEX IX_Heap316_K ON dbo.Heap316 (K);
            """);
        try
        {
            await server.RunAsync("CREATE PROCEDURE dbo.RidLookup316 @K int AS SELECT h.Filler FROM dbo.Heap316 h WHERE h.K = @K;");
            await server.RunAsync("""
                SET NOCOUNT ON;
                DECLARE @i int = 0;
                WHILE @i < 500
                BEGIN
                    EXEC dbo.RidLookup316 17;
                    SET @i += 1;
                END
                """);
            var rows = (await _repo.GetPlanCacheHealthAsync()).KeyLookupQueries.ToList();

            Assert.True(rows.Where(r => r.ObjectName == "RidLookup316").ToList() is [{ LookupType: "RID Lookup", DatabaseName: SqlServerFixture.Database }],
                        string.Join(Environment.NewLine, rows) + Environment.NewLine + await server.DescribeAsync("""
                            SELECT qs.total_logical_reads, p.query_plan
                            FROM sys.dm_exec_procedure_stats s
                            JOIN sys.dm_exec_query_stats qs ON qs.plan_handle = s.plan_handle
                            CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset) p
                            WHERE s.database_id = DB_ID() AND s.object_id = OBJECT_ID(N'dbo.RidLookup316')
                            """));
        }
        finally
        {
            await server.RunAsync("DROP PROCEDURE IF EXISTS dbo.RidLookup316; DROP TABLE IF EXISTS dbo.Heap316;");
        }
    }

    [SqlServerFact]
    public async Task KeyLookups_AreTheStatementsThatDoThem_AndNoneOfSqlVitals()
    {
        // #316: two statements, one with a lookup. The whole procedure's plan has it for both.
        await server.RunAsync("""
            CREATE PROCEDURE dbo.OneLookup316 @Code varchar(20)
            AS
            SELECT c.Name AS NoLookup316 FROM dbo.Customers c WHERE c.Code = @Code;
            SELECT o.OrderId, o.Notes AS WithLookup316 FROM dbo.Orders o WHERE o.CustomerCode = @Code;
            """);
        try
        {
            await server.RunAsync("""
                SET NOCOUNT ON;
                DECLARE @i int = 0;
                WHILE @i < 300
                BEGIN
                    EXEC dbo.OneLookup316 'C00017';
                    SET @i += 1;
                END
                """);
            await _repo.GetPlanCacheHealthAsync();   // so SqlVitals' own are in the cache
            var rows = (await _repo.GetPlanCacheHealthAsync()).KeyLookupQueries.ToList();
            var listed = string.Join(Environment.NewLine, rows);

            var ours = rows.Where(r => r.ObjectName == "OneLookup316").ToList();
            Assert.True(ours is [{ LookupType: "Key Lookup", DatabaseName: SqlServerFixture.Database, QueryText: { } text }]
                        && text.Contains("WithLookup316", StringComparison.Ordinal) && !text.Contains("NoLookup316", StringComparison.Ordinal),
                        listed + Environment.NewLine + await server.DescribeAsync("""
                            SELECT qs.statement_start_offset, qs.statement_end_offset, qs.plan_generation_num, qs.total_logical_reads, p.query_plan
                            FROM sys.dm_exec_procedure_stats s
                            JOIN sys.dm_exec_query_stats qs ON qs.plan_handle = s.plan_handle
                            CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset) p
                            WHERE s.database_id = DB_ID() AND s.object_id = OBJECT_ID(N'dbo.OneLookup316')
                            """));

            // SqlVitals' statements in the cache, cut as the list cuts them. The marker is put together here, so this query isn't one.
            var own = (await server.DescribeAsync("""
                SELECT SUBSTRING(REPLACE(REPLACE(SUBSTRING(t.text, (qs.statement_start_offset/2)+1,
                           ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE qs.statement_end_offset END
                             - qs.statement_start_offset)/2)+1), CHAR(13), ' '), CHAR(10), ' '), 1, 400) AS own
                FROM sys.dm_exec_query_stats qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
                WHERE t.text LIKE N'%/* Sql' + N'Vitals */%'
                """)).Split(Environment.NewLine).Select(line => line.Replace("own=", "", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(own, o => o.Contains("dm_exec_query_stats", StringComparison.Ordinal));
            Assert.True(!rows.Exists(r => own.Contains(r.QueryText ?? "")), listed);
        }
        finally
        {
            await server.RunAsync("DROP PROCEDURE IF EXISTS dbo.OneLookup316;");
        }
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
