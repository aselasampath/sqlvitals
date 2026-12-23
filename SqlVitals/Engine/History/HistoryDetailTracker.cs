using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.History;

/// <summary>
/// Turns successive cumulative <see cref="HistoryDetailSnapshot"/>s from one server into the
/// changes over each interval. Not thread-safe: one tracker per connection, one caller at a time.
///
/// Waits and file I/O are small, complete lists, so each snapshot is diffed against the one
/// before it. Queries are not: after the first (baseline) read only the hashes that ran in the
/// interval are fetched, so their previous totals come from a baseline kept across snapshots.
/// </summary>
public sealed class HistoryDetailTracker
{
    /// <summary>
    /// Hashes kept in the query baseline before the least recently seen half is dropped. A query dropped
    /// loses its next interval, so it holds many of the largest reads (#287); only a server running
    /// thousands of different queries an interval gets near it.
    /// </summary>
    public const int MaxBaselineQueries = 200_000;

    private readonly Dictionary<string, (QueryTotals Totals, DateTime SeenServerTime)> _queryBaseline = new();
    private HistoryDetailSnapshot? _previous;

    /// <summary>
    /// What to pass as <c>queriesExecutedSince</c> on the next read: null until a baseline has been
    /// taken, then the server time of the last snapshot.
    /// </summary>
    public DateTime? QueriesExecutedSince => _previous?.ServerTime;

    /// <summary>
    /// Records <paramref name="current"/> and returns the change since the previous snapshot, or
    /// null when there is nothing to compare with: the first snapshot, or the first after the
    /// server restarted (its counters start again from zero) or its clock went backwards.
    /// </summary>
    /// <param name="topQueries">How many queries to keep for each of CPU, duration and logical reads (#287).</param>
    public HistoryDetail? Add(HistoryDetailSnapshot current, int topQueries)
    {
        var previous = _previous;
        _previous = current;

        if (previous is null
            || current.ServerStartTime != previous.ServerStartTime
            || current.ServerTime <= previous.ServerTime)
        {
            _queryBaseline.Clear();
            RememberQueries(current);
            return null;
        }

        var waits = DiffWaits(previous.Waits, current.Waits);
        var files = DiffFiles(previous.Files, current.Files);
        var top   = TopQueries(DiffQueries(previous.ServerTime, current.Queries).ToList(), topQueries);

        RememberQueries(current);

        var seconds  = (current.ServerTime - previous.ServerTime).TotalSeconds;
        var counters = DiffCounters(previous.Counters ?? [], current.Counters ?? [], seconds);

        return new HistoryDetail(current.ServerTime, seconds, waits, files, top, current.Memory, counters);
    }

    // The interval's top queries by CPU, by duration and by logical reads (#287), each once, highest CPU
    // first: one that waits for a lock or for disk uses little CPU, but has the duration or the reads.
    private static List<QueryDelta> TopQueries(List<QueryDelta> ran, int each)
    {
        // Ties go to the hash, so the same work always keeps the same queries.
        IEnumerable<QueryDelta> Top(Func<QueryDelta, long> metric) => ran
            .OrderByDescending(metric).ThenByDescending(q => q.WorkerTimeUs).ThenByDescending(q => q.LogicalReads)
            .ThenBy(q => q.QueryHash, StringComparer.Ordinal).Take(each);

        return Top(q => q.WorkerTimeUs)
            .Union(Top(q => q.ElapsedTimeUs))
            .Union(Top(q => q.LogicalReads).Where(q => q.LogicalReads > 0))
            .OrderByDescending(q => q.WorkerTimeUs).ThenByDescending(q => q.LogicalReads).ThenBy(q => q.QueryHash, StringComparer.Ordinal)
            .ToList();
    }

    // Rate counters become per second over the interval, like the Perfmon page shows them; one
    // missing from the previous read, or that went backwards, has no true figure. Zeros are left
    // out to keep the file small: a counter missing from a snapshot that has counters read as 0.
    private static List<CounterValue> DiffCounters(
        IReadOnlyList<CounterTotals> previous, IReadOnlyList<CounterTotals> current, double seconds)
    {
        var before = new Dictionary<string, CounterTotals>();
        foreach (var c in previous)
            before.TryAdd(c.CounterName, c);

        var result = new List<CounterValue>();
        var seen   = new HashSet<string>();
        foreach (var now in current)
        {
            if (!seen.Add(now.CounterName))
                continue;

            double value;
            if (now.IsRate)
            {
                if (!before.TryGetValue(now.CounterName, out var then) || now.Value < then.Value)
                    continue;
                value = (now.Value - then.Value) / seconds;
            }
            else
            {
                value = now.Value;
            }

            if (value != 0)
                result.Add(new CounterValue(now.CounterName, value));
        }
        return result;
    }

    // A wait type missing from the previous read had a zero total (only non-zero rows are read).
    // A negative change means the stats were cleared (DBCC SQLPERF), so there's no true figure.
    private static List<WaitTypeTotals> DiffWaits(IReadOnlyList<WaitTypeTotals> previous, IReadOnlyList<WaitTypeTotals> current)
    {
        var before = previous.ToDictionary(w => w.WaitType);
        var result = new List<WaitTypeTotals>();
        foreach (var now in current)
        {
            before.TryGetValue(now.WaitType, out var then);
            var delta = new WaitTypeTotals(
                now.WaitType,
                now.WaitingTasks     - (then?.WaitingTasks     ?? 0),
                now.WaitTimeMs       - (then?.WaitTimeMs       ?? 0),
                now.SignalWaitTimeMs - (then?.SignalWaitTimeMs ?? 0));

            if (delta.WaitingTasks < 0 || delta.WaitTimeMs < 0 || delta.SignalWaitTimeMs < 0)
                continue;
            if (delta.WaitingTasks > 0 || delta.WaitTimeMs > 0)
                result.Add(delta);
        }
        return result;
    }

    // A file missing from the previous read belongs to a database that came online in the
    // interval; its counters started from zero.
    private static List<FileIoTotals> DiffFiles(IReadOnlyList<FileIoTotals> previous, IReadOnlyList<FileIoTotals> current)
    {
        var before = previous.ToDictionary(f => (f.DatabaseName, f.FileId));
        var result = new List<FileIoTotals>();
        foreach (var now in current)
        {
            before.TryGetValue((now.DatabaseName, now.FileId), out var then);
            var delta = now with
            {
                Reads        = now.Reads        - (then?.Reads        ?? 0),
                BytesRead    = now.BytesRead    - (then?.BytesRead    ?? 0),
                ReadStallMs  = now.ReadStallMs  - (then?.ReadStallMs  ?? 0),
                Writes       = now.Writes       - (then?.Writes       ?? 0),
                BytesWritten = now.BytesWritten - (then?.BytesWritten ?? 0),
                WriteStallMs = now.WriteStallMs - (then?.WriteStallMs ?? 0),
            };

            // Negative: the database was taken offline and back, which restarts its counters.
            if (delta.Reads < 0 || delta.BytesRead < 0 || delta.ReadStallMs < 0 ||
                delta.Writes < 0 || delta.BytesWritten < 0 || delta.WriteStallMs < 0)
                continue;
            if (delta.Reads > 0 || delta.Writes > 0)
                result.Add(delta);
        }
        return result;
    }

    private IEnumerable<QueryDelta> DiffQueries(DateTime previousServerTime, IReadOnlyList<QueryTotals> current)
    {
        foreach (var now in current)
        {
            // Every plan for this hash was compiled in the interval, so all its work is new. So is that
            // of a query that has run once, since it is only read if that run ended in the interval: one
            // that was blocked through the previous read was compiled before it (#287).
            var allNew = now.FirstPlanCreated >= previousServerTime || now.Executions == 1;

            QueryDelta? delta = null;
            if (_queryBaseline.TryGetValue(now.QueryHash, out var then))
            {
                delta = new QueryDelta(
                    now.QueryHash,
                    now.Executions    - then.Totals.Executions,
                    now.WorkerTimeUs  - then.Totals.WorkerTimeUs,
                    now.ElapsedTimeUs - then.Totals.ElapsedTimeUs,
                    now.LogicalReads  - then.Totals.LogicalReads,
                    now.LogicalWrites - then.Totals.LogicalWrites);

                // A plan left the cache, taking its totals with it: the sum can't be compared.
                if (delta.Executions < 0 || delta.WorkerTimeUs < 0 || delta.ElapsedTimeUs < 0 ||
                    delta.LogicalReads < 0 || delta.LogicalWrites < 0)
                    delta = null;
            }

            // Not in the baseline and older than the interval: its earlier totals are unknown.
            if (delta is null && allNew)
                delta = new QueryDelta(now.QueryHash, now.Executions, now.WorkerTimeUs, now.ElapsedTimeUs,
                                       now.LogicalReads, now.LogicalWrites);

            if (delta is { Executions: > 0 })
                yield return delta;
        }
    }

    private void RememberQueries(HistoryDetailSnapshot snapshot)
    {
        foreach (var q in snapshot.Queries)
            _queryBaseline[q.QueryHash] = (q, snapshot.ServerTime);

        if (_queryBaseline.Count <= MaxBaselineQueries)
            return;

        foreach (var hash in _queryBaseline.OrderBy(kv => kv.Value.SeenServerTime)
                                           .Take(_queryBaseline.Count - MaxBaselineQueries / 2)
                                           .Select(kv => kv.Key).ToList())
            _queryBaseline.Remove(hash);
    }
}
