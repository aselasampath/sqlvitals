using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Live stored-procedure tracing. Prefers an app-managed Extended Events session for
/// per-call detail and falls back to sys.dm_exec_procedure_stats deltas when the login
/// cannot create event sessions.
/// </summary>
public interface ISpTraceRepository
{
    /// <summary>
    /// Starts a trace, choosing the capture mode from the server edition and the login's
    /// permissions. Never throws for a missing permission — returns a
    /// <see cref="TraceMode.DmvFallback"/> status carrying the reason instead.
    /// </summary>
    Task<TraceSessionStatus> StartTraceAsync(SpTraceOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the trace and drops the event session if this app created one; returns at once, without
    /// the server, when it didn't. Throws when the session couldn't be dropped: the trace is over, but
    /// the session is left on the server until <see cref="DropLeftoverTracesAsync"/> or another call.
    /// </summary>
    Task<TraceSessionStatus> StopTraceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the event sessions SqlVitals left on the server (#288): made on this PC, by a copy that
    /// has gone or a trace that is over. Never one that a running copy uses. Returns how many.
    /// </summary>
    Task<int> DropLeftoverTracesAsync(CancellationToken cancellationToken = default);

    /// <summary>Current trace state, including ring-buffer dropped-event counters.</summary>
    Task<TraceSessionStatus> GetTraceStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns calls captured since the previous poll. Empty in
    /// <see cref="TraceMode.DmvFallback"/> mode, which has no per-call data.
    /// </summary>
    Task<IReadOnlyList<SpTraceEvent>> PollTraceEventsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns per-procedure activity since the previous poll, derived from
    /// sys.dm_exec_procedure_stats. The first poll after a start returns nothing — it
    /// establishes the baseline the next poll measures against.
    /// </summary>
    Task<IReadOnlyList<SpAggregateRow>> PollProcedureStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cumulative per-procedure totals since each plan was cached, heaviest first. Unlike
    /// <see cref="PollProcedureStatsAsync"/> this needs no baseline and no running trace,
    /// which is what makes it usable for a one-shot report.
    /// </summary>
    Task<IReadOnlyList<SpAggregateRow>> GetProcedureStatsTotalsAsync(int topN = 25, CancellationToken cancellationToken = default);
}
