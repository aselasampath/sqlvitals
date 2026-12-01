namespace SqlVitals.Engine.Repositories;

/// <summary>What kind of server the connection is on (#47).</summary>
public interface IServerRepository
{
    // ── Engine edition detection ──────────────────────────────────────
    /// <summary>The server's edition, version and the login's permissions, read once per connection (#167).</summary>
    Task<ServerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// What says the server was upgraded or restarted (#257): its version string and start time,
    /// in one cheap query. The cache checks its server info against it.
    /// </summary>
    Task<ServerIdentity> GetServerIdentityAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// What says the connection's database was replaced (#258): its id, name and create date, in
    /// one cheap query. The cache checks a fragmentation scan against it.
    /// </summary>
    Task<DatabaseIdentity> GetDatabaseIdentityAsync(CancellationToken cancellationToken = default);

    Task<bool> IsAzureSqlDatabaseAsync(CancellationToken cancellationToken = default);
    Task<bool> SupportsOnlineIndexRebuildAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Which of the permissions SqlVitals reads with the login holds (#177), for the first-run and
    /// Settings check. Always asks the server: a GRANT made since is seen.
    /// </summary>
    Task<Permissions.PermissionProbe> CheckPermissionsAsync(CancellationToken cancellationToken = default);
}
