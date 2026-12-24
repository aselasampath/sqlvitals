using SqlVitals.Engine.Backups;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>Backups that msdb records and that can't be restored (#316): to NUL, or damaged. Each test has its own database.</summary>
[Collection(SqlServerTestGroup.Name)]
public class UnusableBackupTests(SqlServerFixture server)
{
    private static readonly BackupRpo Rpo = BackupRpo.Default;

    private readonly IWaitStatsRepository _repo = server.NewRepository();

    [SqlServerFact]
    public Task BackedUpOnlyToNul_HasNoUsableBackup() => WithDatabaseAsync("SqlVitalsIT_Nul", async db =>
    {
        await server.RunAsync($"BACKUP DATABASE [{db}] TO DISK = N'nul'; BACKUP DATABASE [{db}] TO DISK = N'NUL' WITH DIFFERENTIAL;");

        var read = await ReadAsync(db);
        var state = await StateAsync(db);
        Assert.True(read is { Status: BackupStatus.NoFullBackup, Full: null, Differential: null, RecoveryPoint: null }, state);
        Assert.True(read.Row.SkippedFull?.Reason == SkippedReason.Discarded, state);
        Assert.Contains("went to NUL", read.WarningsText);
        Assert.True(await IsPastRpoAsync(db), state);

        // A copy-only full to disk counts. The differential after it is still based on the one that went to NUL.
        await server.RunAsync($"""
            BACKUP DATABASE [{db}] TO DISK = N'{db}_copy.bak' WITH INIT, COPY_ONLY;
            BACKUP DATABASE [{db}] TO DISK = N'{db}_diff.bak' WITH INIT, DIFFERENTIAL;
            """);
        read = await ReadAsync(db);
        state = await StateAsync(db);
        Assert.True(read is { Full.CopyOnly: true, Differential: null, Row.SkippedDifferential.Reason: SkippedReason.BaseDiscarded }, state);
        Assert.True(read.RecoveryPoint == read.Full!.Finish, state);
    });

    [SqlServerFact]
    public Task AStripeToNul_LosesTheBackup() => WithDatabaseAsync("SqlVitalsIT_Stripe", async db =>
    {
        await server.RunAsync($"BACKUP DATABASE [{db}] TO DISK = N'{db}_1.bak', DISK = N'NUL:' WITH FORMAT;");

        var read = await ReadAsync(db);
        Assert.True(read is { Full: null, Row.SkippedFull.Reason: SkippedReason.Discarded }, await StateAsync(db));
    });

    [SqlServerFact]
    public Task ADamagedBackup_IsPassedOver_ForTheOneBeforeIt() => WithDatabaseAsync("SqlVitalsIT_Damaged", async db =>
    {
        await server.RunAsync($"ALTER DATABASE [{db}] SET RECOVERY SIMPLE; BACKUP DATABASE [{db}] TO DISK = N'{db}_good.bak' WITH INIT;");
        var good = (await ReadAsync(db)).Full;
        Assert.True(good is not null, await StateAsync(db));

        await server.RunAsync($"""
            WAITFOR DELAY '00:00:01.100';
            BACKUP DATABASE [{db}] TO DISK = N'{db}_bad.bak' WITH INIT;
            UPDATE msdb.dbo.backupset SET is_damaged = 1
            WHERE backup_set_id = (SELECT MAX(backup_set_id) FROM msdb.dbo.backupset WHERE database_name = N'{db}');
            BACKUP DATABASE [{db}] TO DISK = N'{db}_diff.bak' WITH INIT, DIFFERENTIAL;
            """);

        var read = await ReadAsync(db);
        var state = await StateAsync(db);
        Assert.True(read.Full == good, state);
        Assert.True(read.Row is { SkippedFull.Reason: SkippedReason.Damaged, SkippedDifferential.Reason: SkippedReason.BaseDamaged }, state);
        Assert.True(read.RecoveryPoint == good!.Finish, state);
    });

    [SqlServerTheory]
    [InlineData("FULL",         "BACKUP DATABASE [{0}] TO DISK = N'{0}_clear.bak' WITH INIT")]
    [InlineData("COPY_ONLY",    "BACKUP DATABASE [{0}] TO DISK = N'{0}_clear.bak' WITH INIT, COPY_ONLY")]
    [InlineData("DIFFERENTIAL", "BACKUP DATABASE [{0}] TO DISK = N'{0}_clear.bak' WITH INIT, DIFFERENTIAL")]
    public Task ALogBackupToNul_BreaksTheChain_UntilTheNextFullOrDifferential(string kind, string clear) =>
        WithDatabaseAsync("SqlVitalsIT_Gap_" + kind, async db =>
    {
        await server.RunAsync($"""
            BACKUP DATABASE [{db}] TO DISK = N'{db}_full.bak' WITH INIT;
            CREATE TABLE [{db}].dbo.T (Id int);
            BACKUP LOG [{db}] TO DISK = N'{db}_log1.trn' WITH INIT;
            WAITFOR DELAY '00:00:01.100';
            INSERT [{db}].dbo.T VALUES (1);
            BACKUP LOG [{db}] TO DISK = N'NUL' WITH COPY_ONLY;
            """);
        // Copy-only: the chain is as it was.
        var read = await ReadAsync(db);
        Assert.True(read.Row.LogGap is null && read.Status == BackupStatus.Ok, await StateAsync(db));
        var before = read.Log!.Finish;

        await server.RunAsync($"""
            BACKUP LOG [{db}] TO DISK = N'NUL';
            WAITFOR DELAY '00:00:01.100';
            INSERT [{db}].dbo.T VALUES (2);
            BACKUP LOG [{db}] TO DISK = N'{db}_log2.trn' WITH INIT;
            """);
        read = await ReadAsync(db);
        var state = await StateAsync(db);
        Assert.True(read.Status == BackupStatus.LogChainBroken && read.Row.LogGap?.Reason == SkippedReason.Discarded, state);
        Assert.True(read.Log!.Finish > before && read.RecoveryPoint == before, $"{read.RecoveryPoint} {before} {state}");
        Assert.True(await IsPastRpoAsync(db), state);

        await server.RunAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, clear, db) + ";");
        read = await ReadAsync(db);
        state = await StateAsync(db);
        Assert.True(read.Row.LogGap is null && read.Status == BackupStatus.Ok, $"{read.WarningsText} {state}");
        Assert.False(await IsPastRpoAsync(db), state);
    });

    [SqlServerFact]
    public Task TheHealthChecksWindow_HidesNoGap() => WithDatabaseAsync("SqlVitalsIT_Window", async db =>
    {
        await server.RunAsync($"BACKUP DATABASE [{db}] TO DISK = N'{db}_full.bak' WITH INIT; CREATE TABLE [{db}].dbo.T (Id int); BACKUP LOG [{db}] TO DISK = N'NUL';");
        await server.RunAsync($"INSERT [{db}].dbo.T VALUES (1); BACKUP LOG [{db}] TO DISK = N'{db}_log.trn' WITH INIT;");
        var backups = new BackupRepository(server.Target);

        // The full within the window: the gap reads as it does on the page.
        var page   = await ReadAsync(db);
        var recent = Assert.Single((await backups.GetRecentBackupStatusAsync(Rpo)).Databases, d => d.Name == db);
        var state  = await StateAsync(db);
        Assert.True(page.Status == BackupStatus.LogChainBroken && recent.Status == page.Status && recent.Row.LogGap == page.Row.LogGap, state);

        // The full outside it, the log backups (dated an hour ahead) inside: no gap to count from,
        // and the database is flagged for its full instead.
        await server.RunAsync($"UPDATE msdb.dbo.backupset SET backup_finish_date = DATEADD(HOUR, 1, backup_finish_date) WHERE database_name = N'{db}' AND type = 'L'; WAITFOR DELAY '00:00:01.100';");
        var noWindow = new BackupRpo(TimeSpan.Zero, TimeSpan.Zero);
        recent = Assert.Single((await backups.GetRecentBackupStatusAsync(noWindow)).Databases, d => d.Name == db);
        state  = await StateAsync(db);
        Assert.True(recent is { Status: BackupStatus.NoFullBackup, Full: null, Log: not null }, state);
        Assert.Contains(db, (await _repo.GetServerChecksAsync(new ServerChecksRequest(noWindow, null, TimeSpan.FromMinutes(5)))).PastRpo!);
    });

    private async Task<DatabaseBackup> ReadAsync(string db) =>
        Assert.Single((await _repo.GetBackupStatusAsync(Rpo)).Databases, d => d.Name == db);

    // What the health check and its alert count: the same rules over the RPO's window.
    private async Task<bool> IsPastRpoAsync(string db) =>
        (await _repo.GetServerChecksAsync(new ServerChecksRequest(Rpo, null, TimeSpan.FromMinutes(5)))).PastRpo!.Contains(db);

    private Task<string> StateAsync(string db) => server.DescribeAsync($"""
        SELECT b.backup_set_id, b.type, b.is_copy_only, b.is_damaged, b.backup_finish_date, b.first_lsn, b.last_lsn,
               b.backup_set_uuid, b.differential_base_guid, mf.family_sequence_number, mf.physical_device_name, d.create_date
        FROM msdb.dbo.backupset b
        JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = b.media_set_id
        LEFT JOIN sys.databases d ON d.name = b.database_name COLLATE DATABASE_DEFAULT
        WHERE b.database_name = N'{db}'
        ORDER BY b.backup_set_id, mf.family_sequence_number
        """);

    // msdb keeps whole seconds and create_date has milliseconds: a backup in the database's first
    // second would read as being of an earlier one.
    private async Task WithDatabaseAsync(string db, Func<string, Task> test)
    {
        var drop = $"IF DB_ID(N'{db}') IS NOT NULL DROP DATABASE [{db}]; EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{db}';";
        await server.RunAsync(drop);
        await server.RunAsync($"CREATE DATABASE [{db}];");
        try
        {
            await server.RunAsync($"ALTER DATABASE [{db}] SET RECOVERY FULL; WAITFOR DELAY '00:00:01.100';");
            await test(db);
        }
        finally
        {
            await server.RunAsync(drop);
        }
    }
}
