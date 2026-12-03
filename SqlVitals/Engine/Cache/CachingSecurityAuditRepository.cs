using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Security;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Security Audit through the cache (#261), kept by age alone: nothing cheap says that a login was
/// created, enabled or added to sysadmin, a database marked TRUSTWORTHY or a user orphaned, so the
/// page says how old the audit is (<c>Cached · 20 min ago</c>) and Refresh reads it again. It
/// is never shown as verified.
/// </summary>
/// <remarks>
/// An audit read while a database's users couldn't be read for a reason that may pass
/// (<see cref="SecurityFindingList.PartlyFailed"/>) is shown but not kept. A permission check
/// deletes the entry (<see cref="CacheKind.ReadAgainAfterPermissionCheck"/>), so a GRANT of VIEW
/// ANY DEFINITION is seen at once. The health score and Home don't read the audit.
/// </remarks>
/// <param name="inner">The connection's security audit repository, which reads the server.</param>
/// <param name="connectionId">The saved connection's id: the entry's key, never its server's name.</param>
public sealed class CachingSecurityAuditRepository(ISecurityAuditRepository inner, ResultCache cache, Guid connectionId)
    : ISecurityAuditRepository
{
    public async Task<SecurityFindingList> GetSecurityAuditAsync(CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.SecurityAudit);
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetSecurityAuditAsync(cancellationToken);

        return await cache.ReadAsync(key,
                                     readLive: async c =>
                                     {
                                         var audit = await inner.GetSecurityAuditAsync(c);
                                         return new Fresh<SecurityFindingList>(audit, null, Keep: !audit.PartlyFailed);
                                     },
                                     readValidator: null,
                                     cancellationToken);
    }
}
