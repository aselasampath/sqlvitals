using System.Globalization;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Engine.Repositories;

/// <summary>What the capture's events are narrowed by on the server, besides duration and database.</summary>
[Flags]
public enum TraceFilters
{
    None = 0,

    /// <summary>module_end to stored procedures: it fires for functions and triggers too.</summary>
    ModuleType = 1,

    /// <summary>sql_batch_completed to batches that hold EXEC, while T-SQL isn't captured.</summary>
    BatchText = 2,

    /// <summary>rpc_completed to procedure calls, or to queries, when only one of them is captured.</summary>
    RpcName = 4,

    /// <summary>sp_statement_completed to statements in stored procedures.</summary>
    StatementType = 8,

    All = ModuleType | BatchText | RpcName | StatementType,
}

/// <summary>
/// The capture's CREATE EVENT SESSION (#308): only the events of what was ticked, each narrowed on
/// the server, so nothing else fills the buffer. SQL Server 2017-2025 take every filter. A build
/// that refuses one gets a session without it, and the app drops the rest itself
/// (<see cref="TraceCalls"/>): that costs bandwidth, not correctness. Without the batches' filter,
/// though, there are no batches: every query the database runs would push the calls out of the
/// buffer before they are read.
/// <para>Pure and static, so it is unit-testable without a server.</para>
/// </summary>
internal static class TraceSessionSql
{
    private const string Actions =
        "sqlserver.session_id, sqlserver.database_name, sqlserver.username, sqlserver.client_app_name, sqlserver.client_hostname";

    /// <summary>What to try, in order: every filter, then without each one, then without any.</summary>
    public static IReadOnlyList<TraceFilters> Attempts(SpTraceOptions options)
    {
        var used = new List<TraceFilters>();
        if (options.Procedures)
            used.Add(TraceFilters.ModuleType);
        if (options.Procedures && !options.Queries)
            used.Add(TraceFilters.BatchText);
        if (options.Procedures != options.Queries)
            used.Add(TraceFilters.RpcName);
        if (options.Statements)
            used.Add(TraceFilters.StatementType);
        var attempts = new List<TraceFilters> { TraceFilters.All };
        attempts.AddRange(used.Select(f => TraceFilters.All & ~f));
        // Both look into a text, with the same comparison.
        if (used.Contains(TraceFilters.BatchText))
            attempts.Add(TraceFilters.All & ~(TraceFilters.BatchText | TraceFilters.RpcName));
        attempts.Add(TraceFilters.None);
        return attempts;
    }

    /// <param name="databasePredicate">" AND sqlserver.database_id = 5", or empty for every database.</param>
    public static string Create(string session, string scope, string databasePredicate, SpTraceOptions options, TraceFilters filters)
    {
        var slow = $"duration >= {(Math.Max(0, options.MinDurationMs) * 1000L).ToString(CultureInfo.InvariantCulture)}{databasePredicate}";
        string With(TraceFilters filter, string predicate) => filters.HasFlag(filter) ? $"{slow} AND {predicate}" : slow;

        var ddl = SqlScripts.Get("SpTrace/CreateSession");
        if (!options.Procedures && !options.Queries)
            ddl = Without(ddl, SpTraceEvent.Rpc);
        if (!options.Procedures)
            ddl = Without(ddl, SpTraceEvent.Module);
        if (!options.Queries && (!options.Procedures || !filters.HasFlag(TraceFilters.BatchText)))
            ddl = Without(ddl, SpTraceEvent.Batch);
        if (!options.Statements)
            ddl = Without(ddl, SpTraceEvent.StatementCompleted);

        return ddl
            .Replace("/*SESSION*/", session)
            .Replace("/*SCOPE*/", scope)
            .Replace("/*ACTIONS*/", Actions)
            .Replace("/*RPC_PREDICATE*/", options.Procedures && options.Queries ? slow : With(TraceFilters.RpcName, options.Procedures ? ProcedureCalls : Queries))
            .Replace("/*BATCH_PREDICATE*/", options.Queries ? slow : With(TraceFilters.BatchText, "sqlserver.like_i_sql_unicode_string(batch_text, N'%EXEC%')"))
            // "P ", or "PC" for a CLR one.
            .Replace("/*MODULE_PREDICATE*/", With(TraceFilters.ModuleType, "sqlserver.like_i_sql_ansi_string(object_type, 'P%')"))
            // The same thing is a number here: 'P' is refused.
            .Replace("/*STATEMENT_PREDICATE*/", With(TraceFilters.StatementType, "object_type = 8272"))
            .Replace("/*ERROR_PREDICATE*/", $"severity > 10{databasePredicate}")
            .Replace("/*MAX_MEMORY_KB*/", Math.Clamp(options.MaxRingBufferKb, 512, 32_768).ToString(CultureInfo.InvariantCulture))
            .Replace("/*MAX_EVENTS*/", Math.Clamp(options.MaxEventsLimit, 100, 10_000).ToString(CultureInfo.InvariantCulture));
    }

    // Not a query sent through sp_executesql or its like, unless that calls a procedure itself, as EF
    // Core and Dapper do: exec sp_executesql N'EXEC dbo.usp_X @p0'. sp_execute has only a handle, so what
    // it runs can't be told here, and a driver that prepares its queries sends one for each: letting
    // them all in would push the calls out of the buffer. T-SQL captures them.
    private static string ProcedureCalls { get; } =
        $"(({string.Join(" AND ", CallTextReader.QueryRunners.Order(StringComparer.Ordinal).Select(name => $"object_name <> N'{name}'"))})" +
        string.Concat(((string[])["sp_executesql", "sp_prepexec", "sp_cursoropen", "sp_cursorprepexec"])
            .Select(name => $" OR sqlserver.like_i_sql_unicode_string(statement, N'%{name}%EXEC%')")) + ")";

    private static string Queries { get; } =
        $"({string.Join(" OR ", CallTextReader.QueryRunners.Order(StringComparer.Ordinal).Select(name => $"object_name = N'{name}'"))})";

    // The DDL without one of its events; never the last, error_reported, which has no comma after it.
    private static string Without(string ddl, string eventName)
    {
        var from = ddl.IndexOf($"ADD EVENT sqlserver.{eventName} ", StringComparison.Ordinal);
        return ddl.Remove(from, ddl.IndexOf("ADD EVENT", from + 1, StringComparison.Ordinal) - from);
    }
}
