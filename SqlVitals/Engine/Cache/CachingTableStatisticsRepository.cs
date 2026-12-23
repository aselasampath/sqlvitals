using System.Globalization;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.TableStatistics;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Table Statistics through the cache (#260). The database list, each database's table list and
/// each table's index sizes and usage are kept for the catalog snapshots' maximum age; a statistic's
/// histogram and density vector are kept until the statistic is updated.
/// </summary>
/// <remarks>
/// <para>
/// Before anything kept is shown, one cheap read (<see cref="ITableStatisticsCacheSource.GetTableCacheStateAsync"/>,
/// catalog views that don't wait on a schema change) checks it: a table list against the database's
/// create date and its user tables, a table's indexes against the table, its indexes and the server's
/// start. The tables locked now are read with it, so a locked table shows as locked whatever was
/// kept, and a locked table's indexes are read live. A list read while a table was locked, or with a
/// part it couldn't read, is shown but not kept. Its rows, sizes and identity columns' last values (#291)
/// move on with the workload, which nothing checks, so they are as old as the chip says.
/// </para>
/// <para>
/// A statistic's header (<c>sys.dm_db_stats_properties</c>) is always read live: it is what the page
/// shows of it, it is the validator (<see cref="StatisticsHeader.Validator"/>: <c>last_updated</c>,
/// rows, rows sampled, steps), and it waits on a schema change, so a locked table says Locked rather
/// than show a histogram from before. Only when it is the same are the histogram and density taken
/// from the cache. Their keys are real values from the table: kept only when Settings allows
/// statistics values (<see cref="CacheSensitivity.StatisticsValues"/>), encrypted as every payload is.
/// </para>
/// <para>
/// The database and table lists are shown past their maximum age while the page reads them again in
/// the background (<see cref="CacheKind.RefreshedInBackground"/>). Statistics health and the list of
/// a table's statistics are always read live. Nothing kept holds a server's or database's name: a
/// database is in the key only as a hash.
/// </para>
/// </remarks>
/// <param name="inner">The connection's Table Statistics repository, which reads the server.</param>
/// <param name="connectionId">The saved connection's id: the entries' key, never its server's name.</param>
public sealed class CachingTableStatisticsRepository(ITableStatisticsCacheSource inner, ResultCache cache, Guid connectionId)
    : ITableStatisticsRepository
{
    public async Task<TableDatabases> GetTableDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.TableDatabases);
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetTableDatabasesAsync(cancellationToken);

        // By age alone: a database added or taken offline shows after it, or on Refresh.
        return await cache.ReadAsync(key, async c => new Fresh<TableDatabases>(await inner.GetTableDatabasesAsync(c), null),
                                     readValidator: null, cancellationToken);
    }

    public async Task<TableSizeList> GetTableSizesAsync(string? database, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.TableSizes, DatabaseScope(database));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetTableSizesAsync(database, cancellationToken);

        TableCacheState? state = null;
        var validator = new ValidatorRead(async c => (state = await inner.GetTableCacheStateAsync(database, null, c)).ListValidator);
        var live = false;
        var list = await cache.ReadAsync(key,
                                         readLive: async c =>
                                         {
                                             // The validator first: a change that lands while the list is read makes the entry older
                                             // than its validator says, so it is read again next time rather than kept past it.
                                             var now = await validator.ValidatorAsync(c);
                                             var read = await inner.GetTableSizesAsync(database, c);
                                             live = true;
                                             return new Fresh<TableSizeList>(read, now,
                                                                             Keep: now is not null && read.Failures.Count == 0
                                                                                   && !read.Tables.Any(t => t.IsLocked || t.Identity is { IsRead: false }));
                                         },
                                         readValidator: validator.ValidatorAsync,
                                         cancellationToken);
        // From the cache: a table locked now shows as locked, as a live read would show it.
        return !live && state is { } locks ? locks.WithLocks(list) : list;
    }

    public async Task<TableIndexList> GetTableIndexesAsync(string? database, int objectId, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.TableIndexes, ObjectScope(database, objectId));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetTableIndexesAsync(database, objectId, cancellationToken);

        // No validator while the table is locked: it is read live, and says it is locked.
        var validator = new ValidatorRead(async c => (await inner.GetTableCacheStateAsync(database, objectId, c)).IndexValidator(objectId));
        return await cache.ReadAsync(key,
                                     readLive: async c =>
                                     {
                                         var now = await validator.ValidatorAsync(c);
                                         var read = await inner.GetTableIndexesAsync(database, objectId, c);
                                         return new Fresh<TableIndexList>(read, now,
                                                                          Keep: now is not null && !read.IsLocked && read.Failures.Count == 0 && read.Indexes.Count > 0);
                                     },
                                     readValidator: validator.ValidatorAsync,
                                     cancellationToken);
    }

    public Task<TableHealthBatch> GetTableStatisticsHealthAsync(string? database, IReadOnlyList<int> objectIds, CancellationToken cancellationToken = default) =>
        inner.GetTableStatisticsHealthAsync(database, objectIds, cancellationToken);

    public Task<TableStatisticsList> GetTableStatisticsAsync(string? database, int objectId, CancellationToken cancellationToken = default) =>
        inner.GetTableStatisticsAsync(database, objectId, cancellationToken);

    public async Task<StatisticsDetails> GetStatisticsDetailsAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.StatisticsHistogram, StatisticsScope(database, objectId, statsId));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetStatisticsDetailsAsync(database, objectId, statsId, cancellationToken);

        return await cache.ReadMergedAsync<HistogramAndDensity, StatisticsDetails>(key, async (entry, live, c) =>
        {
            // Always live: what the page shows of the statistic, its validator, and the lock check.
            var header = await inner.GetStatisticsHeaderAsync(database, objectId, statsId, c);
            if (!header.ReadsBody)
                return new(header.Details, CacheSource.Live);

            var validator = header.Validator;
            if (!live && validator is not null && entry is { } kept && kept.IsValidFor(validator))
                return new(header.Details with { Histogram = kept.Value.Histogram, Density = kept.Value.Density }, CacheSource.Verified);

            var details = await inner.GetStatisticsBodyAsync(database, objectId, statsId, header.Details, c);
            var keep = validator is not null && !details.IsLocked && details.Failures.Count == 0;
            return new(details, CacheSource.Live,
                       Keep: keep ? new Fresh<HistogramAndDensity>(new([.. details.Histogram], [.. details.Density]), validator) : null,
                       Forget: !keep && entry is not null);
        }, cancellationToken);
    }

    /// <summary>A database in a key: its name's hash, so no name is written in <c>cache.db</c>; empty for the connection's own.</summary>
    internal static string DatabaseScope(string? database) => database is null ? "" : ResultCacheStore.Hash(database)!;

    internal static string ObjectScope(string? database, int objectId) =>
        string.Create(CultureInfo.InvariantCulture, $"{DatabaseScope(database)}|{objectId}");

    internal static string StatisticsScope(string? database, int objectId, int statsId) =>
        string.Create(CultureInfo.InvariantCulture, $"{DatabaseScope(database)}|{objectId}|{statsId}");

    /// <summary>The cached payload of a statistic: what its header's validator vouches for.</summary>
    internal sealed record HistogramAndDensity(List<HistogramStep> Histogram, List<DensityEntry> Density);
}
