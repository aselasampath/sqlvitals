using System.Data;
using System.Globalization;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.TableStatistics;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Table Statistics' reads (#242). Each runs through the chosen database's <c>sp_executesql</c>, so
/// the one connection string serves them all and nothing about the connection changes. Which views
/// wait on a schema change was checked on SQL Server 2017-2025; the .sql files say what was found.
/// </summary>
public sealed class TableStatisticsRepository(SqlTarget target, ServerCapabilitiesCache? capabilities = null)
    : BaseRepository(target, capabilities), ITableStatisticsCacheSource
{
    private const string LockedList = "which tables are locked";
    private const string SizeList   = TableReadFailure.Sizes;
    private const string UsageList  = "index reads and writes";
    private const string StartTime  = "when the server restarted";
    private const string SomeHealth = "the statistics of some tables";
    private const string StatisticsRead = TableReadFailure.Statistics;

    // What "lacks SELECT" means here, and what else would do: a monitoring login may well not want to read rows.
    private const string WhySelect = " SQL Server shows a table's statistics only to a login with SELECT on their columns, or that owns the table, or in db_owner or db_ddladmin. " + TableReadFailure.SelectWarning;

    private readonly string? _login = target.Login;

    public async Task<TableDatabases> GetTableDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var isAzure = (await CapabilitiesAsync(cancellationToken)).IsAzureSqlDatabase;
        using var conn = CreateConnection();
        var rows = (await Q(conn, SqlScripts.Get("TableStatistics/Databases"), cancellationToken)).ToList();
        var connected = await ConnectedAsync(conn, cancellationToken);
        var names = rows.Select(r => (string)r.Name).ToList();
        return isAzure
            ? new TableDatabases(connected, [connected], false)
            : new TableDatabases(connected, names.Contains(connected) ? names : [.. names, connected], true);
    }

    public async Task<TableSizeList> GetTableSizesAsync(string? database, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var failures = new List<TableReadFailure>();

        var tables = (await In(conn, database, SqlScripts.Get("TableStatistics/Tables"), cancellationToken))
            .Select(r => ((int)r.ObjectId, (string)r.SchemaName, (string)r.TableName)).ToList();

        if (!await SeesAllTablesAsync(conn, database, cancellationToken))
            failures.Add(new TableReadFailure(TableReadFailure.Names, Explained(new PermissionNeeded("VIEW DEFINITION", PermissionScope.Database, await NamedAsync(conn, database, cancellationToken)), out var fix), fix));

        var sizeRows = await PartlyAsync(conn, database, SqlScripts.Get("TableStatistics/TableSizes"), null, SizeList, DatabaseState, failures, cancellationToken);
        var lockRows = await PartlyAsync(conn, database, SqlScripts.Get("TableStatistics/LockedTables"), null, LockedList, ServerState, failures, cancellationToken);

        // Any error here, such as a deadlock, costs the identity columns alone: the list and its sizes are read.
        IReadOnlyList<dynamic>? identityRows = null;
        try
        {
            identityRows = (await In(conn, database, SqlScripts.Get("TableStatistics/IdentityColumns"), cancellationToken)).ToList();
        }
        catch (WaitStatsException ex) when (conn.State == ConnectionState.Open && !cancellationToken.IsCancellationRequested)
        {
            failures.Add(await FailureAsync(conn, TableReadFailure.Identities, ex, DatabaseDefinition, database, cancellationToken));
        }

        var sizes = sizeRows?.ToDictionary(r => (int)r.ObjectId, r => ((long)r.RowsInTable, (long)r.DataPages, (long)r.IndexPages));
        var locked = (lockRows ?? []).Select(r => (int)r.ObjectId).ToHashSet();
        var identities = identityRows?.ToDictionary(r => (int)r.ObjectId, r => new IdentityColumn((string)r.ColumnName, (string)r.TypeName, (int)r.TypePrecision,
                                                                                                  (string?)r.Seed, (string?)r.Increment, (string?)r.LastValue));
        return new TableSizeList(TableSpace.Merge(tables, sizes, locked, identities), failures);
    }

    public async Task<TableIndexList> GetTableIndexesAsync(string? database, int objectId, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var failures = new List<TableReadFailure>();

        var indexes = (await In(conn, database, SqlScripts.Get("TableStatistics/Indexes"), cancellationToken, objectId)).ToList();

        // This read waits for the table's lock, for no longer than its LOCK_TIMEOUT.
        IReadOnlyList<dynamic>? sizeRows = null;
        var isLocked = false;
        try
        {
            sizeRows = (await In(conn, database, SqlScripts.Get("TableStatistics/IndexSizes"), cancellationToken, objectId)).ToList();
        }
        catch (WaitStatsException ex) when (ex.Failure.Kind == SqlFailureKind.LockTimeout)
        {
            isLocked = true;
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            failures.Add(await FailureAsync(conn, SizeList, ex, DatabaseState, database, cancellationToken));
        }

        var usageRows = isLocked ? null : await PartlyAsync(conn, database, SqlScripts.Get("TableStatistics/IndexUsage"), objectId, UsageList, ServerState, failures, cancellationToken);
        var started = await ServerStartedAsync(conn, database, failures, cancellationToken);

        var sizes = sizeRows?.ToDictionary(r => (int)r.IndexId);
        var usage = usageRows?.ToDictionary(r => (int)r.IndexId);
        var list = indexes.Select(i =>
            {
                int id = i.IndexId;
                dynamic? size = sizes?.GetValueOrDefault(id);
                dynamic? use = usage?.GetValueOrDefault(id);
                return new TableIndexSize(id, (string?)i.IndexName, (string)i.IndexType,
                    (bool)i.IsUnique || (bool)i.IsPrimaryKey || (bool)i.IsUniqueConstraint,
                    sizes is null ? null : size is null ? 0L : (long)size.RowsInIndex,
                    sizes is null ? null : size is null ? 0L : (long)size.ReservedPages,
                    sizes is null ? null : size is null ? 0L : (long)size.UsedPages,
                    usage is null ? null : use is null ? 0L : (long)use.Reads,
                    usage is null ? null : use is null ? 0L : (long)use.Writes);
            })
            .OrderByDescending(i => i.ReservedPages ?? -1).ThenBy(i => i.IndexId)
            .ToList();
        return new TableIndexList(list, isLocked, started, failures);
    }

    public async Task<TableHealthBatch> GetTableStatisticsHealthAsync(string? database, IReadOnlyList<int> objectIds, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var failures = new List<TableReadFailure>();
        var level = await CompatibilityLevelAsync(conn, database, failures, cancellationToken);

        var tables = new List<TableStatisticsHealth>(objectIds.Count);
        var denied = false;
        foreach (var objectId in objectIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var health = await TableHealthAsync(conn, database, objectId, level, cancellationToken);
                denied |= health.State == StatisticsHealthState.NotReadable;
                tables.Add(health);
            }
            // One table's error, such as a deadlock, costs its own answer. A connection gone costs them all.
            catch (WaitStatsException ex) when (conn.State == ConnectionState.Open)
            {
                tables.Add(new TableStatisticsHealth(objectId, StatisticsHealthState.NotReadable, null, null, null));
                if (!failures.Exists(f => f.What == SomeHealth))
                    failures.Add(new TableReadFailure(SomeHealth, ex.Failure.Explanation ?? ex.Message, ex.Failure.FixScript(_login)));
            }
        }

        // One failure however many tables: the GRANT is the same, so the page says it once.
        if (denied)
            failures.Add(new TableReadFailure(StatisticsRead,
                Explained(new PermissionNeeded("SELECT", PermissionScope.Database, await NamedAsync(conn, database, cancellationToken)), out var fix) + WhySelect, fix) { IsDenied = true });
        return new TableHealthBatch(tables, failures);
    }

    private async Task<TableStatisticsHealth> TableHealthAsync(IDbConnection conn, string? database, int objectId, int? level, CancellationToken cancellationToken)
    {
        try
        {
            var rows = (await In(conn, database, SqlScripts.Get("TableStatistics/TableHealth"), cancellationToken, objectId)).ToList();
            if (rows.Any(r => !(bool)r.Readable))
                return new TableStatisticsHealth(objectId, StatisticsHealthState.NotReadable, null, null, null);

            return StatisticsFindings.RateTable(objectId, rows.Select(r => (StatisticsProperties?)PropertiesOf(r)).ToList(), level, rows.Count > 0 ? (long?)rows[0].TableRows : null);
        }
        catch (WaitStatsException ex) when (ex.Failure.Kind == SqlFailureKind.LockTimeout)
        {
            return new TableStatisticsHealth(objectId, StatisticsHealthState.Locked, null, null, null);
        }
    }

    public async Task<TableStatisticsList> GetTableStatisticsAsync(string? database, int objectId, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var rows = (await In(conn, database, SqlScripts.Get("TableStatistics/Statistics"), cancellationToken, objectId))
            .Select(r => new StatisticsObject((int)r.StatsId, (string)r.Name, (bool)r.IsIndex, (bool)r.IsClustered, (bool)r.IsFiltered, (string?)r.LeadingColumn, (bool)r.IsColumnstore))
            .ToList();
        return new TableStatisticsList(rows, await IsLockedAsync(conn, database, objectId, cancellationToken));
    }

    public async Task<StatisticsDetails> GetStatisticsDetailsAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var header = await HeaderAsync(conn, database, objectId, statsId, cancellationToken);
        return header.ReadsBody ? await BodyAsync(conn, database, objectId, statsId, header.Details, cancellationToken) : header.Details;
    }

    public async Task<StatisticsHeader> GetStatisticsHeaderAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        return await HeaderAsync(conn, database, objectId, statsId, cancellationToken);
    }

    public async Task<StatisticsDetails> GetStatisticsBodyAsync(string? database, int objectId, int statsId, StatisticsDetails header,
                                                                CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        return await BodyAsync(conn, database, objectId, statsId, header, cancellationToken);
    }

    // The header: the statistics' properties, which wait on a schema change, and the compatibility level.
    private async Task<StatisticsHeader> HeaderAsync(IDbConnection conn, string? database, int objectId, int statsId, CancellationToken cancellationToken)
    {
        var failures = new List<TableReadFailure>();
        var level = await CompatibilityLevelAsync(conn, database, failures, cancellationToken);
        var (header, isLocked) = await StatisticsPartAsync(conn, database, objectId, statsId, SqlScripts.Get("TableStatistics/StatisticsProperties"),
                                                           StatisticsRead, failures, cancellationToken);

        // No row at all, and no error: the login may not read it. The rest would say the same.
        if (header.Count == 0 && !isLocked && !failures.Exists(f => f.What == StatisticsRead))
        {
            if (await NoSelectAsync(conn, database, objectId, statsId, cancellationToken) is { } denied)
                failures.Add(denied);
            return new StatisticsHeader(new StatisticsDetails(null, [], [], level, false, failures), ReadsBody: false);
        }

        StatisticsProperties? properties = header.Count > 0 ? PropertiesOf(header[0]) : null;
        // Locked: the rest would just wait too.
        return new StatisticsHeader(new StatisticsDetails(properties, [], [], level, isLocked, failures), ReadsBody: !isLocked);
    }

    // The histogram and density vector, after the header. Once one finds the table locked, the other would just wait too.
    private async Task<StatisticsDetails> BodyAsync(IDbConnection conn, string? database, int objectId, int statsId, StatisticsDetails header,
                                                    CancellationToken cancellationToken)
    {
        var failures = header.Failures.ToList();
        var (histogram, locked) = await StatisticsPartAsync(conn, database, objectId, statsId, SqlScripts.Get("TableStatistics/StatisticsHistogram"),
                                                            "the histogram", failures, cancellationToken);
        var (density, lockedToo) = locked
            ? ([], true)
            : await StatisticsPartAsync(conn, database, objectId, statsId, SqlScripts.Get("TableStatistics/StatisticsDensity"),
                                        "the density vector", failures, cancellationToken);

        return header with
        {
            Histogram = histogram.Select(r => new HistogramStep((int)(long)r.Number, (string?)r.RangeHiKey, Real(r.RangeRows), Real(r.EqRows), Real(r.DistinctRangeRows), Real(r.AvgRangeRows))).ToList(),
            Density   = density.Select(r => DensityOf(r)).OfType<DensityEntry>().ToList(),
            IsLocked  = header.IsLocked || lockedToo,
            Failures  = failures,
        };
    }

    // A part that can't be read costs only that part; a lock timeout says the table is locked.
    private async Task<(IReadOnlyList<dynamic> Rows, bool IsLocked)> StatisticsPartAsync(IDbConnection conn, string? database, int objectId, int statsId,
                                                                                       string sql, string what, List<TableReadFailure> failures,
                                                                                       CancellationToken cancellationToken)
    {
        try
        {
            return ((await In(conn, database, sql, cancellationToken, objectId, statsId)).ToList(), false);
        }
        catch (WaitStatsException ex) when (ex.Failure.Kind == SqlFailureKind.LockTimeout)
        {
            return ([], true);
        }
        catch (WaitStatsException ex)
        {
            failures.Add(await FailureAsync(conn, what, ex, SelectInDatabase, database, cancellationToken));
            return ([], false);
        }
    }

    public async Task<TableCacheState> GetTableCacheStateAsync(string? database, int? objectId, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var state = (await In(conn, database, SqlScripts.Get("TableStatistics/CacheState"), cancellationToken, objectId)).Single();
        var locked = (await In(conn, database, SqlScripts.Get("TableStatistics/LockedTables"), cancellationToken)).Select(r => (int)r.ObjectId).ToHashSet();
        DateTime? started = objectId is null
            ? null
            : (DateTime?)(await QFirst(conn, SqlScripts.Get("TableStatistics/ServerStart"), cancellationToken))?.ServerStartTime;
        return new TableCacheState((int)state.DatabaseId, (DateTime)state.CreatedAt, (int)state.UserTables, (DateTime?)state.TablesChangedAt, locked,
                                   (DateTime?)state.TableChangedAt, (int?)state.IndexCount, (int?)state.IndexesChecksum, started);
    }

    // Never built: the function's row has nothing in it.
    private static StatisticsProperties? PropertiesOf(dynamic row) =>
        row.LastUpdated is null && row.RowsInStats is null
            ? null
            : new StatisticsProperties((DateTime?)row.LastUpdated, (long?)row.RowsInStats ?? 0, (long?)row.RowsSampled ?? 0, (int?)row.Steps ?? 0, (long?)row.Modifications ?? 0);

    // The real columns' types can differ between versions.
    private static double Real(object? value) => value is null ? 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    // DBCC names its columns with spaces. A prefix of statistics never built has no density.
    private static DensityEntry? DensityOf(dynamic row)
    {
        var columns = (IDictionary<string, object?>)row;
        return columns["All density"] is { } density && columns["Columns"] is string names
            ? new DensityEntry(names, Real(density), Real(columns["Average Length"]))
            : null;
    }

    private async Task<int?> CompatibilityLevelAsync(IDbConnection conn, string? database, List<TableReadFailure> failures, CancellationToken cancellationToken)
    {
        var rows = await PartlyAsync(conn, database, SqlScripts.Get("TableStatistics/CompatibilityLevel"), null, "the compatibility level", DatabaseState, failures, cancellationToken);
        return rows is { Count: > 0 } ? (int)rows[0].CompatibilityLevel : null;
    }

    // Names the one table in the GRANT, so a DBA doesn't have to open up the whole database for it. Null if the statistics are gone.
    private async Task<TableReadFailure?> NoSelectAsync(IDbConnection conn, string? database, int objectId, int statsId, CancellationToken cancellationToken)
    {
        var owner = (await In(conn, database, SqlScripts.Get("TableStatistics/StatisticsOwner"), cancellationToken, objectId, statsId)).ToList();
        if (owner.Count == 0)
            return null;
        var permission = new PermissionNeeded("SELECT", PermissionScope.OnObject, await NamedAsync(conn, database, cancellationToken), (string)owner[0].SchemaName, (string)owner[0].TableName);
        return new TableReadFailure(StatisticsRead, Explained(permission, out var fix) + WhySelect, fix) { IsDenied = true };
    }

    // The list's names don't wait, so it asks. Without VIEW SERVER STATE, the read of the details still finds out.
    private async Task<bool> IsLockedAsync(IDbConnection conn, string? database, int objectId, CancellationToken cancellationToken)
    {
        try
        {
            return (await In(conn, database, SqlScripts.Get("TableStatistics/LockedTables"), cancellationToken)).Any(r => (int)r.ObjectId == objectId);
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            return false;
        }
    }

    private static PermissionNeeded SelectInDatabase(string? database, ServerCapabilities server) =>
        new("SELECT", PermissionScope.Database, database);

    // Runs one of the area's queries in the database chosen, or as it is in the connection's.
    private Task<IEnumerable<dynamic>> In(IDbConnection conn, string? database, string sql, CancellationToken cancellationToken, int? objectId = null, int? statsId = null) =>
        database is null
            ? Q(conn, sql, cancellationToken, new { ObjectId = objectId, StatsId = statsId })
            : Q(conn, SqlScripts.Get("TableStatistics/InDatabase"), cancellationToken, new { Database = database, Sql = sql, ObjectId = objectId, StatsId = statsId });

    // A read the page can do without: what it couldn't read goes in failures, and the rest goes on.
    private async Task<IReadOnlyList<dynamic>?> PartlyAsync(IDbConnection conn, string? database, string sql, int? objectId, string what,
                                                            Func<string?, ServerCapabilities, PermissionNeeded> needed,
                                                            List<TableReadFailure> failures, CancellationToken cancellationToken)
    {
        try
        {
            return (await In(conn, database, sql, cancellationToken, objectId)).ToList();
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission || ex.Failure.Kind == SqlFailureKind.LockTimeout)
        {
            failures.Add(await FailureAsync(conn, what, ex, needed, database, cancellationToken));
            return null;
        }
    }

    private async Task<DateTime?> ServerStartedAsync(IDbConnection conn, string? database, List<TableReadFailure> failures, CancellationToken cancellationToken)
    {
        try
        {
            return (DateTime?)(await QFirst(conn, SqlScripts.Get("TableStatistics/ServerStart"), cancellationToken))?.ServerStartTime;
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            failures.Add(await FailureAsync(conn, StartTime, ex, ServerState, database, cancellationToken));
            return null;
        }
    }

    private static PermissionNeeded DatabaseState(string? database, ServerCapabilities server) =>
        new("VIEW DATABASE STATE", PermissionScope.Database, database);

    private static PermissionNeeded DatabaseDefinition(string? database, ServerCapabilities server) =>
        new("VIEW DEFINITION", PermissionScope.Database, database);

    // What SqlVitals asks of the server: on Azure SQL Database, the database holds it.
    private static PermissionNeeded ServerState(string? database, ServerCapabilities server) =>
        server.IsAzureSqlDatabase ? DatabaseState(database, server) : new("VIEW SERVER STATE", PermissionScope.Server);

    // Error 297 doesn't name the permission, so what this read needs is named instead of guessed.
    private async Task<TableReadFailure> FailureAsync(IDbConnection conn, string what, WaitStatsException error,
                                                      Func<string?, ServerCapabilities, PermissionNeeded> needed,
                                                      string? database, CancellationToken cancellationToken)
    {
        var failure = error.Failure;
        if (failure.Kind == SqlFailureKind.MissingPermission && failure.Permission is null or { Inferred: true })
            failure = failure with { Permission = needed(await NamedAsync(conn, database, cancellationToken), await CapabilitiesAsync(cancellationToken)) };
        return new TableReadFailure(what, failure.Explanation ?? error.Message, failure.FixScript(_login)) { IsDenied = failure.IsPermission };
    }

    private string Explained(PermissionNeeded permission, out string? fix)
    {
        var failure = new SqlFailure(SqlFailureKind.MissingPermission, 0, permission, permission.Database);
        fix = failure.FixScript(_login);
        return failure.Explanation!;
    }

    private async Task<bool> SeesAllTablesAsync(IDbConnection conn, string? database, CancellationToken cancellationToken)
    {
        var row = (await In(conn, database, SqlScripts.Get("TableStatistics/SeesAllTables"), cancellationToken)).FirstOrDefault();
        return row is null || Convert.ToInt32(row.SeesAllTables) == 1;
    }

    // The database a GRANT goes in: the one chosen, or the connection's, which on Azure SQL Database is the only one.
    private async Task<string> NamedAsync(IDbConnection conn, string? database, CancellationToken cancellationToken) =>
        database ?? await ConnectedAsync(conn, cancellationToken);

    private async Task<string> ConnectedAsync(IDbConnection conn, CancellationToken cancellationToken) =>
        (string)(await QFirst(conn, "SELECT DB_NAME() AS Connected", cancellationToken))!.Connected;
}
