namespace SqlVitals.Engine.Repositories;

/// <summary>
/// What wraps an area's repository as <see cref="WaitStatsRepository"/> makes it (#257): the
/// cache's decorators, so the view models and the SQL stay as they are. Each is given the area's
/// repository and the connection's shared capabilities, and returns what the facade hands calls to.
/// The later stories of #256 add their areas.
/// </summary>
/// <param name="Server">Wraps the server repository (#257).</param>
/// <param name="Index">
/// Wraps the index repository (#258); given a server repository for its validators, which are
/// never cached.
/// </param>
/// <param name="QueryStore">
/// Wraps the Query Store repository (#259), which reads its own validators. Query Store's plans
/// are read through it, Query Regressions' too.
/// </param>
/// <param name="TableStatistics">Wraps the Table Statistics repository (#260), which reads its own validators.</param>
/// <param name="Configuration">Wraps the configuration repository (#261), which reads its own validator.</param>
/// <param name="SecurityAudit">Wraps the security audit repository (#261), kept by age alone.</param>
public sealed record RepositoryDecorators(
    Func<IServerRepository, ServerCapabilitiesCache, IServerRepository>? Server = null,
    Func<IIndexRepository, IServerRepository, IIndexRepository>? Index = null,
    Func<IQueryStoreRepository, IQueryStoreRepository>? QueryStore = null,
    Func<ITableStatisticsCacheSource, ITableStatisticsRepository>? TableStatistics = null,
    Func<IConfigurationCacheSource, IConfigurationRepository>? Configuration = null,
    Func<ISecurityAuditRepository, ISecurityAuditRepository>? SecurityAudit = null);
