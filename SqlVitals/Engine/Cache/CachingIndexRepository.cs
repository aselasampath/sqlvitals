using System.Globalization;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Index Health and Stale Statistics through the cache (#258). Every result is checked first
/// against the connection's database (<see cref="DatabaseIdentity"/>): which one it is, its create
/// date (a restore), and the last index created or altered on a user table (a rebuild, a new index).
/// The fragmentation scan (<c>sys.dm_db_index_physical_stats</c>), the heaviest query in the app,
/// is kept per pair of criteria and checked against that alone: a restart doesn't change
/// fragmentation. Missing, unused and duplicate indexes and usage patterns are checked against the server's
/// version and start time too, since the index DMVs reset when it restarts; stale statistics also
/// against the newest statistics update, so an UPDATE STATISTICS is seen, and the database's
/// compatibility level and AUTO_UPDATE_STATISTICS, which they are judged by (#286).
/// </summary>
/// <remarks>
/// Each call checks its validator with one or two cheap queries, and reads the server only when it
/// changed, the kind's maximum age has passed, or the read is live (<see cref="CacheScope.Live"/>:
/// Refresh, F5, the source chip). What the validators can't see (fragmentation growing with writes,
/// an index reorganized, usage counts moving on) is left to the maximum age and Refresh, and the
/// page says how old what it shows is.
/// </remarks>
public sealed class CachingIndexRepository : IIndexRepository
{
    private readonly IIndexRepository _inner;
    private readonly IServerRepository _server;
    private readonly ResultCache _cache;
    private readonly Guid _connectionId;

    /// <param name="inner">The connection's index repository, which reads the server.</param>
    /// <param name="server">The connection's server repository, for the validators.</param>
    /// <param name="connectionId">The saved connection's id: the entries' key, never its server's name.</param>
    public CachingIndexRepository(IIndexRepository inner, IServerRepository server, ResultCache cache, Guid connectionId)
    {
        _inner        = inner;
        _server       = server;
        _cache        = cache;
        _connectionId = connectionId;
    }

    public async Task<(IEnumerable<MissingIndex> Missing, IEnumerable<UnusedIndex> Unused)> GetIndexHealthAsync(CancellationToken cancellationToken = default)
    {
        var health = await ReadAsync(new CacheKey(_connectionId, CacheKind.IndexHealth), ServerAndDatabase(d => d.Validator),
                                     async c =>
                                     {
                                         var (missing, unused) = await _inner.GetIndexHealthAsync(c);
                                         return new IndexHealthResult(missing.ToList(), unused.ToList());
                                     },
                                     cancellationToken,
                                     // Suggestions not compared with the existing indexes (#285: a lock, say) are read again next time.
                                     keep: h => h.Missing.All(m => m.Match != MissingIndexMatch.NotCompared));
        return (health.Missing, health.Unused);
    }

    public async Task<IEnumerable<DuplicateIndex>> GetDuplicateIndexesAsync(CancellationToken cancellationToken = default) =>
        await ReadListAsync(new CacheKey(_connectionId, CacheKind.IndexDuplicates), ServerAndDatabase(d => d.Validator),
                            _inner.GetDuplicateIndexesAsync, cancellationToken);

    public async Task<IEnumerable<IndexUsagePattern>> GetIndexUsagePatternsAsync(CancellationToken cancellationToken = default) =>
        await ReadListAsync(new CacheKey(_connectionId, CacheKind.IndexUsage), ServerAndDatabase(d => d.Validator),
                            _inner.GetIndexUsagePatternsAsync, cancellationToken);

    public async Task<IEnumerable<IndexFragmentation>> GetIndexFragmentationAsync(double minFragmentationPercent = 10, long minPageCount = 1000,
                                                                                 CancellationToken cancellationToken = default) =>
        await ReadListAsync(new CacheKey(_connectionId, CacheKind.IndexFragmentation, FragmentationScope(minFragmentationPercent, minPageCount)),
                            new ValidatorRead(async c => (await _server.GetDatabaseIdentityAsync(c)).Validator),
                            c => _inner.GetIndexFragmentationAsync(minFragmentationPercent, minPageCount, c), cancellationToken);

    public async Task<IEnumerable<StaleStatistic>> GetStaleStatisticsAsync(CancellationToken cancellationToken = default) =>
        await ReadListAsync(new CacheKey(_connectionId, CacheKind.StaleStatistics), ServerAndDatabase(d => d.StatisticsValidator),
                            _inner.GetStaleStatisticsAsync, cancellationToken);

    /// <summary>
    /// The fragmentation entry's scope: its criteria, so other criteria are another entry. The
    /// database isn't in it (it is in the validator, hashed), so no name is written in the clear.
    /// </summary>
    internal static string FragmentationScope(double minFragmentationPercent, long minPageCount) =>
        string.Create(CultureInfo.InvariantCulture, $"{minFragmentationPercent:R}|{minPageCount}");

    // The server's version and start time (a restart resets the index DMVs), then the database's part.
    private ValidatorRead ServerAndDatabase(Func<DatabaseIdentity, string> database) =>
        new(async c => $"{(await _server.GetServerIdentityAsync(c)).Validator}||{database(await _server.GetDatabaseIdentityAsync(c))}");

    private async Task<List<T>> ReadListAsync<T>(CacheKey key, ValidatorRead validator,
                                                 Func<CancellationToken, Task<IEnumerable<T>>> read, CancellationToken cancellationToken) =>
        await ReadAsync(key, validator, async c => (await read(c)).ToList(), cancellationToken);

    // With the cache off for the kind, the server is read as without it, and no validator is asked.
    private async Task<T> ReadAsync<T>(CacheKey key, ValidatorRead validator, Func<CancellationToken, Task<T>> read,
                                       CancellationToken cancellationToken, Func<T, bool>? keep = null)
    {
        if (!_cache.Settings.Allows(key.Kind))
            return await read(cancellationToken);

        // The validator first: a change that lands while the result is read makes the entry older
        // than its validator says, so it is read again next time rather than kept past it.
        return await _cache.ReadAsync(key,
                                      readLive: async c =>
                                      {
                                          var now = await validator.ValidatorAsync(c);
                                          var value = await read(c);
                                          return new Fresh<T>(value, now, keep?.Invoke(value) ?? true);
                                      },
                                      readValidator: validator.ValidatorAsync,
                                      cancellationToken);
    }

    /// <summary>The cached payload of <see cref="GetIndexHealthAsync"/>: both lists, read together.</summary>
    internal sealed record IndexHealthResult(List<MissingIndex> Missing, List<UnusedIndex> Unused);
}
