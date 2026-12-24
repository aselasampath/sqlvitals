using System.Globalization;
using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Tracing;

/// <summary>One call, whichever events told of it (#308): a row of the grid.</summary>
/// <param name="Event">The call: the client's event where there is one, which has the figures, with
/// the procedure's name, its values, and the error it raised.</param>
/// <param name="Nesting">What called it, and how deep.</param>
/// <param name="Sources">The events it was made of, as they were captured.</param>
/// <param name="Errors">The error_reported events raised in it that nothing caught; not those of the calls it made.</param>
public sealed record TraceCall(SpTraceEvent Event, CallNesting Nesting, IReadOnlyList<SpTraceEvent> Sources, IReadOnlyList<SpTraceEvent> Errors);

/// <summary>
/// Makes the captured events into calls, one row each (#238, #308): what called each one, how deep it
/// ran, and whether it failed.
/// <para>
/// The session runs with TRACK_CAUSALITY = ON, so every event carries <c>attach_activity_id</c>,
/// <c>GUID-sequence</c>: one GUID for every event of a request, and a sequence that counts up as
/// they fire. A procedure ends before the one that called it, so within a request each call is
/// the parent of the calls that ended before it, since its last child, and began after it began.
/// </para>
/// <para>
/// A call the client makes fires twice: <c>rpc_completed</c> or <c>sql_batch_completed</c>, with its
/// CPU, reads and result, and the procedure's <c>module_end</c>, without them. They become one row. So
/// does a batch, or an <c>sp_executesql</c>, that only runs one procedure; one that does more is a
/// row of its own, and the caller of the procedures it ran.
/// </para>
/// <para>
/// A statement in a procedure (<c>sp_statement_completed</c>) is a row that calls nothing. The one
/// that is the EXEC of another procedure ends just after it, and is that call's own: it has the
/// CPU and reads that <c>module_end</c> doesn't.
/// </para>
/// <para>Pure and static, so it is unit-testable without a server; worked out again over a request's
/// events when more of them come in, as a caller's event comes in after its children's.</para>
/// </summary>
public static class TraceCalls
{
    /// <summary>
    /// XE timestamps are in whole milliseconds, so a call that began as its caller did can read as
    /// beginning up to a millisecond before it. So can one that began just after another ended, which
    /// then reads as that one's caller: <see cref="Separate"/> tells those apart, where the text can.
    /// </summary>
    internal static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(1);

    /// <summary>The calls the events tell of, in the order the first event of each was given.</summary>
    /// <param name="capture">What was ticked: the calls of any other kind are left out, for a server
    /// that didn't. Stored procedures only when null.</param>
    public static IReadOnlyList<TraceCall> Resolve(IReadOnlyList<SpTraceEvent> events, SpTraceOptions? capture = null)
    {
        capture ??= SpTraceOptions.Default;
        var found    = new List<(int Index, TraceCall Call)>(events.Count);
        var requests = new Dictionary<string, Request>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            var isError = Is(ev, SpTraceEvent.ErrorReported);
            var isClient = Is(ev, SpTraceEvent.Rpc) || Is(ev, SpTraceEvent.Batch);
            if (!isError && !isClient && !Is(ev, SpTraceEvent.Module) && !ev.IsStatement)
                continue;

            // No activity id: nothing ties it to its request. An RPC is the client's all the same.
            if (ReadActivity(ev.ActivityId) is not var (id, sequence))
            {
                var alone = new Call(i, ev, null, isClient);
                if (!isError && !IsLeftOut(alone, capture))
                    found.Add((i, Row(alone, isClient ? new(CallNesting.Client, 1) : ev.IsStatement ? new(ev.ObjectName, null) : default)));
                continue;
            }

            if (!requests.TryGetValue(id, out var request))
                requests[id] = request = new Request([], []);
            if (isError)
                request.Errors.Add((ev, sequence));
            else
                request.Calls.Add(new Call(i, ev, sequence, isClient));
        }

        foreach (var request in requests.Values)
            Resolve(request, found, capture);
        return found.OrderBy(f => f.Index).Select(f => f.Call).ToList();
    }

    // One request's calls: each one ends after the calls it made, so in the order they ended, a
    // call is the parent of the latest calls without one that began after it began.
    private static void Resolve(Request request, List<(int Index, TraceCall Call)> found, SpTraceOptions capture)
    {
        var calls = request.Calls;
        var inSequence = calls.TrueForAll(c => c.Sequence is not null);
        calls.Sort(inSequence ? BySequence : ByTime);

        var unparented = new List<Call>();
        foreach (var call in calls)
        {
            if (call.IsStatement)
            {
                if (unparented.Count > 0 && IsCallOf(call, unparented[^1]))
                    (unparented[^1].Cost, call.SameCallAs) = (call, unparented[^1]);
                else
                    unparented.Add(call);
                continue;
            }
            while (unparented.Count > 0 && unparented[^1] is var last && (Inside(last, call) || inSequence && IsOwnOf(last, call)))
            {
                // With statements captured, a call another procedure made is followed by the EXEC that
                // made it. One that isn't, and may have ended before this one began, did.
                if (capture.Statements && !call.IsClient && last is { IsStatement: false, Cost: null }
                    && call.Event.StartTime + Slack > last.Event.EventTime)
                    break;
                if (last.IsStatement && !call.IsClient && !SameProcedure(last.Event.ObjectName, call.Event.ObjectName))
                {
                    // Another procedure's, by its name. Within a millisecond, one that ran just before
                    // this one; else its own procedure's event was lost.
                    if (call.Event.StartTime + Slack > last.Event.EventTime)
                        break;
                }
                else
                {
                    last.Parent = call;
                    if (!last.IsStatement)
                        call.Children.Add(last);
                }
                unparented.RemoveAt(unparented.Count - 1);
            }
            call.Children.Reverse();   // back into the order they ran
            unparented.Add(call);
        }

        for (int i = 0; i < calls.Count; i++)
            if (calls[i] is { IsQuery: true, Event.Text: { RunsEveryCall: true, Calls.Count: > 1 } text })
                Separate(calls, i, text);
        foreach (var client in calls.Where(c => c.IsClient))
            TakeOwn(client);
        if (request.Errors.Count > 0)
        {
            var procedures = calls.FindAll(c => !c.IsStatement);
            foreach (var (error, sequence) in request.Errors)
                Fail(procedures, error, sequence, inSequence);
        }

        foreach (var call in calls.Where(c => c.SameCallAs is null && !IsLeftOut(c, capture)))
            found.Add((Math.Min(call.Index, Math.Min(call.Own?.Index ?? call.Index, call.Cost?.Index ?? call.Index)), Row(call, new(CalledBy(call), Level(call)))));
    }

    // Calls under a millisecond, one after the other, read as each inside the next (Slack, #316). A
    // batch's text, where every EXEC in it runs, says which calls it made: they are the ones that match
    // that list, in order, where only one choice does. Only a call that may have ended before each of
    // those it reads as inside began is taken out of them; the rest are left as the times have them.
    private static void Separate(List<Call> calls, int clientAt, CallText text)
    {
        var written = text.Calls;
        var client = calls[clientAt];
        if (client.Children.Count == 0 || client.Children.Count >= written.Count)
            return;   // as many as it wrote, or more: nothing is hidden inside another

        // The calls in it, in the order they ended: each one's own are right before it.
        var inside = new List<Call>();
        var open   = new Stack<Call>(client.Children);
        while (open.TryPop(out var call))
        {
            inside.Add(call);
            foreach (var child in call.Children)
                open.Push(child);
        }
        inside.Reverse();

        // Each choice left open costs a look: past this many, it would hold up a poll.
        long spare = inside.Count - written.Count;
        if (spare < 0 || written.Count * (spare + 1) * (spare + 1) > MaxLooks)
            return;

        var at    = new Dictionary<Call, int>(inside.Count);
        var first = new int[inside.Count];        // where the calls inside it begin: itself when it made none
        var began = new DateTime[inside.Count];   // when the first of those it reads as inside began
        for (int i = 0; i < inside.Count; i++)
        {
            at[inside[i]] = i;
            first[i] = inside[i].Children is [var earliest, ..] ? first[at[earliest]] : i;
        }
        for (int i = inside.Count - 1; i >= 0; i--)
        {
            var parent = inside[i].Parent!;
            began[i] = parent == client ? DateTime.MaxValue
                     : began[at[parent]] < parent.Event.StartTime ? began[at[parent]] : parent.Event.StartTime;
        }
        bool CanBe(int call, int place) =>
            (began[call] == DateTime.MaxValue || inside[call].Event.EventTime < began[call] + Slack) && IsCallAsWritten(inside[call], written[place], text.Query);

        // From the last call written back to the first: which calls can be that one, each with the one
        // after it, or -1 where there is more than one way to get there.
        if (!CanBe(inside.Count - 1, written.Count - 1))
            return;
        var ways = new Dictionary<int, int>[written.Count];
        ways[^1] = new() { [inside.Count - 1] = inside.Count };
        for (int place = written.Count - 1; place > 0; place--)
        {
            var before = ways[place - 1] = [];
            foreach (var (call, next) in ways[place])
                for (int i = Math.Max(first[call] - 1, place - 1); i < call; i++)
                    if (CanBe(i, place - 1))
                        before[i] = next < 0 || before.ContainsKey(i) ? -1 : call;
        }

        var starts = ways[0].Where(w => first[w.Key] == 0).ToList();
        if (starts is not [var only] || only.Value < 0)
            return;   // it doesn't line up, or does in more ways than one

        client.Children.Clear();
        for (int place = 0, i = only.Key; place < written.Count; i = ways[place++][i])
        {
            var call = inside[i];
            if (call.Parent != client)
                call.Parent!.Children.Remove(call);
            call.Parent = client;
            client.Children.Add(call);
        }
    }

    private const long MaxLooks = 200_000;

    // By its name, its EXEC, which is in the batch's text as it was written, and the values both
    // texts have. A call another procedure made is mostly written otherwise.
    private static bool IsCallAsWritten(Call call, ProcedureCall written, string? batch)
    {
        if (!SameProcedure(call.Event.ObjectName, written.Procedure))
            return false;
        if (batch is not null && call.Event.Statement?.Trim(ExecEnds) is { Length: > 0 } exec && !batch.Contains(exec, StringComparison.Ordinal))
            return false;
        return call.Event.Text is not { IsOneCall: true, Calls: [var own] }
               || own.Parameters.Any(p => !p.IsValue) || written.Parameters.Any(p => !p.IsValue)
               || own.Parameters.SequenceEqual(written.Parameters);
    }

    private static readonly char[] ExecEnds = [' ', '\t', '\r', '\n', ';'];

    // Which of the calls a client's event holds is the procedure it called, and so the same call read
    // twice: the longest module_end of that name (a recursive call inside is the shorter one). A name
    // not found, as a synonym's, is the only call there; an RPC that named no procedure, the longest.
    private static void TakeOwn(Call client)
    {
        string? name;
        if (client.IsQuery)
        {
            if (client.Event.Text is not { IsOneCall: true } text)
                return;   // it does more than call one procedure
            name = text.Calls[0].Procedure;
        }
        else
            name = client.Event.ObjectName;

        var own = client.Children.Where(c => name is null || SameProcedure(c.Event.ObjectName, name)).MaxBy(Span)
                  ?? (client.IsQuery && client.Children is [var only] ? only : null);
        if (own is null)
            return;
        client.Own = own;
        own.SameCallAs = client;
    }

    // An error is that of the call it was raised in, the first to end after it, and of those that
    // called that one: rpc_completed says OK after RAISERROR and after a statement that failed.
    private static void Fail(List<Call> calls, SpTraceEvent error, long? sequence, bool inSequence)
    {
        if (error.IsCaught)
            return;
        var raisedIn = calls.FindIndex(inSequence && sequence is { } seq ? FirstAfter(calls, seq) : 0,
                                       c => (sequence is null || c.Sequence is null ? c.Event.EventTime >= error.EventTime : c.Sequence > sequence)
                                            && c.Event.StartTime - Slack <= error.EventTime) is var at and >= 0 ? calls[at] : null;
        if (raisedIn is null)
            return;
        raisedIn.Errors.Add(error);
        raisedIn.Error ??= error;

        // Two calls within a millisecond, one after the other, can read as one in the other (Inside). That
        // the second failed would be a guess, so only a caller that surely began before this one ended
        // is told of it, and the client's event, which is never a guess.
        for (var call = raisedIn.Parent; call is not null; call = call.Parent)
            if (call.IsClient || call.Event.StartTime + Slack <= raisedIn.Event.EventTime)
                call.Error ??= error;
    }

    // Where in the calls, in sequence, those after this one begin.
    private static int FirstAfter(List<Call> calls, long sequence)
    {
        int low = 0, high = calls.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (calls[middle].Sequence > sequence)
                high = middle;
            else
                low = middle + 1;
        }
        return low;
    }

    // The statement is the EXEC that ran this procedure: it ends next, began before it, and
    // module_end has its text.
    private static bool IsCallOf(Call statement, Call made) =>
        made is { IsClient: false, IsStatement: false, Cost: null } && made.Event.Statement is { } exec
        && string.Equals(exec.Trim(), statement.Event.Statement?.Trim(), StringComparison.Ordinal)
        && statement.Event.StartTime - Slack <= made.Event.StartTime;

    // Not a kind that was ticked. SQL that ran a procedure is one of its calls, or its caller. That it
    // did is told from its text, not only from what was captured: the procedures may each have been
    // under Min duration. EXEC in a comment, in a name or in EXEC('…') captures it, and calls none.
    private static bool IsLeftOut(Call call, SpTraceOptions capture)
    {
        if (call.IsStatement)
            return !capture.Statements;
        if (!call.IsQuery || call.Event.Text is { IsOneCall: true })
            return !capture.Procedures;
        if (capture.Queries)
            return false;
        return !capture.Procedures || call.Children.Count == 0
               && (call.Event.Text is { } text ? text.Calls.All(c => CallTextReader.IsQueryRunner(c.Procedure))   // EXEC sp_executesql @sql
                   : !Is(call.Event, SpTraceEvent.Batch) || Repositories.SpTraceXmlParser.ExtractProcedureName(call.Event.Statement) is null);
    }

    private static TraceCall Row(Call call, CallNesting nesting)
    {
        var ev    = call.Event;
        var error = call.Error ?? call.Own?.Error;
        var cost  = call.Cost?.Event;
        List<SpTraceEvent> sources = [ev];
        if (call.Own is not null)
            sources.Add(call.Own.Event);
        if (cost is not null)
            sources.Add(cost);
        return new TraceCall(
            ev with
            {
                ObjectName    = Name(call),
                Text          = call.IsStatement ? null : Values(call),   // shown as written
                CpuTimeMs     = ev.CpuTimeMs ?? cost?.CpuTimeMs,
                LogicalReads  = ev.LogicalReads ?? cost?.LogicalReads,
                PhysicalReads = ev.PhysicalReads ?? cost?.PhysicalReads,
                Writes        = ev.Writes ?? cost?.Writes,
                Result      = error is null || ev.Result is { } result && !result.Equals("OK", StringComparison.OrdinalIgnoreCase) ? ev.Result : "Error",
                ErrorNumber = error?.ErrorNumber,
                Error       = error?.Error,
                IsQuery     = call.IsQuery && ev.Text is not { IsOneCall: true },
            },
            nesting,
            sources,
            call.Own is { Errors.Count: > 0 } inner ? [.. inner.Errors, .. call.Errors] : call.Errors);
    }

    // The values its caller's text gives it, where its own has only a variable's name: a batch's
    // DECLARE @i int = 5; EXEC dbo.A @i; EXEC dbo.B @i has them, module_end only the EXEC. Only where
    // every EXEC in it ran, once: which of an IF's or a loop's this one was isn't known.
    private static CallText? Values(Call call)
    {
        if ((call.Event.Text is not { } own || own.Parameters.Any(p => !p.IsValue))
            && call.Parent is { IsQuery: true, Event.Text: { RunsEveryCall: true } outer } parent && outer.Calls.Count == parent.Children.Count
            && parent.Children.IndexOf(call) is var at and >= 0 && SameProcedure(outer.Calls[at].Procedure, call.Event.ObjectName))
            return new CallText(null, [], [outer.Calls[at]], IsOneCall: true);
        return call.Event.Text;
    }

    // With its schema, where the text has it: the event's object_name doesn't.
    private static string? Name(Call call)
    {
        var captured = call.IsQuery && call.Own is not null ? call.Own.Event.ObjectName : call.Event.ObjectName ?? call.Own?.Event.ObjectName;
        if (call.IsStatement)
            return Caller(call) is { } caller && Name(caller) is { } its && SameProcedure(its, captured) ? its : captured;
        var written  = call.Event.Text is { IsOneCall: true } text ? text.Calls[0].Procedure : null;
        if (written is not null && (captured is null || call.IsQuery && call.Own is null || SameProcedure(written, captured)))
            return written;
        return captured;
    }

    // Began after the caller began, give or take the timestamps' millisecond, and ended after it
    // began. The timestamps are whole milliseconds, so a call under a millisecond that ended just
    // before the next began can still read as inside it: reading it as nested keeps it out of
    // Top-level only, where reading a real child as its caller's sibling would count it twice. Those a
    // batch made are taken back out by its text, where that is certain (Separate).
    // A client's event gets that millisecond on the end too (#316): its first call can be stamped as
    // ending before it began, and would read as nobody's. What ran before it isn't taken in, unless its
    // own client's event was lost: that one comes between them, and is never inside. So does a statement's
    // own procedure, which its event names: that procedure's call before it ended between them too.
    // A client's event is never inside another call. sp_reset_connection comes in the same request,
    // just before the call it resets for, and would otherwise read as called by it (seen on SQL
    // Server 2019-2025).
    private static bool Inside(Call call, Call caller) =>
        !call.IsClient
        && call.Event.StartTime >= caller.Event.StartTime - Slack
        && (call.Event.EventTime >= caller.Event.StartTime || (caller.IsClient || call.IsStatement && SameProcedure(call.Event.ObjectName, caller.Event.ObjectName))
               && call.Event.EventTime + Slack > caller.Event.StartTime);

    // The procedure a client's event names, ended just before it in its request: the same call,
    // though the client's event can be stamped some milliseconds late, and so read as starting after
    // the procedure did (seen on SQL Server 2019).
    private static bool IsOwnOf(Call call, Call client) =>
        client.IsClient && call is { IsClient: false, IsStatement: false }
        && SameProcedure(call.Event.ObjectName, client.Event.Text is { IsOneCall: true } text ? text.Calls[0].Procedure : client.IsQuery ? null : client.Event.ObjectName);

    // A module_end with no caller: it hasn't ended yet, or its event was lost. Not known.
    private static string? CalledBy(Call call) =>
        call.IsClient ? CallNesting.Client
        : IsInUnseenProcedure(call) ? call.Event.ObjectName
        : Caller(call) is not { } caller ? call.Cost?.Event.ObjectName   // its EXEC says which procedure that is in
        : caller.IsQuery && caller.Own is null ? CallNesting.Query
        : Name(caller);

    // The callers captured above it, plus one: a call whose caller isn't known counts as the first.
    private static int Level(Call call)
    {
        var above = Caller(call) is { } caller ? Level(caller) : call.Cost is null ? 0 : 1;
        return above + (IsInUnseenProcedure(call) ? 2 : 1);
    }

    // A statement says which procedure it is in, though that procedure's own event hasn't come yet,
    // was lost, or isn't captured.
    private static bool IsInUnseenProcedure(Call call) =>
        call.IsStatement && (Caller(call) is not { } caller || !SameProcedure(Name(caller), call.Event.ObjectName));

    // The row above: a procedure that is its client's own call is that row.
    private static Call? Caller(Call call) => call.Parent?.SameCallAs ?? call.Parent;

    private static TimeSpan Span(Call call) => call.Event.EventTime - call.Event.StartTime;

    // In the order they ended: by sequence where every activity id has one, which also orders
    // calls that ended in the same millisecond; otherwise by time, the inner (shorter) first.
    private static int BySequence(Call a, Call b) => a.Sequence!.Value.CompareTo(b.Sequence!.Value);

    private static int ByTime(Call a, Call b)
    {
        var byEnd = a.Event.EventTime.CompareTo(b.Event.EventTime);
        if (byEnd != 0)
            return byEnd;
        var byStart = b.Event.StartTime.CompareTo(a.Event.StartTime);
        return byStart != 0 ? byStart : a.IsClient.CompareTo(b.IsClient);
    }

    private static bool Is(SpTraceEvent ev, string name) => ev.EventName.Equals(name, StringComparison.OrdinalIgnoreCase);

    // dbo.usp_A, usp_A and [dbo].[usp_A] are one procedure: the events name it differently.
    private static bool SameProcedure(string? a, string? b) =>
        a is not null && b is not null && string.Equals(LastPart(a), LastPart(b), StringComparison.OrdinalIgnoreCase);

    private static string LastPart(string name) => name[(name.LastIndexOf('.') + 1)..].Trim('[', ']', '"', ' ');

    /// <summary>
    /// The request's GUID and the event's sequence from <c>attach_activity_id</c>: <c>GUID-seq</c>
    /// as the ring buffer writes it, or <c>GUID:seq</c>. A bare GUID has no sequence. Null when
    /// there is no activity id.
    /// </summary>
    public static (string Request, long? Sequence)? ReadActivity(string? activityId)
    {
        if (string.IsNullOrWhiteSpace(activityId))
            return null;
        var id = activityId.Trim();
        if (Guid.TryParse(id, out _))
            return (id.Trim('{', '}'), null);

        var at = Math.Max(id.LastIndexOf(':'), id.LastIndexOf('-'));
        return at > 0 && long.TryParse(id.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            ? (id[..at].Trim('{', '}'), sequence)
            : (id.Trim('{', '}'), null);
    }

    private sealed record Request(List<Call> Calls, List<(SpTraceEvent Error, long? Sequence)> Errors);

    // A call of the request, and what the walk found for it.
    private sealed class Call(int index, SpTraceEvent ev, long? sequence, bool isClient)
    {
        public int Index { get; } = index;
        public SpTraceEvent Event { get; } = ev;
        public long? Sequence { get; } = sequence;

        /// <summary>The client made it: rpc_completed or sql_batch_completed.</summary>
        public bool IsClient { get; } = isClient;

        /// <summary>SQL the client sent as text: a batch, or sp_executesql and its like.</summary>
        public bool IsQuery { get; } = isClient && (Is(ev, SpTraceEvent.Batch) || CallTextReader.IsQueryRunner(ev.ObjectName));

        /// <summary>A statement a procedure ran.</summary>
        public bool IsStatement { get; } = ev.IsStatement;

        /// <summary>The call that made it.</summary>
        public Call? Parent { get; set; }

        /// <summary>The calls it made, in order.</summary>
        public List<Call> Children { get; } = [];

        /// <summary>The module_end of the procedure a client's event called: the same call, read twice.</summary>
        public Call? Own { get; set; }

        /// <summary>The EXEC in another procedure that ran it, which has its CPU and reads.</summary>
        public Call? Cost { get; set; }

        /// <summary>The call a module_end, or the EXEC that ran it, repeats.</summary>
        public Call? SameCallAs { get; set; }

        /// <summary>The first error raised in it, or in a call it made, that nothing caught.</summary>
        public SpTraceEvent? Error { get; set; }

        /// <summary>The errors raised in it, not in a call it made.</summary>
        public List<SpTraceEvent> Errors { get; } = [];
    }
}
