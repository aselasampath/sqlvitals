using SqlVitals.Engine.Models;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// The calls a trace has captured, one row each (#308), oldest first and only the newest kept.
/// A request's events can come in over several polls, its caller's last, so a request with new
/// events is worked out again (<see cref="TraceCalls"/>) and its rows change in place: a call that
/// turns out to be its client's own stays the row it was, selected or not. The other requests
/// aren't touched, so a poll costs what it brought in, not what is kept.
/// </summary>
internal sealed class SpTraceCallList(int maxRows)
{
    /// <summary>The most calls kept of a request after their rows went, for the error they raised.</summary>
    private const int MaxFailuresKept = 20;

    /// <summary>The most errors kept that no call captured so far raised: the one running may have.</summary>
    private const int MaxErrorsWaiting = 100;

    // A request's events, and its rows. An event with no activity id is a request of its own.
    private sealed class Request
    {
        public List<SpTraceEvent> Events { get; } = [];
        public List<SpTraceCall> Rows { get; set; } = [];

        /// <summary>Calls whose rows went while the request still ran, with the error each raised: its
        /// caller, whose event comes last, says OK of itself.</summary>
        public List<(SpTraceEvent Call, SpTraceEvent Error)> Failures { get; } = [];

        /// <summary>The client's event came: nothing of the request is still to come. sp_reset_connection's
        /// comes in the request it resets for, before it.</summary>
        public bool IsOver => Events.Exists(e => e.EventName is SpTraceEvent.Rpc or SpTraceEvent.Batch
                                                 && e.ObjectName?.EndsWith("sp_reset_connection", StringComparison.OrdinalIgnoreCase) != true);
    }

    private readonly List<SpTraceCall> _rows = [];
    private readonly Dictionary<string, Request> _requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SpTraceCall, string> _requestOf = [];
    private long _untied;

    /// <summary>What the running capture takes in; set as it starts.</summary>
    public SpTraceOptions Capture { get; set; } = SpTraceOptions.Default;

    /// <summary>A row kept shows something else since this was last set to false.</summary>
    public bool RowsChanged { get; set; }

    /// <summary>The rows kept, oldest first.</summary>
    public IReadOnlyList<SpTraceCall> Rows => _rows;

    /// <summary>The events held for the rows, and for calls still running.</summary>
    internal int EventsKept => _requests.Values.Sum(r => r.Events.Count);

    public void Clear()
    {
        Remove(_rows);
        _rows.Clear();
    }

    /// <summary>Takes a poll's events in.</summary>
    public void Add(IReadOnlyList<SpTraceEvent> events)
    {
        var touched = new List<string>();
        foreach (var ev in events)
        {
            if (ev.IsCaught)
                continue;   // an error a TRY … CATCH took fails nothing
            var id = TraceCalls.ReadActivity(ev.ActivityId)?.Request ?? $"#{++_untied}";
            if (!_requests.TryGetValue(id, out var request))
                _requests[id] = request = new Request();
            request.Events.Add(ev);
            touched.Add(id);
        }

        var gone = new HashSet<SpTraceCall>();
        foreach (var id in touched.Distinct(StringComparer.OrdinalIgnoreCase))
            Resolve(id, _requests[id], gone);
        if (gone.Count > 0)
            _rows.RemoveAll(gone.Contains);
        Trim();
    }

    private void Resolve(string id, Request request, HashSet<SpTraceCall> gone)
    {
        var rowOf = new Dictionary<SpTraceEvent, SpTraceCall>(ReferenceEqualityComparer.Instance);
        foreach (var row in request.Rows)
            foreach (var source in row.Sources)
                rowOf[source] = row;

        var rows = new List<SpTraceCall>();
        var kept = new HashSet<SpTraceCall>();
        var raised = new HashSet<SpTraceEvent>(ReferenceEqualityComparer.Instance);
        foreach (var call in TraceCalls.Resolve(request.Events, Capture))
        {
            raised.UnionWith(call.Errors);
            if (call.Sources.All(s => request.Failures.Exists(f => ReferenceEquals(f.Call, s))))
                continue;   // its row went
            var row = call.Sources.Select(s => rowOf.GetValueOrDefault(s)).FirstOrDefault(r => r is not null && !kept.Contains(r));
            if (row is null)
            {
                row = new SpTraceCall(call);
                _rows.Add(row);
                _requestOf[row] = id;
            }
            else
                RowsChanged |= row.Update(call);
            kept.Add(row);
            rows.Add(row);
        }
        foreach (var row in request.Rows.Where(r => !kept.Contains(r)))
        {
            gone.Add(row);
            _requestOf.Remove(row);
        }
        request.Rows = rows;

        // The first is the one its call will show; the latest may be another call's.
        var waiting = request.Events.Where(e => e.EventName == SpTraceEvent.ErrorReported && !raised.Contains(e)).ToList();
        if (waiting.Count > MaxErrorsWaiting)
        {
            var drop = new HashSet<SpTraceEvent>(waiting.Skip(1).Take(waiting.Count - MaxErrorsWaiting), ReferenceEqualityComparer.Instance);
            request.Events.RemoveAll(drop.Contains);
        }
    }

    // The oldest rows go, with their events. A request that never made a row (an error whose call was
    // under Min duration) is kept for a while, as its call may still be running, but not for ever.
    private void Trim()
    {
        var excess = _rows.Count - maxRows;
        if (excess > 0)
        {
            Remove(_rows.Take(excess));
            _rows.RemoveRange(0, excess);
        }
        if (_requests.Count > maxRows * 2)
            foreach (var id in _requests.Where(r => r.Value.Rows.Count == 0).Select(r => r.Key).ToList())
                _requests.Remove(id);
    }

    // The rows' events and errors go with them; but while its request runs, a call that raised an
    // error is kept for its caller, without what it was given.
    private void Remove(IEnumerable<SpTraceCall> rows)
    {
        foreach (var group in rows.GroupBy(r => _requestOf.GetValueOrDefault(r)).ToList())
        {
            foreach (var row in group)
                _requestOf.Remove(row);
            if (group.Key is not { } id || !_requests.TryGetValue(id, out var request))
                continue;

            var gone = group.ToHashSet();
            request.Rows.RemoveAll(gone.Contains);
            var over = request.IsOver;
            if (over && request.Rows.Count == 0)
            {
                _requests.Remove(id);
                continue;
            }

            var events = gone.SelectMany(r => r.Sources.Concat(r.Errors)).ToHashSet<SpTraceEvent>(ReferenceEqualityComparer.Instance);
            request.Events.RemoveAll(events.Contains);
            if (!over)
                foreach (var row in group.Where(r => r.Errors.Count > 0))
                    Keep(request, row);
            if (request.Events.Count == 0)
                _requests.Remove(id);
        }
    }

    private static void Keep(Request request, SpTraceCall row)
    {
        var call = row.Sources[0] with { Statement = null };
        request.Failures.Add((call, row.Errors[0]));
        request.Events.Add(call);
        request.Events.Add(row.Errors[0]);
        if (request.Failures.Count <= MaxFailuresKept)
            return;

        // The first stays: it is the one the caller shows.
        var (oldCall, oldError) = request.Failures[1];
        request.Events.RemoveAll(e => ReferenceEquals(e, oldCall) || ReferenceEquals(e, oldError));
        request.Failures.RemoveAt(1);
    }
}
