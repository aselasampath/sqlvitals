using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Live stored-procedure tracing, through an Extended Events session of the app's own.
/// </summary>
public interface ISpTraceRepository
{
    /// <summary>
    /// What the login lacks to capture calls, and the GRANT for it (#308). Reads the login's
    /// permissions only, and makes nothing on the server.
    /// </summary>
    Task<TracePermissionReport> CheckTracePermissionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a trace. Throws <see cref="TracePermissionException"/>, with nothing made on the server,
    /// when the login couldn't start it, read it, or drop it again; and when the server refuses the
    /// session, which is dropped if any of it was made.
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

    /// <summary>The trace as its last poll found it. Asks the server nothing: the poll read the same buffer.</summary>
    Task<TraceSessionStatus> GetTraceStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns calls captured since the previous poll.
    /// </summary>
    Task<IReadOnlyList<SpTraceEvent>> PollTraceEventsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cumulative per-procedure totals since each plan was cached, heaviest first, for a one-shot
    /// report. Needs no trace.
    /// </summary>
    Task<IReadOnlyList<SpAggregateRow>> GetProcedureStatsTotalsAsync(int topN = 25, CancellationToken cancellationToken = default);
}
