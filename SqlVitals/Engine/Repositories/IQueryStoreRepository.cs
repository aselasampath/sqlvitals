using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// The server reads behind the Query Store page (#111): the connection's database only, on demand,
/// read only. Rows are grouped and ranked on the server, so only the top N come back. A tab whose
/// view or column this version lacks gets its rows empty with the reason, never an error.
/// </summary>
public interface IQueryStoreRepository : IQueryStorePlanReader
{
    /// <summary>Query Store's settings and the top 20 queries by CPU in the last 24 hours, for Export for AI.</summary>
    Task<(QueryStoreHealth? Health, IEnumerable<QueryStoreTopQuery> TopQueries)> GetQueryStoreAsync(CancellationToken cancellationToken = default);

    /// <summary>The database, Query Store's settings (null before SQL Server 2016) and what this version has.</summary>
    Task<QueryStoreStatus> GetQueryStoreStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>The top queries in the period by a metric and statistic, one row per query over all its plans.</summary>
    Task<QueryStoreRows<QueryStoreQueryRow>> GetQueryStoreTopQueriesAsync(
        QueryStorePeriod period, QueryStoreMetric metric, QueryStoreStatistic statistic, int top, CancellationToken cancellationToken = default);

    /// <summary>The database's totals per time slot (see <see cref="QueryStoreTimeSlots"/>); slots with nothing recorded are left out.</summary>
    Task<QueryStoreRows<QueryStoreSlot>> GetQueryStoreOverTimeAsync(QueryStorePeriod period, TimeSpan slotLength, DateTimeOffset origin, CancellationToken cancellationToken = default);

    /// <summary>The queries whose executions differ most in a metric, by combined std dev, with at least <paramref name="minExecutions"/>.</summary>
    Task<QueryStoreRows<QueryStoreVariationRow>> GetQueryStoreHighVariationAsync(
        QueryStorePeriod period, QueryStoreMetric metric, int minExecutions, int top, CancellationToken cancellationToken = default);

    /// <summary>Total wait time per wait category, largest first (SQL Server 2017+ and Azure SQL).</summary>
    Task<QueryStoreRows<QueryStoreWaitCategory>> GetQueryStoreWaitCategoriesAsync(QueryStorePeriod period, CancellationToken cancellationToken = default);

    /// <summary>The queries that waited longest in one wait category.</summary>
    Task<QueryStoreRows<QueryStoreWaitQuery>> GetQueryStoreWaitQueriesAsync(QueryStorePeriod period, int category, int top, CancellationToken cancellationToken = default);

    /// <summary>Every forced plan as it is now, with its executions in the period, and the Query Store hints where the version has them.</summary>
    Task<QueryStoreForcedPlans> GetQueryStoreForcedPlansAsync(QueryStorePeriod period, CancellationToken cancellationToken = default);

    /// <summary>One query's text, its plans, and each plan's executions per interval in the period.</summary>
    Task<QueryStoreQueryDetails> GetQueryStoreQueryDetailsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default);

    // ── The parts the cache reads on their own (#259) ──────────────────────

    /// <summary>
    /// What says a cached result still holds, in one cheap query: the database, Query Store's state,
    /// whether the interval starting at <paramref name="intervalStartUtc"/> is still there, the
    /// server's clock, and what identifies query <paramref name="queryId"/>.
    /// </summary>
    Task<QueryStoreCacheState> GetQueryStoreCacheStateAsync(long? queryId, DateTime? intervalStartUtc, CancellationToken cancellationToken = default);

    /// <summary>The database's totals per interval in the period, with when each interval ends; those with nothing recorded are left out.</summary>
    Task<QueryStoreRows<QueryStoreIntervalTotals>> GetQueryStoreIntervalTotalsAsync(QueryStorePeriod period, CancellationToken cancellationToken = default);

    /// <summary>A query text by its query_text_id; null when Query Store no longer has it.</summary>
    Task<string?> GetQueryStoreQueryTextAsync(long queryTextId, CancellationToken cancellationToken = default);

    /// <summary>One query's plans, and whether each is forced now.</summary>
    Task<IReadOnlyList<QueryStorePlanState>> GetQueryStoreQueryPlansAsync(long queryId, CancellationToken cancellationToken = default);

    /// <summary>One query's executions per interval and plan in the period, with when each interval ends.</summary>
    Task<IReadOnlyList<QueryStorePlanInterval>> GetQueryStoreQueryIntervalsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default);

    /// <summary>
    /// What identifies a plan (its database, query, hash and first compile), checked before a cached
    /// plan is shown; null when Query Store no longer has it.
    /// </summary>
    Task<string?> GetQueryStorePlanIdentityAsync(long planId, CancellationToken cancellationToken = default);
}
