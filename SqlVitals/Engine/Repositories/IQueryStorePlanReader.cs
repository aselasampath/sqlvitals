namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Reads a Query Store plan's XML by its id: Query Store's and Query Regressions' View Plan (#259).
/// Both interfaces have it, so the cache's Query Store decorator serves both.
/// </summary>
public interface IQueryStorePlanReader
{
    /// <summary>A plan's showplan XML from Query Store; null when it has been removed.</summary>
    Task<string?> GetQueryStorePlanAsync(long planId, CancellationToken cancellationToken = default);
}
