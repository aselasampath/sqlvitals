namespace SqlVitals.Engine.Cache;

/// <summary>
/// What the cache keeps of a Query Store read by period (#259): every interval that started in
/// [<see cref="FromUtc"/>, <see cref="ToUtc"/>) had ended when it was read, so its figures are final,
/// and <see cref="Rows"/> are its rows (none for an interval with nothing recorded).
/// </summary>
/// <param name="NewestStartUtc">
/// The newest kept interval's start: checked to be still on the server before the rest is used,
/// since QUERY_STORE CLEAR deletes every interval, and an ended one never comes back. Null when none is kept.
/// </param>
public sealed record ClosedIntervals<T>(DateTime FromUtc, DateTime ToUtc, DateTime? NewestStartUtc, List<T> Rows);

/// <summary>A span of interval starts, [<see cref="FromUtc"/>, <see cref="ToUtc"/>); a null end is the server's now when it is read.</summary>
public readonly record struct StartSpan(DateTime FromUtc, DateTime? ToUtc);

/// <summary>What a read by period needs beside what is cached: the spans to read live.</summary>
/// <param name="Head">Before the cached span: a longer period than it covers.</param>
/// <param name="Tail">After it: what started since; or the whole period when nothing cached is used.</param>
/// <param name="UsesCache">Whether the cached span is used: false when there is none, or it doesn't meet the period.</param>
public sealed record IntervalPlan(StartSpan? Head, StartSpan? Tail, bool UsesCache);

/// <summary>A read merged: its rows, what to keep, and up to when the rows came from the cache.</summary>
/// <param name="Keep">What to keep in place of what was cached; null to leave that as it is.</param>
/// <param name="CachedThroughUtc">The rows that started before this came from the cache; null when none did.</param>
public sealed record IntervalMerge<T>(List<T> Rows, ClosedIntervals<T>? Keep, DateTime? CachedThroughUtc);

/// <summary>
/// Reading Query Store by period through the cache (#259), pure: which spans to read live, and how
/// they merge with the cached one. Each interval counts in the period its start falls in, as the
/// page's SQL counts it, so spans of starts never count an interval twice.
/// </summary>
public static class ClosedIntervalMerge
{
    /// <summary>How far back intervals are kept: the longest period the page offers, and a day.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(31);

    /// <summary>
    /// The live reads a period [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) needs beside
    /// <paramref name="cached"/> (null: nothing usable). A period that doesn't meet the cached span
    /// is read whole.
    /// </summary>
    /// <param name="toIsNow">The period ends at the server's now (a preset), so its end is read as that.</param>
    public static IntervalPlan Plan<T>(ClosedIntervals<T>? cached, DateTime fromUtc, DateTime toUtc, bool toIsNow)
    {
        var end = toIsNow ? (DateTime?)null : toUtc;
        if (cached is null || cached.ToUtc <= cached.FromUtc || fromUtc > cached.ToUtc || toUtc < cached.FromUtc)
            return new IntervalPlan(null, new StartSpan(fromUtc, end), UsesCache: false);
        return new IntervalPlan(
            fromUtc < cached.FromUtc ? new StartSpan(fromUtc, cached.FromUtc) : null,
            toUtc > cached.ToUtc ? new StartSpan(cached.ToUtc, end) : null,
            UsesCache: true);
    }

    /// <summary>
    /// The period's rows: the cached ones within it and those read live; and what to keep from now
    /// on. An interval is final when it had ended by <paramref name="serverNowUtc"/>; since one with
    /// nothing recorded yet isn't read at all, everything that started within one interval length of
    /// it is read again next time.
    /// </summary>
    /// <param name="cached">
    /// The cached span, when it still holds; null otherwise. A live read (Refresh), planned without
    /// it, is merged into it: what it read again replaces what was kept of the same span.
    /// </param>
    /// <param name="serverNowUtc">The server's clock before the live reads.</param>
    public static IntervalMerge<T> Merge<T>(ClosedIntervals<T>? cached, IntervalPlan plan, DateTime fromUtc, DateTime toUtc,
                                            IReadOnlyList<T> headRows, IReadOnlyList<T> tailRows,
                                            Func<T, DateTime> start, Func<T, DateTime?> end,
                                            DateTime serverNowUtc, TimeSpan intervalLength)
    {
        // Everything that started before `final` had ended: the interval open now, and any that
        // hadn't ended, start at or after it.
        var final = serverNowUtc - intervalLength;
        foreach (var row in headRows.Concat(tailRows))
            if (end(row) is not { } ended || ended > serverNowUtc)
                final = Min(final, start(row));

        var keepFrom = serverNowUtc - KeptFor;
        if (!plan.UsesCache || cached is null)
        {
            var whole = tailRows.OrderBy(start).ToList();
            var keep = Kept(whole, Max(fromUtc, keepFrom), Min(toUtc, final), start);
            if (cached is not null && keep is not null)
            {
                if (keep.FromUtc <= cached.ToUtc && keep.ToUtc >= cached.FromUtc)
                {
                    // Read again over the cached span (Refresh): what it read replaces that part.
                    var rows2 = cached.Rows.Where(r => start(r) < keep.FromUtc || start(r) >= keep.ToUtc).Concat(keep.Rows).OrderBy(start).ToList();
                    keep = Kept(rows2, Max(Min(cached.FromUtc, keep.FromUtc), keepFrom), Max(cached.ToUtc, keep.ToUtc), start);
                }
                // A period apart from the cached span replaces it only when it covers as long:
                // opening the last hour after a day away keeps the 30 days read before, not the hour.
                else if (keep.ToUtc - keep.FromUtc < cached.ToUtc - Max(cached.FromUtc, keepFrom))
                    keep = null;
            }
            return new IntervalMerge<T>(whole, keep, null);
        }

        var lo = Max(fromUtc, cached.FromUtc);
        var hi = Min(toUtc, cached.ToUtc);
        var fromCache = cached.Rows.Where(r => start(r) >= lo && start(r) < hi);
        // Stable: the rows of one interval all come from one part, in the order it read them.
        var rows = headRows.Concat(fromCache).Concat(tailRows).OrderBy(start).ToList();
        var through = hi > lo ? hi : (DateTime?)null;

        // Nothing read live leaves the entry as it is; so does a server clock that went back.
        if (plan.Head is null && plan.Tail is null || final < cached.ToUtc)
            return new IntervalMerge<T>(rows, null, through);

        var keptTo = plan.Tail is { } tail ? Max(cached.ToUtc, Min(tail.ToUtc ?? serverNowUtc, final)) : cached.ToUtc;
        var all = cached.Rows.Concat(headRows).Concat(tailRows.Where(r => start(r) < keptTo)).OrderBy(start).ToList();
        return new IntervalMerge<T>(rows, Kept(all, Max(Min(cached.FromUtc, fromUtc), keepFrom), keptTo, start), through);
    }

    // The rows that started in [from, to); null when the span is empty.
    private static ClosedIntervals<T>? Kept<T>(List<T> rows, DateTime fromUtc, DateTime toUtc, Func<T, DateTime> start)
    {
        if (toUtc <= fromUtc)
            return null;
        var kept = rows.Where(r => start(r) >= fromUtc && start(r) < toUtc).ToList();
        return new ClosedIntervals<T>(fromUtc, toUtc, kept.Count == 0 ? null : kept.Max(start), kept);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
