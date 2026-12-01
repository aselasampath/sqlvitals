using System.Globalization;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// Query Store through the cache (#259). Once an interval has ended its figures are final, so Over
/// Time and a query's details keep the intervals that had ended, and read again only those that
/// started after the last one kept; the result is merged. A query text by its query_text_id and a
/// plan's XML by its plan_id never change either, and are kept with no maximum age.
/// </summary>
/// <remarks>
/// Before anything kept is used, one cheap query (<see cref="IQueryStoreRepository.GetQueryStoreCacheStateAsync"/>)
/// checks that it still holds: the database's create date (a restore), Query Store's interval
/// length and state, and that the newest kept interval is still there (QUERY_STORE CLEAR deletes
/// them all). A plan is checked against its own identity, so a plan Query Store no longer has is
/// forgotten; a query's intervals are checked against its plans too, so a plan removed is seen.
/// What changes often (the settings, top queries, variation, waits, forced plans and hints) is
/// always read live. A live read (<see cref="CacheScope.Live"/>: the page's Refresh, a query's
/// window opened after it) reads the whole period again, and replaces that part of what was kept.
/// Query Store's own cleanup, or a reset of a plan's stats, in an ended interval isn't seen until then.
/// </remarks>
/// <param name="inner">The connection's Query Store repository, which reads the server.</param>
/// <param name="connectionId">The saved connection's id: the entries' key, never its server's name.</param>
public sealed class CachingQueryStoreRepository(IQueryStoreRepository inner, ResultCache cache, Guid connectionId) : IQueryStoreRepository
{
    // ── Over Time ─────────────────────────────────────────────────────────

    public async Task<QueryStoreRows<QueryStoreSlot>> GetQueryStoreOverTimeAsync(QueryStorePeriod period, TimeSpan slotLength, DateTimeOffset origin,
                                                                               CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.QueryStoreIntervals);
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetQueryStoreOverTimeAsync(period, slotLength, origin, cancellationToken);

        return await cache.ReadMergedAsync<ClosedIntervals<QueryStoreIntervalTotals>, QueryStoreRows<QueryStoreSlot>>(key, async (entry, live, c) =>
        {
            if (await StateAsync(null, entry?.Value.NewestStartUtc, c) is not { IsReadable: true } state)
                return new(await inner.GetQueryStoreOverTimeAsync(period, slotLength, origin, c), CacheSource.Live);

            var read = await MergeAsync(entry, live, state, state.IntervalsValidator, period, inner.GetQueryStoreIntervalTotalsAsync,
                                        i => i.StartUtc, i => i.EndUtc, c);
            var slots = read.Value.Unavailable is { } why
                ? QueryStoreRows<QueryStoreSlot>.Missing(why)
                : new QueryStoreRows<QueryStoreSlot>(Slots(read.Value.Rows, slotLength, origin));
            return With(read, slots);
        }, cancellationToken);
    }

    /// <summary>
    /// The intervals' totals summed per slot, as OverTime.sql sums them: each interval in the slot its
    /// start falls in, counted from <paramref name="origin"/>; slots with nothing recorded left out.
    /// </summary>
    public static List<QueryStoreSlot> Slots(IEnumerable<QueryStoreIntervalTotals> intervals, TimeSpan slotLength, DateTimeOffset origin) =>
        intervals
            .GroupBy(i => QueryStoreTimeSlots.SlotIndex(origin, slotLength, i.StartUtc))
            .OrderBy(g => g.Key)
            .Select(g => new QueryStoreSlot(QueryStoreTimeSlots.SlotStartUtc(origin, slotLength, g.Key),
                                            g.Select(i => i.Totals).Aggregate((a, b) => a.Add(b))))
            .ToList();

    // ── One query's details ───────────────────────────────────────────────

    public async Task<QueryStoreQueryDetails> GetQueryStoreQueryDetailsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.QueryStoreQueryIntervals, Id(queryId));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetQueryStoreQueryDetailsAsync(queryId, period, cancellationToken);

        return await cache.ReadMergedAsync<ClosedIntervals<QueryStorePlanInterval>, QueryStoreQueryDetails>(key, async (entry, live, c) =>
        {
            if (await StateAsync(queryId, entry?.Value.NewestStartUtc, c) is not { IsReadable: true } state)
                return new(await inner.GetQueryStoreQueryDetailsAsync(queryId, period, c), CacheSource.Live);

            // Query Store no longer has the query: what was kept of it goes.
            var none = new QueryStoreQueryDetails(null, [], []);
            if (state.QueryTextId is not { } textId)
                return new(none, CacheSource.Live, Forget: entry is not null);

            // Its plans, read live, are part of the check: a plan removed (sp_query_store_remove_plan)
            // takes its rows with it, so what was kept no longer holds.
            var plans = await inner.GetQueryStoreQueryPlansAsync(queryId, c);
            var validator = string.Join(',', [state.QueryValidator(queryId), .. plans.Select(p => p.PlanId).Order()]);
            var read = await MergeAsync(entry, live, state, validator, period,
                                        async (p, cc) => new QueryStoreRows<QueryStorePlanInterval>(await inner.GetQueryStoreQueryIntervalsAsync(queryId, p, cc)),
                                        i => i.StartUtc, i => i.EndUtc, c);
            if (await TextAsync(state, textId, c) is not { } text)
                return new(none, CacheSource.Live, Forget: entry is not null);

            return With(read, new QueryStoreQueryDetails(new QueryStoreQueryInfo(queryId, state.ObjectId, state.ObjectName, text), read.Value.Rows, plans));
        }, cancellationToken);
    }

    // A query text by its id, checked against its statement_sql_handle, which the state read brought.
    private async Task<string?> TextAsync(QueryStoreCacheState state, long textId, CancellationToken cancellationToken)
    {
        var key = new CacheKey(connectionId, CacheKind.QueryStoreText, Id(textId));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetQueryStoreQueryTextAsync(textId, cancellationToken);

        var validator = state.TextValidator;
        return await cache.ReadAsync(key,
                                     async c => new Fresh<string?>(await inner.GetQueryStoreQueryTextAsync(textId, c), validator),
                                     _ => Task.FromResult<string?>(validator),
                                     cancellationToken);
    }

    // ── Plans ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A plan's XML: from the cache while the plan's identity (its query, hash and first compile)
    /// is what it was. A plan Query Store no longer has is forgotten, and answers null as the server does.
    /// </summary>
    public async Task<string?> GetQueryStorePlanAsync(long planId, CancellationToken cancellationToken = default)
    {
        var key = new CacheKey(connectionId, CacheKind.QueryStorePlan, Id(planId));
        if (!cache.Settings.Allows(key.Kind))
            return await inner.GetQueryStorePlanAsync(planId, cancellationToken);

        string? identity;
        try
        {
            identity = await inner.GetQueryStorePlanIdentityAsync(planId, cancellationToken);
        }
        catch (WaitStatsException ex) when (!cancellationToken.IsCancellationRequested && !ValidatorRead.IsConnectionFailure(ex.Failure.Number))
        {
            // Nothing to check against: read as without the cache.
            return await inner.GetQueryStorePlanAsync(planId, cancellationToken);
        }

        if (identity is null)
        {
            await Task.Run(() => cache.Forget(key), CancellationToken.None);
            return null;
        }
        return await cache.ReadAsync(key,
                                     async c => new Fresh<string?>(await inner.GetQueryStorePlanAsync(planId, c), identity),
                                     _ => Task.FromResult<string?>(identity),
                                     cancellationToken);
    }

    // ── Merging ───────────────────────────────────────────────────────────

    // The state, or null when it couldn't be read (a query error, not a server out of reach): then
    // nothing kept is used, and the result is read as without the cache.
    private async Task<QueryStoreCacheState?> StateAsync(long? queryId, DateTime? newestStartUtc, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.GetQueryStoreCacheStateAsync(queryId, newestStartUtc, cancellationToken);
        }
        catch (WaitStatsException ex) when (!cancellationToken.IsCancellationRequested && !ValidatorRead.IsConnectionFailure(ex.Failure.Number))
        {
            return null;
        }
        catch (InvalidOperationException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // A period's rows: those kept, when they still hold, and the rest read live. A live read
    // (Refresh) reads the whole period, and what it read replaces that part of what was kept.
    private static async Task<MergedRead<ClosedIntervals<T>, QueryStoreRows<T>>> MergeAsync<T>(
        CacheEntry<ClosedIntervals<T>>? entry, bool live, QueryStoreCacheState state, string validator, QueryStorePeriod period,
        Func<QueryStorePeriod, CancellationToken, Task<QueryStoreRows<T>>> read, Func<T, DateTime> start, Func<T, DateTime?> end,
        CancellationToken cancellationToken)
    {
        var holds = entry is not null && entry.IsValidFor(validator) && (entry.Value.NewestStartUtc is null || state.IntervalFound == true);
        var cached = holds ? entry!.Value : null;

        var (fromUtc, toUtc) = period.Resolve(state.ServerNowUtc);
        var plan = ClosedIntervalMerge.Plan(live ? null : cached, fromUtc, toUtc, toIsNow: !period.IsCustom);
        // Each span is read from exactly where it starts on the state's clock, never from the
        // server's own later now: what is kept starts there, and an interval between the two
        // would otherwise be kept as if nothing ran in it.
        var head = plan.Head is { } h ? await read(PeriodOf(h), cancellationToken) : null;
        var tail = plan.Tail is { } t ? await read(PeriodOf(t), cancellationToken) : null;
        if ((head?.Unavailable ?? tail?.Unavailable) is { } why)
            return new(QueryStoreRows<T>.Missing(why), CacheSource.Live);

        var merged = ClosedIntervalMerge.Merge(cached, plan, fromUtc, toUtc, head?.Rows ?? [], tail?.Rows ?? [], start, end,
                                               state.ServerNowUtc, TimeSpan.FromMinutes(Math.Max(1, state.IntervalLengthMinutes)));
        var source = merged.CachedThroughUtc is null ? CacheSource.Live
                   : head is null && tail is null    ? CacheSource.Verified
                   :                                   CacheSource.Partly;
        return new(new QueryStoreRows<T>(merged.Rows), source,
                   merged.Keep is { } keep ? new Fresh<ClosedIntervals<T>>(keep, validator) : null,
                   Forget: entry is not null && !holds && merged.Keep is null,
                   merged.CachedThroughUtc);
    }

    private static QueryStorePeriod PeriodOf(StartSpan span) =>
        span.ToUtc is { } to ? QueryStorePeriod.Custom(span.FromUtc, to) : QueryStorePeriod.Since(span.FromUtc);

    private static MergedRead<TPart, TOut> With<TPart, TIn, TOut>(MergedRead<TPart, TIn> read, TOut value) =>
        new(value, read.Source, read.Keep, read.Forget, read.CachedThroughUtc);

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    // ── Read live, always ─────────────────────────────────────────────────

    public Task<(QueryStoreHealth? Health, IEnumerable<QueryStoreTopQuery> TopQueries)> GetQueryStoreAsync(CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreAsync(cancellationToken);

    public Task<QueryStoreStatus> GetQueryStoreStatusAsync(CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreStatusAsync(cancellationToken);

    public Task<QueryStoreRows<QueryStoreQueryRow>> GetQueryStoreTopQueriesAsync(QueryStorePeriod period, QueryStoreMetric metric, QueryStoreStatistic statistic,
                                                                               int top, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreTopQueriesAsync(period, metric, statistic, top, cancellationToken);

    public Task<QueryStoreRows<QueryStoreVariationRow>> GetQueryStoreHighVariationAsync(QueryStorePeriod period, QueryStoreMetric metric, int minExecutions,
                                                                                      int top, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreHighVariationAsync(period, metric, minExecutions, top, cancellationToken);

    public Task<QueryStoreRows<QueryStoreWaitCategory>> GetQueryStoreWaitCategoriesAsync(QueryStorePeriod period, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreWaitCategoriesAsync(period, cancellationToken);

    public Task<QueryStoreRows<QueryStoreWaitQuery>> GetQueryStoreWaitQueriesAsync(QueryStorePeriod period, int category, int top,
                                                                                 CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreWaitQueriesAsync(period, category, top, cancellationToken);

    public Task<QueryStoreForcedPlans> GetQueryStoreForcedPlansAsync(QueryStorePeriod period, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreForcedPlansAsync(period, cancellationToken);

    public Task<QueryStoreCacheState> GetQueryStoreCacheStateAsync(long? queryId, DateTime? intervalStartUtc, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreCacheStateAsync(queryId, intervalStartUtc, cancellationToken);

    public Task<QueryStoreRows<QueryStoreIntervalTotals>> GetQueryStoreIntervalTotalsAsync(QueryStorePeriod period, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreIntervalTotalsAsync(period, cancellationToken);

    public Task<string?> GetQueryStoreQueryTextAsync(long queryTextId, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreQueryTextAsync(queryTextId, cancellationToken);

    public Task<IReadOnlyList<QueryStorePlanState>> GetQueryStoreQueryPlansAsync(long queryId, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreQueryPlansAsync(queryId, cancellationToken);

    public Task<IReadOnlyList<QueryStorePlanInterval>> GetQueryStoreQueryIntervalsAsync(long queryId, QueryStorePeriod period, CancellationToken cancellationToken = default) =>
        inner.GetQueryStoreQueryIntervalsAsync(queryId, period, cancellationToken);

    public Task<string?> GetQueryStorePlanIdentityAsync(long planId, CancellationToken cancellationToken = default) =>
        inner.GetQueryStorePlanIdentityAsync(planId, cancellationToken);
}
