using SqlVitals.Engine.Scripting;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Engine.Models;

// ── Live stored-procedure trace ───────────────────────────────────────

/// <summary>What a capture takes in, read as it starts.</summary>
/// <param name="Procedures">Procedure calls: called directly, or by an EXEC sent as text.</param>
/// <param name="Queries">T-SQL: SQL sent as text, and parameterised queries (sp_executesql).</param>
/// <param name="Statements">Each statement a procedure runs, with its own cost.</param>
/// <param name="CurrentDatabaseOnly">Only the connection's database; Azure SQL Database has no other.</param>
public record SpTraceOptions(
    int  MinDurationMs      = 0,
    int  MaxRingBufferKb    = 4096,
    int  MaxEventsLimit     = 1000,
    bool CurrentDatabaseOnly = true,
    bool Procedures         = true,
    bool Queries            = false,
    bool Statements         = false)
{
    public static SpTraceOptions Default { get; } = new();

    public bool CapturesAnything => Procedures || Queries || Statements;

    /// <summary>"Stored procedures and T-SQL, in every database"; null when nothing is ticked.</summary>
    public string? Describe()
    {
        var kinds = new List<string>();
        if (Procedures) kinds.Add("stored procedures");
        if (Queries)    kinds.Add("T-SQL");
        if (Statements) kinds.Add("statements inside procedures");
        if (kinds.Count == 0)
            return null;
        var text = kinds.Count == 1 ? kinds[0] : string.Join(", ", kinds.Take(kinds.Count - 1)) + " and " + kinds[^1];
        return char.ToUpperInvariant(text[0]) + text[1..] + (CurrentDatabaseOnly ? "" : ", in every database");
    }
}

/// <summary>
/// A captured event, and the row of the call it tells of (<see cref="TraceCalls"/>). A figure is null
/// when the event doesn't report it (#308): module_end has no CPU, reads or writes, and 0 would read
/// as a call that did no work.
/// </summary>
public record SpTraceEvent(
    DateTime EventTime,        // converted to local time for display
    string   EventName,        // rpc_completed | sql_batch_completed | module_end | sp_statement_completed | error_reported
    string?  ObjectName,       // schema-qualified procedure name where resolvable; the one a statement is in
    string?  ObjectType,       // module_end only: "P" for a stored procedure, "TR", "FN", …
    string?  DatabaseName,
    long     DurationMs,       // XE reports microseconds — converted here
    long?    CpuTimeMs,
    long?    LogicalReads,
    long?    PhysicalReads,
    long?    Writes,
    long?    RowsReturned,     // "RowCount" is a reserved word — see README
    int      SessionId,
    string?  LoginName,
    string?  ClientAppName,
    string?  ClientHostName,
    string?  Statement,
    string?  ActivityId)       // dedup key, present when TRACK_CAUSALITY = ON
{
    public const string Rpc = "rpc_completed", Batch = "sql_batch_completed", Module = "module_end", ErrorReported = "error_reported",
                        StatementCompleted = "sp_statement_completed";

    // The text, and the statement it was read from: a copy given another statement reads its own.
    // Always equal, so reading an event's text doesn't make it another event.
    private sealed record TextRead(string? Statement, CallText? Text)
    {
        public bool Equals(TextRead? other) => true;

        public override int GetHashCode() => 0;
    }

    private TextRead _text = new(null, null);   // no statement has no text

    /// <summary>
    /// What the statement calls and with which values, or the query it runs (#308); null when it can't
    /// be parsed. Read once, when first asked for: the repository asks as it polls, off the window's thread.
    /// </summary>
    public CallText? Text
    {
        get
        {
            var read = _text;
            if (!ReferenceEquals(read.Statement, Statement))
                _text = read = new TextRead(Statement, CallTextReader.Read(Statement));
            return read.Text;
        }
        init => _text = new TextRead(Statement, value);
    }

    /// <summary>OK, Error or Abort (#308); null when the event doesn't say, as module_end.</summary>
    public string? Result { get; init; }

    /// <summary>The error raised in the call, or an error_reported event's own.</summary>
    public int? ErrorNumber { get; init; }

    /// <summary>The error's message.</summary>
    public string? Error { get; init; }

    /// <summary>An error_reported event a TRY … CATCH took: the call went on.</summary>
    public bool IsCaught { get; init; }

    /// <summary>SQL sent as text that does more than call one procedure: a query, not a procedure's call.</summary>
    public bool IsQuery { get; init; }

    /// <summary>It raised an error nothing caught, or was cancelled.</summary>
    public bool Failed => Result is not null && !Result.Equals("OK", StringComparison.OrdinalIgnoreCase);

    /// <summary>A statement a procedure ran; <see cref="ObjectName"/> is that procedure.</summary>
    public bool IsStatement => EventName.Equals(StatementCompleted, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Procedure column: its name, (T-SQL) or (statement).</summary>
    public string? ProcedureText => IsQuery ? CallNesting.Query : IsStatement ? CallNesting.Statement : ObjectName;

    /// <summary>The Parameters / SQL column: the values, or the query and its values; as captured when it can't be parsed.</summary>
    public string ParametersText => Text?.Line ?? SqlPreview.Line(Statement);

    /// <summary>
    /// The duration as XE reports it, in microseconds (#238); 0 when it wasn't read, as for an event
    /// made in a test, and <see cref="DurationMs"/> stands in. Spans are worked out from it: in
    /// whole milliseconds, a call's start could be read up to a millisecond late.
    /// </summary>
    public long DurationUs { get; init; }

    /// <summary>When the call began: its completion less its duration.</summary>
    public DateTime StartTime => EventTime - TimeSpan.FromMicroseconds(DurationUs > 0 ? DurationUs : DurationMs * 1000);

    /// <summary>
    /// Stable identity for de-duplicating events across ring-buffer polls. The ring
    /// buffer is a rolling snapshot, so each poll re-returns events already seen.
    /// </summary>
    public string DedupKey => ActivityId is { Length: > 0 }
        ? $"{EventName}|{ActivityId}"
        : $"{EventName}|{EventTime.Ticks}|{SessionId}|{DurationMs}|{Statement?.Length ?? 0}";

    /// <summary>
    /// True when this event represents a stored procedure. <c>rpc_completed</c> always is;
    /// <c>module_end</c> and <c>sp_statement_completed</c> also fire for functions and triggers, which
    /// this feature excludes.
    /// An event with no captured object_type is kept rather than guessed away. SQL Server 2017-2025
    /// write it as an ansi_string padded to two characters, "P " (#238: untrimmed, every module_end
    /// was dropped where the server took no object_type predicate).
    /// </summary>
    public bool IsStoredProcedure =>
        !(EventName.Equals(Module, StringComparison.OrdinalIgnoreCase) || IsStatement)
        || ObjectType is null
        || ObjectType.Trim() is "P" or "PC" or "RF" or "8272";
}

/// <summary>
/// What called a captured call, and how deep it ran (#238), worked out by
/// <see cref="TraceCalls"/>.
/// </summary>
/// <param name="CalledBy">The calling procedure's name; <see cref="Client"/> for a call the client
/// made; null when the caller isn't known.</param>
/// <param name="Level">1 for a call the client made, 2 for a procedure that one called, and so on,
/// counting the callers captured (a call whose caller isn't known is 1); null when the call can't
/// be tied to its request.</param>
public readonly record struct CallNesting(string? CalledBy, int? Level)
{
    /// <summary>Called by for a call the client made.</summary>
    public const string Client = "(client)";

    /// <summary>Called by for a procedure that SQL sent as text ran, and that row's own name (#308).</summary>
    public const string Query = "(T-SQL)";

    /// <summary>The name of the row of a statement a procedure ran (#308).</summary>
    public const string Statement = "(statement)";

    /// <summary>A call another procedure made, or a statement in one: its time is in its caller's too.</summary>
    public bool IsNested => Level > 1;
}

/// <summary>A procedure's totals since its plan was cached (sys.dm_exec_procedure_stats), for Export for AI.</summary>
public record SpAggregateRow(
    string    DatabaseName,
    string    SchemaName,
    string    ProcedureName,
    long      ExecCount,        
    double    AvgDurationMs,
    double    MaxDurationMs,
    double    TotalDurationMs,
    double    AvgCpuMs,
    long      AvgLogicalReads,
    long      TotalLogicalReads,
    DateTime? LastExecutionTime)
{
    public string FullName => string.IsNullOrEmpty(SchemaName)
        ? ProcedureName
        : $"{SchemaName}.{ProcedureName}";
}

/// <summary>The trace, as of its last poll.</summary>
/// <param name="EventsCaptured">The events read since it started.</param>
/// <param name="EventsMissed">Those the server captured that were never read (#308): they left its
/// buffer before a poll came, or the buffer was too long to be read whole.</param>
public record TraceSessionStatus(
    bool      IsRunning,
    string    SessionName,
    long      EventsCaptured,
    long      EventsMissed)
{
    public static TraceSessionStatus Stopped(string sessionName) =>
        new(false, sessionName, 0, 0);
}

// ── Ring-buffer target parse result ───────────────────────────────────

/// <summary>
/// One read of the XE ring_buffer target: the events it held plus the target's own
/// health counters. The buffer discards its oldest events silently under a burst, and the UI must
/// say so rather than imply the server was quiet. <c>DroppedCount</c> stays 0 then (seen on SQL
/// Server 2017-2025), so what was missed is told from <c>TotalEventsProcessed</c>.
/// </summary>
public record SpTraceTargetSnapshot(
    IReadOnlyList<SpTraceEvent> Events,
    long                        TotalEventsProcessed,
    long                        DroppedCount,
    bool                        Truncated)
{
    public static SpTraceTargetSnapshot Empty { get; } = new([], 0, 0, false);

    /// <summary>How many events a trace never read, that has read this many of them.</summary>
    public long Missed(long read) => Math.Max(0, TotalEventsProcessed - read) + DroppedCount;
}
