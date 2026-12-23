using System.Data;
using System.Globalization;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Reads what the configuration checks (#42) look at: three sp_configure options, the server's
/// processors and memory, TempDB's data files and each database's options. Read only. The
/// processors and memory need VIEW SERVER STATE; without it the rest is still checked. Then, each on
/// its own so one that fails leaves the others: the last clean CHECKDB and msdb's damaged pages
/// (#289), how the files grow (#294), log fragments (#295) and the database's constraints (#293).
/// </summary>
public class ConfigurationRepository(SqlTarget target, ServerCapabilitiesCache? capabilities = null) : BaseRepository(target, capabilities), IConfigurationCacheSource
{
    internal static readonly string ServerSql = SqlScripts.Get("Configuration/Server");

    // value_in_use is what the server runs with; value differs until RECONFIGURE.
    internal static readonly string OptionsSql = SqlScripts.Get("Configuration/Options");

    // Snapshots take their options from their source database.
    internal static readonly string DatabasesSql = SqlScripts.Get("Configuration/Databases");

    // Visible online schedulers are the processors SQL Server can use, after affinity and the
    // edition's limits. sys.dm_os_nodes has soft-NUMA's nodes; node 64 is the DAC's.
    internal static readonly string HardwareSql = SqlScripts.Get("Configuration/Hardware");

    // tempdb.sys.database_files has the files' current sizes (sys.master_files has the sizes
    // TempDB starts at). Every login can read it: guest is enabled in tempdb.
    internal static readonly string TempDbSql = SqlScripts.Get("Configuration/TempDb");

    // Azure SQL Database sets MAXDOP per database.
    internal static readonly string DatabaseMaxDopSql = SqlScripts.Get("Configuration/DatabaseMaxDop");

    // The later checks' reads. The damaged pages are the health check's query too (ServerChecksRepository).
    internal static readonly string CheckDbSql            = SqlScripts.Get("Configuration/CheckDb");
    internal static readonly string SuspectPagesSql       = SqlScripts.Get("ServerChecks/SuspectPages");
    internal static readonly string FileGrowthSql         = SqlScripts.Get("Configuration/FileGrowth");
    internal static readonly string LogFragmentsSql       = SqlScripts.Get("Configuration/LogFragments");
    internal static readonly string ConstraintCountsSql   = SqlScripts.Get("Configuration/ConstraintCounts");
    internal static readonly string ConstraintProblemsSql = SqlScripts.Get("Configuration/ConstraintProblems");

    /// <summary>The first build with LastGoodCheckDbTime and sys.dm_db_log_stats: SQL Server 2016 SP2.</summary>
    internal static readonly Version Sql2016Sp2 = new(13, 0, 5026);

    internal const string SuspectPagesPermission =
        "This login can't read the damaged pages msdb has recorded: create a user for it in msdb and GRANT SELECT on dbo.suspect_pages.";
    internal const string LogFragmentsPermission =
        "This login can't read the log's fragments: it needs VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on SQL Server 2022 and later).";
    internal const string LogNotOnline = "The database isn't online";
    private const string NeedsSql2016Sp2 = "It needs SQL Server 2016 Service Pack 2 or later: this server doesn't report it.";

    public async Task<ConfigCheckList> GetConfigurationChecksAsync(ConfigCheckLimits? limits = null, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();

        int edition = (await CapabilitiesAsync(cancellationToken)).EngineEdition;
        var server  = await QFirst(conn, ServerSql, cancellationToken);
        var version = (string?)server?.ProductVersion ?? string.Empty;
        var isAzure = edition == ServerConfiguration.AzureSqlDatabaseEdition;
        limits ??= ConfigCheckLimits.Default;

        var databases = (await Q(conn, DatabasesSql, cancellationToken)).Select(r => new DatabaseOptions(
            (string)r.Name,
            Convert.ToInt32(r.CompatibilityLevel),
            Convert.ToInt32(r.AutoShrink) == 1,
            (string)r.PageVerify,
            Convert.ToInt32(r.IsCurrent) == 1)).ToList();

        if (isAzure)
        {
            int? maxDop = null;
            var failed = false;
            try
            {
                var row = await QFirst(conn, DatabaseMaxDopSql, cancellationToken);
                maxDop = row is null ? null : Convert.ToInt32(row.Value);
            }
            catch (WaitStatsException ex)
            {
                // Checked as "couldn't be read"; not cached unless it was a permission (#261).
                failed = !ex.Failure.IsPermission;
            }
            var (itsConstraints, constraintsFailed) = await PartAsync(() => ReadConstraintsAsync(conn, cancellationToken), ConstraintsPermission, cancellationToken);
            return ConfigurationChecks.Run(new ServerConfiguration(edition, version, null, null, null, null, databases, null, maxDop)
                   {
                       Constraints = itsConstraints,
                       Limits      = limits,
                   })
                with { PartlyFailed = failed || constraintsFailed };
        }

        var options = (await Q(conn, OptionsSql, cancellationToken)).ToDictionary(
            r => (string)r.Name,
            r => new ConfigOption(Convert.ToInt64(r.Value), Convert.ToInt64(r.ValueInUse)),
            StringComparer.OrdinalIgnoreCase);

        var hardware = await ReadHardwareAsync(conn, cancellationToken: cancellationToken);
        var (tempDb, tempDbFailed) = await ReadTempDbAsync(conn, cancellationToken: cancellationToken);

        // Both are in SQL Server 2016 SP2 and later; Managed Instance reports 12.0 whatever it runs, and has them.
        var hasSp2 = HasSql2016Sp2(edition, version);
        var (integrity, integrityFailed) = hasSp2
            ? await PartAsync(async () => (IReadOnlyList<DatabaseIntegrity>)(await Q(conn, CheckDbSql, cancellationToken)).Select(r => new DatabaseIntegrity(
                  (string)r.Name, (DateTime?)r.LastGood, r.AgeDays is null ? 0 : Convert.ToInt32(r.AgeDays),
                  Convert.ToInt32(r.IsReadOnly) == 1, Convert.ToInt32(r.InAvailabilityGroup) == 1)).ToList(), null, cancellationToken)
            : (new ConfigRead<IReadOnlyList<DatabaseIntegrity>>(null, NeedsSql2016Sp2), false);
        var (logs, logsFailed) = hasSp2
            ? await PartAsync(() => ReadLogsAsync(conn, cancellationToken), LogFragmentsPermission, cancellationToken)
            : (new ConfigRead<IReadOnlyList<LogFragmentation>>(null, NeedsSql2016Sp2), false);
        var (pages, pagesFailed) = await PartAsync(async () => ToSuspectPages(await Q(conn, SuspectPagesSql, cancellationToken)),
                                                   SuspectPagesPermission, cancellationToken);
        var (growth, growthFailed) = await PartAsync(async () => (IReadOnlyList<DatabaseFileGrowth>)(await Q(conn, FileGrowthSql, cancellationToken)).Select(r => new DatabaseFileGrowth(
                  (string)r.DatabaseName, (string?)r.FileName, r.FileType is not null && Convert.ToInt32(r.FileType) == 1,
                  r.SizeMb is null ? 0 : Convert.ToInt64(r.SizeMb), r.IsPercentGrowth is not null && Convert.ToInt32(r.IsPercentGrowth) == 1,
                  r.Growth is null ? 0 : Convert.ToInt64(r.Growth), Convert.ToInt32(r.InAvailabilityGroup) == 1)).ToList(), null, cancellationToken);
        var (constraints, constraintsNotRead) = await PartAsync(() => ReadConstraintsAsync(conn, cancellationToken), ConstraintsPermission, cancellationToken);

        var config = new ServerConfiguration(
            edition,
            version,
            options.GetValueOrDefault("max degree of parallelism"),
            options.GetValueOrDefault("cost threshold for parallelism"),
            options.GetValueOrDefault("max server memory (MB)"),
            hardware,
            databases,
            tempDb)
        {
            UpdateLevel  = (string?)server?.UpdateLevel,
            Integrity    = integrity,
            SuspectPages = pages,
            FileGrowth   = growth,
            Logs         = logs,
            Constraints  = constraints,
            Limits       = limits,
        };
        return ConfigurationChecks.Run(config) with
        {
            PartlyFailed = tempDbFailed || integrityFailed || logsFailed || pagesFailed || growthFailed || constraintsNotRead
                           // One database's log that may read next time, as for a whole part.
                           || logs.Value?.Any(l => l.MayReadNextTime) == true,
        };
    }

    private const string ConstraintsPermission = "This login can't read the database's constraints: it needs VIEW DEFINITION in the database.";

    // One of the later checks' reads: what it returned, or why not. Failed says it may read next time
    // (anything but a permission), so the list isn't cached (#261). Cancelling still throws.
    private static async Task<(ConfigRead<T> Read, bool Failed)> PartAsync<T>(Func<Task<T>> read, string? permission, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return (new ConfigRead<T>(await read()), false);
        }
        catch (WaitStatsException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = ex.Failure.IsPermission && permission is not null ? permission
                    : ex.Failure.Kind == SqlFailureKind.LockTimeout ? "The read waited too long for a lock another session holds."
                    : $"It couldn't be read: {(ex.InnerException ?? ex).Message}";
            return (new ConfigRead<T>(null, why), !ex.Failure.IsPermission);
        }
    }

    /// <summary>The suspect_pages rows, for the page and the health check (#289).</summary>
    internal static IReadOnlyList<SuspectPage> ToSuspectPages(IEnumerable<dynamic> rows) => rows.Select(r => new SuspectPage(
        (string)r.DatabaseName, Convert.ToInt32(r.FileId), (string?)r.FileName, Convert.ToInt64(r.PageId),
        Convert.ToInt32(r.EventType), Convert.ToInt32(r.ErrorCount), (DateTime)r.LastSeen)).ToList();

    private async Task<IReadOnlyList<LogFragmentation>> ReadLogsAsync(IDbConnection conn, CancellationToken cancellationToken) =>
        (await Q(conn, LogFragmentsSql, cancellationToken)).Select(r =>
        {
            long? fragments = r.Fragments is null ? null : Convert.ToInt64(r.Fragments);
            int?  error     = r.ErrorNumber is null ? null : Convert.ToInt32(r.ErrorNumber);
            var   message   = (string?)r.ErrorMessage ?? string.Empty;
            return new LogFragmentation(
                (string)r.Name, fragments, r.SizeMb is null ? 0 : Convert.ToDouble(r.SizeMb), (string)r.RecoveryModel, (string?)r.LogFile,
                fragments is not null ? null
                    : (string?)r.NotOnline is { } state ? $"{LogNotOnline} ({state.ToLowerInvariant().Replace('_', ' ')})."
                    : error is not { } number ? "The server reported no figures for it."
                    : SqlFailure.Classify(number, message).IsPermission ? LogFragmentsPermission
                    : $"It couldn't be read: {message}",
                Convert.ToInt32(r.InAvailabilityGroup) == 1,
                // Coming online, or a GRANT, moves the validator on; any other failure may just pass.
                MayReadNextTime: fragments is null && r.NotOnline is null
                                 && !(error is { } denied && SqlFailure.Classify(denied, message).IsPermission),
                LogFileMb: r.LogFileMb is null ? 0 : Convert.ToInt64(r.LogFileMb),
                LogFiles:  r.LogFiles is null ? 1 : Convert.ToInt32(r.LogFiles));
        }).ToList();

    private async Task<ConstraintState> ReadConstraintsAsync(IDbConnection conn, CancellationToken cancellationToken)
    {
        var counts = (await Q(conn, ConstraintCountsSql, cancellationToken)).ToList();
        var states = new List<ConstraintCount>();
        foreach (var r in counts.Where(r => r.IsForeignKey is not null))
            states.Add(new ConstraintCount(Convert.ToInt32(r.IsForeignKey) == 1, Convert.ToInt32(r.IsDisabled) == 1, Convert.ToInt32(r.IsNotTrusted) == 1,
                                           Convert.ToInt32(r.IsNotForReplication) == 1, Convert.ToInt32(r.Constraints)));
        int Sum(Func<ConstraintCount, bool> of) => states.Where(of).Sum(s => s.Count);

        int disabled  = Sum(s => s.Disabled);
        int untrusted = Sum(s => !s.Disabled && s.Untrusted && !s.NotForReplication);
        IReadOnlyList<ConstraintProblem> problems = disabled + untrusted == 0
            ? []
            : ToConstraintProblems(await Q(conn, ConstraintProblemsSql, cancellationToken, new { maxConstraints = ConstraintState.MaxNamed }));

        return new ConstraintState(
            Sum(s => s.ForeignKey), Sum(s => !s.ForeignKey),
            Sum(s => s.ForeignKey && !s.Disabled && s.Untrusted && !s.NotForReplication),
            Sum(s => !s.ForeignKey && !s.Disabled && s.Untrusted && !s.NotForReplication),
            Sum(s => s.ForeignKey && s.Disabled),
            Sum(s => !s.ForeignKey && s.Disabled),
            Sum(s => !s.Disabled && s.Untrusted && s.NotForReplication),
            counts.Any(r => Convert.ToInt32(r.SeesAll) == 1),
            problems);
    }

    private sealed record ConstraintCount(bool ForeignKey, bool Disabled, bool Untrusted, bool NotForReplication, int Count);

    // A row per foreign key column, in key order, as one constraint.
    internal static IReadOnlyList<ConstraintProblem> ToConstraintProblems(IEnumerable<dynamic> rows) => rows
        .GroupBy(r => (int)r.Id)
        .Select(g =>
        {
            var first = g.First();
            return new ConstraintProblem(
                (string)first.Name, (string?)first.SchemaName ?? "", (string?)first.TableName ?? "", Convert.ToInt32(first.IsDisabled) == 1,
                Convert.ToInt32(first.IsForeignKey) == 1, (string?)first.ReferencedSchema, (string?)first.ReferencedTable,
                g.Where(r => r.ColumnName is not null).Select(r => ((string)r.ColumnName, (string?)r.ReferencedColumn ?? "")).ToList(),
                (string?)first.Definition);
        })
        .ToList();

    // What says cached config checks still hold (#261), as one row of cheap catalog reads. Azure SQL
    // Database has no sys.configurations or TempDB files of its own to read, and its MAXDOP is the database's.
    internal static readonly string CacheStateSql = SqlScripts.Get("Configuration/CacheState");

    internal static readonly string CacheStateAzureSql = SqlScripts.Get("Configuration/CacheStateAzure");

    // One more, needing a permission of its own, read only when the login has it.
    internal static readonly string CacheStateSuspectPagesSql = SqlScripts.Get("Configuration/CacheStateSuspectPages");

    /// <summary>
    /// What the checks also depend on that the server doesn't say: the limits set on the page, the
    /// list of builds and the day, which decides how old that list is and how near a support date.
    /// </summary>
    internal static string LocalState(ConfigCheckLimits limits, SqlServerBuilds builds, DateOnly today) => string.Create(
        CultureInfo.InvariantCulture, $"{limits.CheckDbMaxDays}|{limits.LogFragments}|{builds.AsOf:yyyy-MM-dd}|{today:yyyy-MM-dd}");

    public async Task<string> GetConfigurationValidatorAsync(ConfigCheckLimits? limits = null, CancellationToken cancellationToken = default)
    {
        var local = LocalState(limits ?? ConfigCheckLimits.Default, SqlServerBuilds.Known, DateOnly.FromDateTime(DateTime.Today));
        using var conn = CreateConnection();
        var capabilities = await CapabilitiesAsync(cancellationToken);
        var isAzure = capabilities.EngineEdition == ServerConfiguration.AzureSqlDatabaseEdition;
        var row = await QFirst(conn, isAzure ? CacheStateAzureSql : CacheStateSql, cancellationToken)
                  ?? throw new InvalidOperationException("The server didn't say what its configuration is.");
        var state = (IDictionary<string, object?>)row;
        if (IsSet(state, "SeesSuspectPages"))
        {
            var pages = await QFirst(conn, CacheStateSuspectPagesSql, cancellationToken)
                        ?? throw new InvalidOperationException("The server didn't say what its damaged pages are.");
            local += "|" + Join((IDictionary<string, object?>)pages, ["SuspectPages", "SuspectPagesState"]);
        }
        if (!ReadsHardware(state))
            return $"{Validator(state)}||{local}";

        // The processors and memory, as the checks read them: process affinity or hot-added memory
        // changes them without a restart. Read only when the login may, as the checks do.
        var hardware = await QFirst(conn, HardwareSql, cancellationToken)
                       ?? throw new InvalidOperationException("The server didn't say what its processors are.");
        // The logs' fragments themselves (#295), as cheap to read as anything that would stand for them: a log's size
        // is the same after the fix, which shrinks it and grows it back, and no counter moves for a file resized by hand.
        // Without sys.dm_db_log_stats the checks don't read them either.
        if (HasSql2016Sp2(capabilities.EngineEdition, (string?)row.ProductVersion))
            local += "|" + LogState((await Q(conn, LogFragmentsSql, cancellationToken)).Cast<IDictionary<string, object?>>());
        return $"{Validator(state, (IDictionary<string, object?>)hardware)}||{local}";
    }

    /// <summary>
    /// Whether the server has LastGoodCheckDbTime and sys.dm_db_log_stats: SQL Server 2016 SP2 and later, and
    /// Managed Instance, which reports 12.0 whatever it runs. A version that can't be told apart is tried.
    /// </summary>
    internal static bool HasSql2016Sp2(int edition, string? version) =>
        edition == ServerConfiguration.ManagedInstanceEdition || !Version.TryParse(version, out var build) || build >= Sql2016Sp2;

    /// <summary>Each database's log fragments, or why they couldn't be read, in one order whatever the server's.</summary>
    internal static string LogState(IEnumerable<IDictionary<string, object?>> rows) =>
        string.Join(';', rows.Select(r => $"{r["Name"]}={Format(r["Fragments"] ?? r["NotOnline"] ?? r["ErrorNumber"] ?? "?")}").Order(StringComparer.Ordinal));

    // The cache-state row's columns, in the order the validator joins them: both files answer all of them.
    internal static readonly string[] CacheStateColumns =
        ["Version", "StartedAt", "DatabaseName", "ServerState", "PerformanceState", "Options", "Databases", "DatabaseOptions",
         "TempDbFiles", "TempDbFileSizes", "ForeignKeys", "CheckConstraints", "SeesAllTables", "SeesSuspectPages", "LastChecks", "FileGrowth"];

    // Hardware.sql's columns, added when the login may read them.
    internal static readonly string[] HardwareColumns = ["LogicalProcessors", "NumaNodes", "ProcessorsPerNumaNode", "PhysicalMemoryMb"];

    /// <summary>Whether the login may read the processors and memory (VIEW SERVER STATE, or VIEW SERVER PERFORMANCE STATE from 2022).</summary>
    internal static bool ReadsHardware(IDictionary<string, object?> state) =>
        IsSet(state, "ServerState") || IsSet(state, "PerformanceState");

    private static bool IsSet(IDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) && value is not null and not DBNull && Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1;

    /// <summary>The cache-state row, and the hardware row when it was read, as one string; the cache keeps only its hash.</summary>
    internal static string Validator(IDictionary<string, object?> state, IDictionary<string, object?>? hardware = null)
    {
        var text = Join(state, CacheStateColumns);
        return hardware is null ? text : $"{text}||{Join(hardware, HardwareColumns)}";
    }

    private static string Join(IDictionary<string, object?> row, string[] columns) =>
        string.Join("|", columns.Select(c => row.TryGetValue(c, out var value) ? Format(value) : "?"));

    private static string Format(object? value) => value switch
    {
        null or DBNull       => "-",
        DateTime at          => at.ToString("O", CultureInfo.InvariantCulture),
        IFormattable number  => number.ToString(null, CultureInfo.InvariantCulture),
        _                    => value.ToString() ?? "-",
    };

    private async Task<ServerHardware?> ReadHardwareAsync(IDbConnection conn, CancellationToken cancellationToken)
    {
        try
        {
            var r = await QFirst(conn, HardwareSql, cancellationToken);
            if (r is null)
                return null;
            int processors = r.LogicalProcessors is null ? 0 : Convert.ToInt32(r.LogicalProcessors);
            if (processors == 0)
                return null;
            return new ServerHardware(
                processors,
                Convert.ToInt32(r.NumaNodes ?? 1),
                Convert.ToInt32(r.ProcessorsPerNumaNode ?? processors),
                Convert.ToInt64(r.PhysicalMemoryMb ?? 0L));
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            return null;
        }
    }

    // Not needed for the other checks, so a TempDB that can't be read leaves only its own two out.
    // Failed says it may read next time (anything but a permission), so the list isn't cached (#261).
    private async Task<(IReadOnlyList<TempDbDataFile>? Files, bool Failed)> ReadTempDbAsync(IDbConnection conn, CancellationToken cancellationToken)
    {
        try
        {
            return ((await Q(conn, TempDbSql, cancellationToken)).Select(r => new TempDbDataFile(
                (string)r.Name,
                (string?)r.PhysicalName ?? string.Empty,
                Convert.ToInt64(r.SizeMb),
                Convert.ToInt32(r.IsPercentGrowth) == 1,
                Convert.ToInt64(r.Growth))).ToList(), false);
        }
        catch (WaitStatsException ex)
        {
            return (null, !ex.Failure.IsPermission);
        }
    }
}
