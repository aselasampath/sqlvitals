using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Config Checks through the cache (#261). Before the kept checks are shown, one cheap query
/// (<see cref="IConfigurationCacheSource.GetConfigurationValidatorAsync"/>) checks them: the
/// server's version and start time (an upgrade, a restart, and with it the processors and
/// memory), and everything else the checks read that changes while the server runs (the three
/// options, each database's settings, TempDB's data files, the login's VIEW SERVER STATE, and the
/// processors and memory when it may read them: process affinity, hot-added memory). The later
/// checks add the last CHECKDBs and their age in days, damaged pages, files' growth, the logs' sizes
/// and how often they grew or shrank (a log's fragments change only then), the constraints, the
/// page's limits, and the day. When any of it changed, the checks are read again.
/// </summary>
/// <remarks>
/// Checks read while a part failed for a reason that may pass (<see cref="ConfigCheckList.PartlyFailed"/>)
/// are shown but not kept. A permission check deletes the entry
/// (<see cref="CacheKind.ReadAgainAfterPermissionCheck"/>). The health score and Home don't read
/// the checks, so nothing but the page uses the cached copy.
/// </remarks>
/// <param name="inner">The connection's configuration repository, which reads the server.</param>
/// <param name="connectionId">The saved connection's id: the entry's key, never its server's name.</param>
public sealed class CachingConfigurationRepository(IConfigurationCacheSource inner, ResultCache cache, Guid connectionId)
    : IConfigurationRepository
{
    public async Task<ConfigCheckList> GetConfigurationChecksAsync(ConfigCheckLimits? limits = null, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.ConfigChecks);
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetConfigurationChecksAsync(limits, cancellationToken);

        var validator = new ValidatorRead(async c => await inner.GetConfigurationValidatorAsync(limits, c));
        return await cache.ReadAsync(key,
                                     readLive: async c =>
                                     {
                                         // The validator first: a change that lands while the checks are read makes the
                                         // entry older than its validator says, so it is read again next time.
                                         var now    = await validator.ValidatorAsync(c);
                                         var checks = await inner.GetConfigurationChecksAsync(limits, c);
                                         return new Fresh<ConfigCheckList>(checks, now, Keep: now is not null && !checks.PartlyFailed);
                                     },
                                     readValidator: validator.ValidatorAsync,
                                     cancellationToken);
    }
}
