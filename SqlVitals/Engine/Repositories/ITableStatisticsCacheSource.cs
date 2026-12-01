using SqlVitals.Engine.TableStatistics;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// What Table Statistics' cache (#260) reads besides the page's own reads: the cheap state that says
/// whether a cached result still holds, and a statistic's details in two parts, so its header
/// (<c>last_updated</c>, rows, the lock) is always read live and its histogram and density can come
/// from the cache. Only the repository that reads the server has these; the page doesn't use them.
/// </summary>
public interface ITableStatisticsCacheSource : ITableStatisticsRepository
{
    /// <summary>
    /// The database's state and the tables locked now; when <paramref name="objectId"/> is given,
    /// that table's state and when the server started too. A failure is thrown: then nothing cached is used.
    /// </summary>
    /// <param name="database">The database to read; null for the connection's.</param>
    Task<TableCacheState> GetTableCacheStateAsync(string? database, int? objectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The first part of <see cref="ITableStatisticsRepository.GetStatisticsDetailsAsync"/>: the
    /// header and compatibility level, or that the table is locked, or that the login may not read it.
    /// </summary>
    /// <param name="database">The database to read; null for the connection's.</param>
    Task<StatisticsHeader> GetStatisticsHeaderAsync(string? database, int objectId, int statsId, CancellationToken cancellationToken = default);

    /// <summary>The rest: <paramref name="header"/>'s details with the histogram and density vector read.</summary>
    /// <param name="database">The database to read; null for the connection's.</param>
    Task<StatisticsDetails> GetStatisticsBodyAsync(string? database, int objectId, int statsId, StatisticsDetails header,
                                                   CancellationToken cancellationToken = default);
}
