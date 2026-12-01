namespace SqlVitals.Engine.Repositories;

/// <summary>
/// What wraps an area's repository as <see cref="WaitStatsRepository"/> makes it (#257): the
/// cache's decorators, so the view models and the SQL stay as they are. Each is given the area's
/// repository and the connection's shared capabilities, and returns what the facade hands calls to.
/// The later stories of #256 add their areas.
/// </summary>
public sealed record RepositoryDecorators(Func<IServerRepository, ServerCapabilitiesCache, IServerRepository>? Server = null);
