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
    // A request's events, and its rows. An event with no activity id is a request of its own.
    private sealed class Request
    {
        public List<SpTraceEvent> Events { get; } = [];
        public List<SpTraceCall> Rows { get; set; } = [];
    }

    private readonly List<SpTraceCall> _rows = [];
    private readonly Dictionary<string, Request> _requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SpTraceCall, string> _requestOf = [];
    private long _untied;

    /// <summary>The rows kept, oldest first.</summary>
    public IReadOnlyList<SpTraceCall> Rows => _rows;

    public void Clear()
    {
        _rows.Clear();
        _requests.Clear();
        _requestOf.Clear();
    }

    /// <summary>Takes a poll's events in.</summary>
    public void Add(IReadOnlyList<SpTraceEvent> events)
    {
        var touched = new List<string>();
        foreach (var ev in events)
        {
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
        foreach (var call in TraceCalls.Resolve(request.Events))
        {
            var row = call.Sources.Select(s => rowOf.GetValueOrDefault(s)).FirstOrDefault(r => r is not null && !kept.Contains(r));
            if (row is null)
            {
                row = new SpTraceCall(call);
                _rows.Add(row);
                _requestOf[row] = id;
            }
            else
                row.Update(call);
            kept.Add(row);
            rows.Add(row);
        }
        foreach (var row in request.Rows.Where(r => !kept.Contains(r)))
        {
            gone.Add(row);
            _requestOf.Remove(row);
        }
        request.Rows = rows;
    }

    // The oldest rows go, with their events. A request that never made a row (an error whose call was
    // under Min duration) is kept for a while, as its call may still be running, but not for ever.
    private void Trim()
    {
        var excess = _rows.Count - maxRows;
        if (excess > 0)
        {
            foreach (var row in _rows.Take(excess))
            {
                if (!_requestOf.Remove(row, out var id) || !_requests.TryGetValue(id, out var request))
                    continue;
                request.Rows.Remove(row);
                if (request.Rows.Count == 0)
                    _requests.Remove(id);
                else
                    request.Events.RemoveAll(e => row.Sources.Any(s => ReferenceEquals(s, e)));
            }
            _rows.RemoveRange(0, excess);
        }
        if (_requests.Count > maxRows * 2)
            foreach (var id in _requests.Where(r => r.Value.Rows.Count == 0).Select(r => r.Key).ToList())
                _requests.Remove(id);
    }
}
