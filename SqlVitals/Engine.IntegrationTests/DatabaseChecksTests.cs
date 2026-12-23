using System.Globalization;
using SqlVitals.Engine.Backups;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>
/// The config checks of #289 to #295 against a real server: a database before and after DBCC
/// CHECKDB, damaged pages in msdb, a file growing by a percentage, a log grown in small steps and
/// a foreign key that isn't trusted. Each fix is run, and the cache's validator must move on for it.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class DatabaseChecksTests(SqlServerFixture server) : IAsyncLifetime
{
    private const string Db = "SqlVitalsIT_Checks";

    private readonly ConfigurationRepository _repo = new(server.Target);

    public async Task InitializeAsync()
    {
        if (TestServer.ConnectionString is not null)
            await server.RunAsync($"{Drop} CREATE DATABASE [{Db}];");
    }

    public async Task DisposeAsync()
    {
        if (TestServer.ConnectionString is not null)
            await server.RunAsync(Drop);
    }

    private const string Drop = $"IF DB_ID(N'{Db}') IS NOT NULL BEGIN ALTER DATABASE [{Db}] SET ONLINE; ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Db}]; END;";

    private async Task<IReadOnlyList<ConfigCheck>> ChecksAsync(ConfigCheckKind kind, ConfigCheckLimits? limits = null)
    {
        var list = await _repo.GetConfigurationChecksAsync(limits);
        Assert.False(list.PartlyFailed, string.Join("; ", list.Checks.Where(c => c.Status == ConfigCheckStatus.NotChecked).Select(c => c.Explanation)));
        return list.Checks.Where(c => c.Kind == kind).ToList();
    }

    [SqlServerFact]
    public async Task ADatabaseNeverChecked_Warns_UntilItsCheckDbPasses()
    {
        var before = Assert.Single(await ChecksAsync(ConfigCheckKind.LastCheckDb), c => c.Scope == Db);
        Assert.Equal((ConfigCheckStatus.Warn, "Never"), (before.Status, before.Current));
        var validator = await _repo.GetConfigurationValidatorAsync();

        await server.RunAsync(before.FixScript!);

        Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.LastCheckDb), c => c.Scope == Db && c.IsWarning);
        Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync());
    }

    [SqlServerFact]
    public async Task ADamagedPageInMsdb_IsCritical_AndListed_UntilItIsRepaired()
    {
        await server.RunAsync($"""
            INSERT msdb.dbo.suspect_pages (database_id, file_id, page_id, event_type, error_count, last_update_date)
            VALUES (DB_ID(N'{Db}'), 1, 99, 2, 3, GETDATE());
            """);
        try
        {
            var figures = await server.NewRepository().GetServerChecksAsync(
                new ServerChecksRequest(new BackupRpo(BackupRpo.DefaultFullMaxAge, BackupRpo.DefaultLogMaxAge), null, TimeSpan.FromMinutes(5)));
            var page = Assert.Single(figures.SuspectPages!, p => p.Database == Db);
            Assert.Equal((1, 99L, 2, 3), (page.FileId, page.PageId, page.EventType, page.ErrorCount));
            Assert.Equal(Db, page.FileName);

            var check = Assert.Single(await ChecksAsync(ConfigCheckKind.DamagedPages), c => c.Scope == Db);
            Assert.Equal((ConfigCheckStatus.Warn, "1 damaged page"), (check.Status, check.Current));
            var validator = await _repo.GetConfigurationValidatorAsync();

            await server.RunAsync($"UPDATE msdb.dbo.suspect_pages SET event_type = 5 WHERE database_id = DB_ID(N'{Db}');");

            Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.DamagedPages), c => c.IsWarning);
            Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync());

            // Renaming the database moves its create_date on, and mustn't hide the damage. A clean CHECKDB since clears it.
            await server.RunAsync($"UPDATE msdb.dbo.suspect_pages SET event_type = 2 WHERE database_id = DB_ID(N'{Db}');");
            await server.RunAsync($"ALTER DATABASE [{Db}] MODIFY NAME = [{Db}2]; ALTER DATABASE [{Db}2] MODIFY NAME = [{Db}];");
            Assert.Contains(await ChecksAsync(ConfigCheckKind.DamagedPages), c => c.IsWarning && c.Scope == Db);
            await server.RunAsync($"WAITFOR DELAY '00:00:01'; DBCC CHECKDB (N'{Db}') WITH NO_INFOMSGS;");
            Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.DamagedPages), c => c.IsWarning);
        }
        finally
        {
            await server.RunAsync($"DELETE msdb.dbo.suspect_pages WHERE database_id = DB_ID(N'{Db}');");
        }
    }

    [SqlServerFact]
    public async Task ALargeFileGrowingByAPercentage_Warns_UntilItsScriptIsRun()
    {
        await server.RunAsync($"ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}', SIZE = 1100MB); ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}', FILEGROWTH = 10%);");
        var check = Assert.Single(await ChecksAsync(ConfigCheckKind.Autogrowth), c => c.IsWarning);
        Assert.Equal(Db, check.Scope);
        Assert.Contains("next 110 MB", check.Current, StringComparison.Ordinal);
        // DB Storage marks the same file.
        var (_, files, _, _) = await server.NewRepository().GetDatabaseStorageAsync();
        Assert.Equal([Db], files.Where(DatabaseFileGrowth.NeedsFixed).Select(f => f.LogicalFileName));
        var validator = await _repo.GetConfigurationValidatorAsync();

        await server.RunAsync(check.FixScript!);

        Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.Autogrowth), c => c.IsWarning);
        Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync());
        Assert.Contains("mb=1100", await server.DescribeAsync($"SELECT size / 128 AS mb FROM sys.master_files WHERE database_id = DB_ID(N'{Db}') AND type = 0"),
                        StringComparison.Ordinal);
    }

    // The same change to two files: a checksum of checksums would cancel out, and keep both warnings in the cache.
    [SqlServerFact]
    public async Task TheSameGrowthSetOnTwoFiles_MovesTheValidatorOn()
    {
        await server.RunAsync($"ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}', FILEGROWTH = 10%); ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}_log', FILEGROWTH = 10%);");
        var validator = await _repo.GetConfigurationValidatorAsync();

        await server.RunAsync($"ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}', FILEGROWTH = 64MB); ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}_log', FILEGROWTH = 64MB);");

        Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync());
    }

    [SqlServerFact]
    public async Task ALogGrownInSmallSteps_IsCounted_AndTheValidatorMovesOn_WhenItIsShrunkAndGrownBackToTheSameSize()
    {
        var limits = new ConfigCheckLimits(ConfigCheckLimits.DefaultCheckDbMaxDays, ConfigCheckLimits.MinLogFragments);
        var log    = $"{Db}_log";
        await server.RunAsync(string.Create(CultureInfo.InvariantCulture, $"""
            ALTER DATABASE [{Db}] SET RECOVERY SIMPLE;
            DECLARE @mb int = 9, @sql nvarchar(400);
            WHILE @mb <= 80
            BEGIN
                SET @sql = N'ALTER DATABASE [{Db}] MODIFY FILE (NAME = N''{log}'', SIZE = ' + CAST(@mb AS nvarchar(10)) + N'MB)';
                EXEC (@sql);
                SET @mb += 1;
            END;
            """));
        var counted = await server.DescribeAsync($"SELECT total_vlf_count AS n FROM sys.dm_db_log_stats(DB_ID(N'{Db}'))");

        var check = Assert.Single(await ChecksAsync(ConfigCheckKind.LogFragments, limits), c => c.Scope == Db);
        Assert.True(check.IsWarning, $"{check.Current}; {counted}");
        Assert.StartsWith(counted[2..], check.Current, StringComparison.Ordinal);
        // At the default limit it passes.
        Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.LogFragments), c => c.Scope == Db && c.IsWarning);

        var validator = await _repo.GetConfigurationValidatorAsync(limits);
        Assert.Equal(validator, await _repo.GetConfigurationValidatorAsync(limits));
        await server.RunAsync($"""
            USE [{Db}];
            CHECKPOINT;
            DBCC SHRINKFILE (N'{log}', 1) WITH NO_INFOMSGS;
            CHECKPOINT;
            DBCC SHRINKFILE (N'{log}', 1) WITH NO_INFOMSGS;
            ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{log}', SIZE = 80MB);
            """);
        Assert.Contains("mb=80", await server.DescribeAsync($"SELECT size / 128 AS mb FROM sys.master_files WHERE database_id = DB_ID(N'{Db}') AND type = 1"),
                        StringComparison.Ordinal);
        Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync(limits));
        Assert.DoesNotContain(await ChecksAsync(ConfigCheckKind.LogFragments, limits), c => c.Scope == Db && c.IsWarning);
    }

    [SqlServerFact]
    public async Task ADatabaseOffline_HasItsLogNotChecked_AndTheListIsStillWhole()
    {
        await server.RunAsync($"ALTER DATABASE [{Db}] SET OFFLINE WITH ROLLBACK IMMEDIATE;");

        var checks = await ChecksAsync(ConfigCheckKind.LogFragments);

        // One row for every database not online: the fixture has another.
        var offline = Assert.Single(checks, c => c.Explanation.Contains(Db, StringComparison.Ordinal));
        Assert.Equal(ConfigCheckStatus.NotChecked, offline.Status);
        Assert.Contains("isn't online (offline)", offline.Explanation, StringComparison.Ordinal);
        Assert.Contains(checks, c => c.Status == ConfigCheckStatus.Pass);
    }

    [SqlServerFact]
    public async Task AForeignKeyNotTrusted_IsFound_AndTheScriptMakesItTrusted()
    {
        const string drop = "DROP TABLE IF EXISTS dbo.[CheckChild's]; DROP TABLE IF EXISTS dbo.CheckParent;";
        await server.RunAsync(drop + """
            CREATE TABLE dbo.CheckParent (A int NOT NULL, B int NOT NULL, PRIMARY KEY (A, B));
            CREATE TABLE dbo.[CheckChild's] (Id int NOT NULL PRIMARY KEY, A int NULL, B int NULL, Qty int NULL,
                CONSTRAINT [FK]]Child] FOREIGN KEY (A, B) REFERENCES dbo.CheckParent (A, B),
                CONSTRAINT CK_CheckChild CHECK (Qty > 0),
                CONSTRAINT CK_CheckChildRepl CHECK NOT FOR REPLICATION (Qty < 1000));
            INSERT dbo.CheckParent VALUES (1, 1);
            INSERT dbo.[CheckChild's] VALUES (1, 1, 1, 5), (2, NULL, 7, NULL);
            ALTER TABLE dbo.[CheckChild's] NOCHECK CONSTRAINT ALL;
            ALTER TABLE dbo.[CheckChild's] WITH NOCHECK CHECK CONSTRAINT [FK]]Child], CK_CheckChildRepl;
            """);
        try
        {
            var check = Assert.Single(await ChecksAsync(ConfigCheckKind.Constraints));
            Assert.True(check.IsWarning, check.Current);
            Assert.Equal((SqlServerFixture.Database, "1 foreign key not trusted, 1 check constraint disabled"), (check.Scope, check.Current));
            Assert.Contains("1 constraint marked NOT FOR REPLICATION", check.Explanation, StringComparison.Ordinal);
            var validator = await _repo.GetConfigurationValidatorAsync();

            await server.RunAsync(check.FixScript!);

            // The disabled one was commented out: it is still disabled, and nothing else warns.
            Assert.Equal("1 check constraint disabled", Assert.Single(await ChecksAsync(ConfigCheckKind.Constraints)).Current);
            Assert.NotEqual(validator, await _repo.GetConfigurationValidatorAsync());
            // Its SELECT finds no row in what is there now, and the one that breaks the rule once there is one.
            Assert.StartsWith("no rows", await server.DescribeAsync(BrokenKeyRows(check.FixScript!)), StringComparison.Ordinal);
            await server.RunAsync("ALTER TABLE dbo.[CheckChild's] NOCHECK CONSTRAINT [FK]]Child]; INSERT dbo.[CheckChild's] VALUES (3, 9, 9, 1);");
            Assert.StartsWith("Id=3", await server.DescribeAsync(BrokenKeyRows(check.FixScript!)), StringComparison.Ordinal);
        }
        finally
        {
            await server.RunAsync(drop);
        }
    }

    // The script's query for the foreign key's bad rows.
    private static string BrokenKeyRows(string script)
    {
        var from = script.IndexOf("SELECT c.*", StringComparison.Ordinal);
        return script[from..(script.IndexOf(';', from) + 1)];
    }

    [SqlServerFact]
    public async Task ALoginWithoutThePermissions_SeesNotChecked_NeverAPass()
    {
        const string login = "sqlvitals_it_checks", password = "Bare-login-1!";
        await server.RunAsync($"CREATE LOGIN [{login}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF; CREATE USER [{login}] FOR LOGIN [{login}];");
        // Every login may read suspect_pages as SQL Server is installed: this is a server where that was taken away.
        await server.RunAsync($"USE msdb; CREATE USER [{login}] FOR LOGIN [{login}]; DENY SELECT ON dbo.suspect_pages TO [{login}];");
        try
        {
            var bare = new ConfigurationRepository(new SqlTarget(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(server.Target.ConnectionString)
            {
                UserID = login, Password = password, IntegratedSecurity = false, Pooling = false,
            }.ConnectionString));

            var list = await bare.GetConfigurationChecksAsync();

            foreach (var (kind, names) in new[]
                     {
                         (ConfigCheckKind.DamagedPages, "suspect_pages"), (ConfigCheckKind.LogFragments, "VIEW SERVER STATE"),
                         (ConfigCheckKind.Autogrowth, "VIEW ANY DEFINITION"), (ConfigCheckKind.Constraints, "VIEW DEFINITION"),
                     })
            {
                var found = list.Checks.Where(c => c.Kind == kind).ToList();
                var said  = string.Join("; ", found.Select(c => $"{c.Scope}: {c.Status} {c.Current} {c.Explanation}"));
                Assert.True(found.Exists(c => c.Status == ConfigCheckStatus.NotChecked && c.Explanation.Contains(names, StringComparison.Ordinal)), $"{kind}: {said}");
                // How a database's files grow, it can see for some of them.
                Assert.True(kind == ConfigCheckKind.Autogrowth || found.TrueForAll(c => c.Status == ConfigCheckStatus.NotChecked), $"{kind}: {said}");
            }
            // A missing permission isn't a passing failure: the list may be kept, and a GRANT moves the validator on.
            Assert.False(list.PartlyFailed);
            Assert.Equal(await bare.GetConfigurationValidatorAsync(), await bare.GetConfigurationValidatorAsync());
        }
        finally
        {
            await server.RunAsync($"DROP USER [{login}]; USE msdb; DROP USER [{login}]; DROP LOGIN [{login}];");
        }
    }
}
