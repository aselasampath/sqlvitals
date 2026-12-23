using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// Owns the lifecycle of the live stored-procedure trace: picks a capture mode, creates
/// and drops the Extended Events session, and polls whichever source is active.
/// </summary>
/// <remarks>
/// Stateful by design — it holds the ring-buffer de-duplication window and the previous
/// procedure-stats snapshot across polls. One instance lives for the app session, created
/// by <see cref="WaitStatsRepository"/>.
/// </remarks>
[SuppressMessage("Design", "CA1001", Justification = "_gate never creates a wait handle, so there is nothing to dispose")]
public partial class SpTraceRepository(SqlTarget target, ServerCapabilitiesCache? capabilities = null)
    : BaseRepository(target, capabilities), ISpTraceRepository
{
    /// <summary>
    /// Upper bound on remembered ring-buffer event keys. The buffer holds at most
    /// max_events_limit events, so a window this size covers many polls' worth of overlap.
    /// </summary>
    private const int DedupWindowSize = 20_000;

    // The configured name, and this instance's own session: named after the process that made it, so
    // two running copies never share one and a leftover can be told from one in use (#288).
    private readonly string _baseName    = SanitiseIdentifier(target.TraceSessionName);
    private readonly string _sessionName = TraceSessionName.New(SanitiseIdentifier(target.TraceSessionName));

    // Start/Stop can race a poll tick from the UI timer; serialise all server interaction.
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly HashSet<string> _seenEventKeys = [];
    private readonly Queue<string>   _seenEventOrder = new();

    private Dictionary<ProcStatsKey, ProcStatsSnapshot> _previousStats = [];

    private bool      _isRunning;
    // Did we create it, or begin to? Only then may we drop it. A create cut short may still have
    // made it on the server. Read by StopTraceAsync before it has the gate, as _starting is.
    private volatile bool _sessionCreated;
    private volatile bool _starting;
    private bool      _isAzureSqlDb;
    private TraceMode _mode = TraceMode.DmvFallback;
    private string?   _modeReason;
    private long      _eventsCaptured;
    private long      _eventsDropped;
    private bool      _targetTruncated;

    // ── Lifecycle ────────────────────────────────────────────────────────

    public async Task<TraceSessionStatus> StartTraceAsync(SpTraceOptions options, CancellationToken cancellationToken = default)
    {
        _starting = true;
        var entered = false;
        try
        {
            await _gate.WaitAsync(cancellationToken);
            entered = true;
            ResetState();

            using var conn = CreateConnection();

            _isAzureSqlDb = (await CapabilitiesAsync(cancellationToken)).IsAzureSqlDatabase;

            if (!await CanCreateEventSessionAsync(conn, cancellationToken: cancellationToken))
            {
                _mode = TraceMode.DmvFallback;
                _modeReason = _isAzureSqlDb
                    ? "Login lacks ALTER ANY DATABASE EVENT SESSION — showing per-procedure aggregates from DMV counters instead of individual calls."
                    : "Login lacks ALTER ANY EVENT SESSION — showing per-procedure aggregates from DMV counters instead of individual calls.";
            }
            else
            {
                TraceSessionName.Use(_sessionName);
                _sessionCreated = true;
                try
                {
                    await CreateAndStartSessionAsync(conn, options, cancellationToken: cancellationToken);
                    _mode = TraceMode.ExtendedEvents;
                    _modeReason = null;
                }
                catch (WaitStatsException ex)
                {
                    // Permission probes can pass and the DDL still fail — a policy, a
                    // read-only replica, or a build that rejects one of the events.
                    _mode = TraceMode.DmvFallback;
                    _modeReason = $"Could not create the event session ({ex.InnerException?.Message ?? ex.Message}) — falling back to DMV counters.";
                    await DropFailedSessionAsync(conn, cancellationToken);
                }
            }

            // Seed the DMV baseline in both modes so the aggregate view has something to
            // measure against on the next poll, and works as a cross-check alongside XE.
            _previousStats = await ReadProcedureStatsAsync(conn, options.CurrentDatabaseOnly, cancellationToken: cancellationToken);

            _isRunning = true;
            return BuildStatus();
        }
        finally
        {
            _starting = false;
            if (entered) _gate.Release();
        }
    }

    public async Task<TraceSessionStatus> StopTraceAsync(CancellationToken cancellationToken = default)
    {
        // Nothing to drop: no wait for a poll in flight, so exiting is as quick as it can be.
        if (!_sessionCreated && !_starting)
        {
            _isRunning = false;
            return BuildStatus();
        }

        // Bounded wait rather than an open-ended one: a poll in flight holds the gate for a
        // full server round trip, and on app shutdown there is a hard deadline. Dropping
        // opens its own connection, so going ahead without the gate is safe — the worst
        // case is a poll reading a session that is about to disappear, which it tolerates. Short of
        // the 2 s that Windows signing out leaves (#288).
        var acquired = await _gate.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
        try
        {
            _isRunning = false;
            if (_sessionCreated)
            {
                // Without the gate, a start may be about to create the session: this drop can come
                // too early, so it stays to be dropped by the call that follows the start.
                var startRuns = !acquired && _starting;
                try
                {
                    using var conn = CreateConnection();
                    await DropSessionAsync(conn, _sessionName, cancellationToken);
                    if (!startRuns)
                        _sessionCreated = false;
                }
                finally
                {
                    // Dropped or not, no trace uses it now: one that couldn't be dropped is a
                    // leftover, which the next connection to this server drops (#288).
                    if (!startRuns)
                        TraceSessionName.Release(_sessionName);
                }
            }

            return BuildStatus();
        }
        finally
        {
            if (acquired) _gate.Release();
        }
    }

    public async Task<TraceSessionStatus> GetTraceStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning || _mode != TraceMode.ExtendedEvents)
            return BuildStatus();

        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var conn = CreateConnection();
            var snapshot = SpTraceXmlParser.Parse(await ReadRingBufferXmlAsync(conn, cancellationToken: cancellationToken));
            _eventsDropped   = snapshot.DroppedCount;
            _targetTruncated = snapshot.Truncated;
            return BuildStatus();
        }
        catch (WaitStatsException)
        {
            return BuildStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> DropLeftoverTracesAsync(CancellationToken cancellationToken = default)
    {
        _isAzureSqlDb = (await CapabilitiesAsync(cancellationToken)).IsAzureSqlDatabase;

        using var conn = CreateConnection();
        var sql  = SqlScripts.Get("SpTrace/OwnSessions").Replace("/*CATALOG*/", SessionCatalog);
        var rows = await Q(conn, sql, cancellationToken, new { prefix = TraceSessionName.Prefix(_baseName) });

        var dropped = 0;
        WaitStatsException? failed = null;
        foreach (var row in rows)
        {
            var name = (string)row.Name;
            if (!TraceSessionName.IsLeftover(name, _baseName))
                continue;
            try
            {
                await DropSessionAsync(conn, name, cancellationToken);
                dropped++;
            }
            catch (WaitStatsException ex)
            {
                failed ??= ex;   // the others go all the same
            }
        }
        return failed is null ? dropped : throw failed;
    }

    // ── Polling ──────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SpTraceEvent>> PollTraceEventsAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning || _mode != TraceMode.ExtendedEvents) return [];

        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var conn = CreateConnection();
            var snapshot = SpTraceXmlParser.Parse(await ReadRingBufferXmlAsync(conn, cancellationToken: cancellationToken));

            _eventsDropped   = snapshot.DroppedCount;
            _targetTruncated = snapshot.Truncated;

            // The ring buffer is a rolling snapshot, so every poll re-returns events the
            // previous polls already delivered. Emit only keys not seen before.
            var fresh = new List<SpTraceEvent>();
            foreach (var ev in snapshot.Events)
            {
                // When the server would not take the object_type predicate, module_end is
                // also carrying functions and triggers. Drop them here.
                if (!ev.IsStoredProcedure) continue;
                if (!MarkSeen(ev.DedupKey)) continue;
                _ = ev.Text;   // parsed here, off the window's thread (#308)
                fresh.Add(ev);
            }

            _eventsCaptured += fresh.Count;
            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SpAggregateRow>> PollProcedureStatsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var conn = CreateConnection();
            var current = await ReadProcedureStatsAsync(conn, currentDatabaseOnly: true, cancellationToken: cancellationToken);
            var rows    = ProcedureStatsDelta.Compute(_previousStats, current);
            _previousStats = current;
            return rows;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SpAggregateRow>> GetProcedureStatsTotalsAsync(int topN = 25, CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var snapshot = await ReadProcedureStatsAsync(conn, currentDatabaseOnly: true, cancellationToken: cancellationToken);

        return snapshot.Values
            .Where(s => s.ExecutionCount > 0)
            .Select(s => new SpAggregateRow(
                DatabaseName:      s.DatabaseName,
                SchemaName:        s.SchemaName,
                ProcedureName:     s.ProcedureName,
                ExecCount:         s.ExecutionCount,
                AvgDurationMs:     s.TotalElapsedTimeUs / 1000.0 / s.ExecutionCount,
                MaxDurationMs:     s.MaxElapsedTimeUs / 1000.0,
                TotalDurationMs:   s.TotalElapsedTimeUs / 1000.0,
                AvgCpuMs:          s.TotalWorkerTimeUs / 1000.0 / s.ExecutionCount,
                AvgLogicalReads:   s.TotalLogicalReads / s.ExecutionCount,
                TotalLogicalReads: s.TotalLogicalReads,
                LastExecutionTime: s.LastExecutionTime))
            .OrderByDescending(r => r.TotalDurationMs)
            .Take(Math.Max(1, topN))
            .ToList();
    }

    // ── Permission probe ─────────────────────────────────────────────────

    private async Task<bool> CanCreateEventSessionAsync(System.Data.IDbConnection conn, CancellationToken cancellationToken)
    {
        var sql = _isAzureSqlDb
            ? SqlScripts.Get("SpTrace/CanCreateSessionInDatabase")
            : SqlScripts.Get("SpTrace/CanCreateSessionOnServer");

        try
        {
            var row = await QFirst(conn, sql, cancellationToken);
            return row is not null && Convert.ToInt32(row.HasPerm) == 1;
        }
        catch (WaitStatsException)
        {
            return false;
        }
    }

    // ── Event session DDL ────────────────────────────────────────────────

    private async Task CreateAndStartSessionAsync(System.Data.IDbConnection conn, SpTraceOptions options, CancellationToken cancellationToken)
    {
        // This instance's own session, if its last stop couldn't drop it; and the one named without
        // an owner, which versions before 0.96.1 made and may have left behind.
        await DropSessionAsync(conn, _sessionName, cancellationToken);
        await DropSessionAsync(conn, _baseName, cancellationToken);

        var scope        = _isAzureSqlDb ? "DATABASE" : "SERVER";
        var minDurationUs = Math.Max(0, options.MinDurationMs) * 1000L;
        var maxMemoryKb   = Math.Clamp(options.MaxRingBufferKb, 512, 32_768);
        var maxEvents     = Math.Clamp(options.MaxEventsLimit, 100, 10_000);

        // A database-scoped session is already confined to one database, so the predicate
        // is only needed for the server-scoped case.
        var dbPredicate = !_isAzureSqlDb && options.CurrentDatabaseOnly
            ? " AND sqlserver.database_id = DB_ID()"
            : string.Empty;

        // DB_ID() cannot appear inside an event predicate, so resolve it first.
        if (dbPredicate.Length > 0)
        {
            var dbIdRow = await QFirst(conn, SqlScripts.Get("SpTrace/DatabaseId"), cancellationToken);
            var dbId = dbIdRow is null ? 0 : Convert.ToInt32(dbIdRow.DbId);
            dbPredicate = dbId > 0 ? $" AND sqlserver.database_id = {dbId}" : string.Empty;
        }

        const string actions =
            "sqlserver.session_id, sqlserver.database_name, sqlserver.username, " +
            "sqlserver.client_app_name, sqlserver.client_hostname";

        // module_end fires for every module type — functions and triggers on a busy OLTP
        // server would swamp the buffer, so restrict it to stored procedures ("P ", or "PC" for a
        // CLR one). A batch is captured for the EXEC it holds, which has the call's CPU, reads and
        // result (#308). SQL Server 2017-2025 take both filters. A build that refuses object_type's
        // gets a session without it, and the app drops the rest itself: that costs bandwidth, not
        // correctness. One that refuses batch_text's gets no batches: every query the database runs
        // would push the calls out of the buffer before they are read.
        string BuildDdl(bool filterModules, bool withBatches)
        {
            var filters         = $"duration >= {minDurationUs}{dbPredicate}";
            var modulePredicate = filterModules ? $"{filters} AND sqlserver.like_i_sql_ansi_string(object_type, 'P%')" : filters;
            var batchPredicate  = $"{filters} AND sqlserver.like_i_sql_unicode_string(batch_text, N'%EXEC%')";

            var ddl = SqlScripts.Get("SpTrace/CreateSession");
            return (withBatches ? ddl : WithoutBatches(ddl))
                .Replace("/*SESSION*/", _sessionName)
                .Replace("/*SCOPE*/", scope)
                .Replace("/*ACTIONS*/", actions)
                .Replace("/*RPC_PREDICATE*/", filters)
                .Replace("/*BATCH_PREDICATE*/", batchPredicate)
                .Replace("/*ERROR_PREDICATE*/", $"severity > 10{dbPredicate}")
                .Replace("/*MODULE_PREDICATE*/", modulePredicate)
                .Replace("/*MAX_MEMORY_KB*/", maxMemoryKb.ToString(CultureInfo.InvariantCulture))
                .Replace("/*MAX_EVENTS*/", maxEvents.ToString(CultureInfo.InvariantCulture));
        }

        (bool FilterModules, bool WithBatches)[] attempts = [(true, true), (false, true), (true, false), (false, false)];
        for (var i = 0; i < attempts.Length; i++)
        {
            try
            {
                await Exec(conn, BuildDdl(attempts[i].FilterModules, attempts[i].WithBatches), cancellationToken);
                break;
            }
            catch (WaitStatsException) when (i < attempts.Length - 1)
            {
                // A failed CREATE leaves nothing behind, but drop defensively in case the
                // statement partially applied before erroring.
                await DropSessionAsync(conn, _sessionName, cancellationToken);
            }
        }

        await Exec(conn, SqlScripts.Get("SpTrace/StartSession").Replace("/*SESSION*/", _sessionName).Replace("/*SCOPE*/", scope), cancellationToken);
    }

    /// <summary>The session's DDL without its sql_batch_completed event.</summary>
    internal static string WithoutBatches(string ddl)
    {
        var from = ddl.IndexOf("ADD EVENT sqlserver.sql_batch_completed", StringComparison.Ordinal);
        return ddl.Remove(from, ddl.IndexOf("ADD EVENT", from + 1, StringComparison.Ordinal) - from);
    }

    // The session was refused: whatever was made of it goes now. If that fails too, StopTraceAsync tries again.
    private async Task DropFailedSessionAsync(System.Data.IDbConnection conn, CancellationToken cancellationToken)
    {
        try
        {
            await DropSessionAsync(conn, _sessionName, cancellationToken);
            _sessionCreated = false;
            TraceSessionName.Release(_sessionName);
        }
        catch (WaitStatsException) { /* _sessionCreated stays set */ }
    }

    private string SessionCatalog => _isAzureSqlDb ? "sys.database_event_sessions" : "sys.server_event_sessions";

    // The name goes into the statement: it is the configured one, sanitised, or one TraceSessionName made or read.
    private async Task DropSessionAsync(System.Data.IDbConnection conn, string name, CancellationToken cancellationToken)
    {
        var scope = _isAzureSqlDb ? "DATABASE" : "SERVER";

        // DROP EVENT SESSION has no IF EXISTS form, hence the catalog guard.
        var sql = SqlScripts.Get("SpTrace/DropSession")
            .Replace("/*CATALOG*/", SessionCatalog).Replace("/*SESSION*/", name).Replace("/*SCOPE*/", scope);
        await Exec(conn, sql, cancellationToken, new { name });
    }

    private async Task<string?> ReadRingBufferXmlAsync(System.Data.IDbConnection conn, CancellationToken cancellationToken)
    {
        var sessions = _isAzureSqlDb ? "sys.dm_xe_database_sessions"        : "sys.dm_xe_sessions";
        var targets  = _isAzureSqlDb ? "sys.dm_xe_database_session_targets" : "sys.dm_xe_session_targets";

        var sql = SqlScripts.Get("SpTrace/RingBuffer").Replace("/*SESSIONS*/", sessions).Replace("/*TARGETS*/", targets);
        var row = await QFirst(conn, sql, cancellationToken, new { name = _sessionName });

        return row?.TargetData is null or DBNull ? null : (string)row.TargetData;
    }

    // ── Procedure stats snapshot ─────────────────────────────────────────

    private async Task<Dictionary<ProcStatsKey, ProcStatsSnapshot>> ReadProcedureStatsAsync(
        System.Data.IDbConnection conn, bool currentDatabaseOnly, CancellationToken cancellationToken)
    {
        var dbFilter = currentDatabaseOnly ? "WHERE ps.database_id = DB_ID()" : "";

        var sql = SqlScripts.Get("SpTrace/ProcedureStats").Replace("/*DB_FILTER*/", dbFilter);

        var rows = await Q(conn, sql, cancellationToken);
        var result = new Dictionary<ProcStatsKey, ProcStatsSnapshot>();

        foreach (var r in rows)
        {
            var key = new ProcStatsKey(
                Convert.ToInt32(r.DatabaseId),
                Convert.ToInt32(r.ObjectId),
                Convert.ToDateTime(r.CachedTime));

            // A procedure dropped since it was cached leaves an unresolvable name.
            var procName = (string)r.ProcedureName;
            if (string.IsNullOrEmpty(procName)) continue;

            result[key] = new ProcStatsSnapshot(
                key,
                (string)r.DatabaseName,
                (string)r.SchemaName,
                procName,
                Convert.ToInt64(r.ExecutionCount),
                Convert.ToInt64(r.TotalWorkerTimeUs),
                Convert.ToInt64(r.TotalElapsedTimeUs),
                Convert.ToInt64(r.MaxElapsedTimeUs),
                Convert.ToInt64(r.TotalLogicalReads),
                Convert.ToInt64(r.TotalLogicalWrites),
                Convert.ToInt64(r.TotalPhysicalReads),
                r.LastExecutionTime is DBNull ? null : Convert.ToDateTime(r.LastExecutionTime));
        }

        return result;
    }

    // ── State helpers ────────────────────────────────────────────────────

    private void ResetState()
    {
        _seenEventKeys.Clear();
        _seenEventOrder.Clear();
        _previousStats   = [];
        _eventsCaptured  = 0;
        _eventsDropped   = 0;
        _targetTruncated = false;
    }

    /// <summary>Records a key, returning true when it had not been seen before.</summary>
    private bool MarkSeen(string key)
    {
        if (!_seenEventKeys.Add(key)) return false;

        _seenEventOrder.Enqueue(key);
        while (_seenEventOrder.Count > DedupWindowSize)
            _seenEventKeys.Remove(_seenEventOrder.Dequeue());

        return true;
    }

    private TraceSessionStatus BuildStatus() => new(
        _isRunning, _mode, _sessionName, _modeReason,
        _eventsCaptured, _eventsDropped, _targetTruncated);

    /// <summary>
    /// Reduces a configured session name to identifier characters. The name is
    /// interpolated into DDL, where it cannot be passed as a parameter.
    /// </summary>
    internal static string SanitiseIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return SqlTarget.DefaultTraceSessionName;

        var cleaned = IdentifierPattern().Replace(name.Trim(), "");
        return cleaned.Length == 0 ? SqlTarget.DefaultTraceSessionName : cleaned;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_]", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}
