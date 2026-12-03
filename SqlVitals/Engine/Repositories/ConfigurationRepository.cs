using System.Data;
using System.Globalization;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Errors;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Reads what the configuration checks (#42) look at: three sp_configure options, the server's
/// processors and memory, TempDB's data files and each database's options. Read only. The
/// processors and memory need VIEW SERVER STATE; without it the rest is still checked.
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

    public async Task<ConfigCheckList> GetConfigurationChecksAsync(CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();

        int edition = (await CapabilitiesAsync(cancellationToken)).EngineEdition;
        var server  = await QFirst(conn, ServerSql, cancellationToken);
        var version = (string?)server?.ProductVersion ?? string.Empty;
        var isAzure = edition == ServerConfiguration.AzureSqlDatabaseEdition;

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
            return ConfigurationChecks.Run(new ServerConfiguration(edition, version, null, null, null, null, databases, null, maxDop))
                with { PartlyFailed = failed };
        }

        var options = (await Q(conn, OptionsSql, cancellationToken)).ToDictionary(
            r => (string)r.Name,
            r => new ConfigOption(Convert.ToInt64(r.Value), Convert.ToInt64(r.ValueInUse)),
            StringComparer.OrdinalIgnoreCase);

        var hardware = await ReadHardwareAsync(conn, cancellationToken: cancellationToken);
        var (tempDb, tempDbFailed) = await ReadTempDbAsync(conn, cancellationToken: cancellationToken);
        var config = new ServerConfiguration(
            edition,
            version,
            options.GetValueOrDefault("max degree of parallelism"),
            options.GetValueOrDefault("cost threshold for parallelism"),
            options.GetValueOrDefault("max server memory (MB)"),
            hardware,
            databases,
            tempDb);
        return ConfigurationChecks.Run(config) with { PartlyFailed = tempDbFailed };
    }

    // What says cached config checks still hold (#261), as one row of cheap catalog reads. Azure SQL
    // Database has no sys.configurations or TempDB files of its own to read, and its MAXDOP is the database's.
    internal static readonly string CacheStateSql = SqlScripts.Get("Configuration/CacheState");

    internal static readonly string CacheStateAzureSql = SqlScripts.Get("Configuration/CacheStateAzure");

    public async Task<string> GetConfigurationValidatorAsync(CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var isAzure = (await CapabilitiesAsync(cancellationToken)).EngineEdition == ServerConfiguration.AzureSqlDatabaseEdition;
        var row = await QFirst(conn, isAzure ? CacheStateAzureSql : CacheStateSql, cancellationToken)
                  ?? throw new InvalidOperationException("The server didn't say what its configuration is.");
        var state = (IDictionary<string, object?>)row;
        if (!ReadsHardware(state))
            return Validator(state);

        // The processors and memory, as the checks read them: process affinity or hot-added memory
        // changes them without a restart. Read only when the login may, as the checks do.
        var hardware = await QFirst(conn, HardwareSql, cancellationToken)
                       ?? throw new InvalidOperationException("The server didn't say what its processors are.");
        return Validator(state, (IDictionary<string, object?>)hardware);
    }

    // The cache-state row's columns, in the order the validator joins them: both files answer all of them.
    internal static readonly string[] CacheStateColumns =
        ["Version", "StartedAt", "DatabaseName", "ServerState", "PerformanceState", "Options", "Databases", "DatabaseOptions",
         "TempDbFiles", "TempDbFileSizes"];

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
