using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Server info through the cache (#257): the edition, version, Azure flag and the login's
/// permissions are kept between sessions, checked against the server's version string and start
/// time (<see cref="ServerIdentity"/>) before they are used, and read again when either changed.
/// What it serves is handed to the connection's other repositories through their shared
/// <see cref="ServerCapabilitiesCache"/>, so they don't ask the server either.
/// </summary>
/// <remarks>
/// A permission failure anywhere on the connection forgets the shared capabilities, and with them
/// the cached copy; so does a permission check (#177), since a GRANT may have been made. The
/// permission check itself is never cached. Nothing chooses a query by the kept permissions yet
/// (<see cref="ServerCapabilities.Has"/> has no caller); whatever does should know a GRANT is seen
/// after a permission check, a restart or upgrade of the server, or the kind's maximum age.
/// </remarks>
public sealed class CachingServerRepository : IServerRepository
{
    private readonly IServerRepository _inner;
    private readonly ResultCache _cache;
    private readonly ServerCapabilitiesCache _shared;
    private readonly CacheKey _key;

    /// <param name="inner">The connection's server repository, which reads the server.</param>
    /// <param name="connectionId">The saved connection's id: the entry's key, never its server's name.</param>
    /// <param name="shared">The connection's repositories' capabilities, which <paramref name="inner"/> fills too.</param>
    public CachingServerRepository(IServerRepository inner, ResultCache cache, Guid connectionId, ServerCapabilitiesCache shared)
    {
        _inner  = inner;
        _cache  = cache;
        _shared = shared;
        _key    = new CacheKey(connectionId, CacheKind.ServerInfo);
        // Deleted before Forget returns: a read straight after it (a page after Check permissions)
        // must not find the old copy.
        shared.Forgotten += () => _cache.Forget(_key);
    }

    public async Task<ServerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        // Read once per connection, as before: the cache only spares the first read.
        if (_shared.Known is { } known)
            return known;
        if (!_cache.Settings.Allows(_key.Kind))
            return await _inner.GetCapabilitiesAsync(cancellationToken);

        // The identity is read at most once per call, whether to check the entry or to keep with a new one.
        var identity = new ValidatorRead(async c => (await _inner.GetServerIdentityAsync(c)).Validator);
        var info = await _cache.ReadAsync(_key,
                                          readLive: async c =>
                                          {
                                              var validator    = await identity.ValidatorAsync(c);
                                              var capabilities = await _inner.GetCapabilitiesAsync(c);
                                              // Permissions that couldn't be listed (a passing failure, perhaps) are
                                              // kept without a validator, so the next session reads them again.
                                              return new Fresh<ServerInfo>(ServerInfo.From(capabilities),
                                                                           capabilities.PermissionsKnown ? validator : null);
                                          },
                                          readValidator: identity.ValidatorAsync,
                                          cancellationToken);
        var read = info.ToCapabilities();
        _shared.Seed(read);
        return _shared.Known ?? read;
    }

    public Task<ServerIdentity> GetServerIdentityAsync(CancellationToken cancellationToken = default) =>
        _inner.GetServerIdentityAsync(cancellationToken);

    public Task<DatabaseIdentity> GetDatabaseIdentityAsync(CancellationToken cancellationToken = default) =>
        _inner.GetDatabaseIdentityAsync(cancellationToken);

    public async Task<bool> IsAzureSqlDatabaseAsync(CancellationToken cancellationToken = default) =>
        (await GetCapabilitiesAsync(cancellationToken)).IsAzureSqlDatabase;

    public async Task<bool> SupportsOnlineIndexRebuildAsync(CancellationToken cancellationToken = default) =>
        (await GetCapabilitiesAsync(cancellationToken)).SupportsOnlineIndexRebuild;

    public async Task<PermissionProbe> CheckPermissionsAsync(CancellationToken cancellationToken = default)
    {
        var probe = await _inner.CheckPermissionsAsync(cancellationToken);
        // The login's permissions were just read again: the kept ones may be out of date, and so
        // may results that said what the login couldn't read (#261). Deleted before it returns, so
        // a page read straight after it reads the server.
        _shared.Forget();
        await Task.Run(() =>
        {
            foreach (var kind in CacheKind.All.Where(k => k.ReadAgainAfterPermissionCheck))
                _cache.Store.DeleteKind(kind.Name, _key.ConnectionId);
        }, CancellationToken.None);
        return probe;
    }

    /// <summary>The cached payload: <see cref="ServerCapabilities"/> as plain fields.</summary>
    internal sealed record ServerInfo(int EngineEdition, int MajorVersion, List<string> Permissions, bool PermissionsKnown)
    {
        public static ServerInfo From(ServerCapabilities c) =>
            new(c.EngineEdition, c.MajorVersion, c.Permissions.Order(StringComparer.OrdinalIgnoreCase).ToList(), c.PermissionsKnown);

        public ServerCapabilities ToCapabilities() =>
            new(EngineEdition, MajorVersion, Permissions.ToHashSet(StringComparer.OrdinalIgnoreCase), PermissionsKnown);
    }
}
