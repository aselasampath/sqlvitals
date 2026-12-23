using System.Data;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Tests.Repositories;

/// <summary>
/// Profiler's event session, without a server (#288): what is created is dropped, whatever the order
/// the start and the stop finish in, and what was left behind goes without one failure keeping the rest.
/// </summary>
public class SpTraceSessionTests
{
    private const string Create = "CREATE EVENT SESSION", Drop = "DROP EVENT SESSION";

    private static DataTable? Answer(string sql, params string[] sessions) =>
        sql.Contains("AlterAny", StringComparison.Ordinal) ? Permissions(1)
        : sql.Contains("SERVERPROPERTY('EngineEdition')", StringComparison.OrdinalIgnoreCase)
            ? RecordingConnection.Row(("Edition", 3), ("ProductVersion", "16.0.4135.4"))
        : sql.Contains("@prefix", StringComparison.Ordinal) ? RecordingConnection.Column("Name", sessions)
        : null;

    // SQL Server 2022's answer: every permission, or all but the one to drop.
    private static DataTable Permissions(int drop) => RecordingConnection.Row(
        ("Edition", 3), ("LoginName", "app"), ("UserName", "app"), ("DatabaseName", "SalesDb"), ("LoginIsOwn", 1), ("AlterAny", 0),
        ("CreateAny", 1), ("EnableAny", 1), ("DisableAny", 1), ("DropAny", drop), ("ViewState", 0), ("ViewPerformanceState", 1));

    private static SpTraceRepository Repository(RecordingConnection conn) =>
        new(new SqlTarget("Server=sql01")) { Connect = () => conn };

    private static int Count(RecordingConnection conn, string statement, string session) =>
        conn.Commands.Count(c => c.Sql.Contains($"{statement} [{session}]", StringComparison.Ordinal));

    [Fact]
    public async Task Stop_DropsWhatStartCreated_AndWithNothingCreatedAsksNothing()
    {
        var conn = new RecordingConnection { Answer = sql => Answer(sql) };
        var repo = Repository(conn);

        Assert.False((await repo.StopTraceAsync()).IsRunning);
        Assert.Empty(conn.Commands);

        var started = await repo.StartTraceAsync(SpTraceOptions.Default);
        Assert.True(started.IsRunning);
        Assert.False(TraceSessionName.IsLeftover(started.SessionName, SqlTarget.DefaultTraceSessionName));

        conn.Commands.Clear();
        Assert.False((await repo.StopTraceAsync()).IsRunning);
        Assert.Equal(1, Count(conn, Drop, started.SessionName));
        await repo.StopTraceAsync();
        Assert.Equal(1, Count(conn, Drop, started.SessionName));
    }

    // Code review: the stop gave up waiting for the start, dropped nothing, and forgot the session.
    [Fact]
    public async Task AStopThatOvertakesAStart_LeavesTheSessionToTheNextStop()
    {
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new RecordingConnection { Answer = sql => Answer(sql), Waits = (Create, created.Task) };
        var repo = Repository(conn);

        var starting = repo.StartTraceAsync(SpTraceOptions.Default);
        await repo.StopTraceAsync();            // waits a second for the start, then goes ahead
        Assert.False(starting.IsCompleted);
        created.SetResult();
        var started = await starting;

        conn.Commands.Clear();
        await repo.StopTraceAsync();
        Assert.Equal(1, Count(conn, Drop, started.SessionName));
    }

    [Fact]
    public async Task ASessionThatCantBeDropped_IsSaid_AndIsALeftover()
    {
        var refuse = false;
        var good = new RecordingConnection { Answer = sql => Answer(sql) };
        var bad  = new RecordingConnection { Fails = (Drop, new InvalidOperationException("Timeout expired.")) };
        var repo = new SpTraceRepository(new SqlTarget("Server=sql01")) { Connect = () => refuse ? bad : good };
        var started = await repo.StartTraceAsync(SpTraceOptions.Default);

        refuse = true;
        await Assert.ThrowsAsync<WaitStatsException>(() => repo.StopTraceAsync());
        Assert.True(TraceSessionName.IsLeftover(started.SessionName, SqlTarget.DefaultTraceSessionName));

        refuse = false;
        await repo.StopTraceAsync();   // asked again, it tries again
        Assert.Equal(1, good.Commands.Count(c => c.Sql.Contains("DROP EVENT SESSION [" + started.SessionName, StringComparison.Ordinal)) - DropsBeforeCreate);
    }

    // A start drops its own name before it creates it.
    private const int DropsBeforeCreate = 1;

    // Code review: the first that failed kept the others on the server.
    [Fact]
    public async Task Leftovers_AreAllTried_WhenOneCantBeDropped()
    {
        const string Base = SqlTarget.DefaultTraceSessionName;
        var gone = TraceSessionName.Me with { ProcessId = int.MaxValue };
        string first = TraceSessionName.Format(Base, gone, 1), second = TraceSessionName.Format(Base, gone, 2);
        var conn = new RecordingConnection
        {
            Answer = sql => Answer(sql, first, Base + "_Mine", second),
            Fails  = ($"{Drop} [{first}]", new InvalidOperationException("Timeout expired.")),
        };

        await Assert.ThrowsAsync<WaitStatsException>(() => Repository(conn).DropLeftoverTracesAsync());

        Assert.Equal(1, Count(conn, Drop, first));
        Assert.Equal(1, Count(conn, Drop, second));
        Assert.Equal(0, Count(conn, Drop, Base + "_Mine"));
    }

    // A build that refuses one text filter keeps the other (#308): without batch_text's, every query
    // the database runs would push the calls out of the buffer, so it gets no batches instead.
    [Theory]
    [InlineData("like_i_sql_ansi_string", true)]
    [InlineData("like_i_sql_unicode_string", false)]
    public async Task ARefusedFilter_IsLeftOut_AndTheOthersKept(string refused, bool batches)
    {
        var conn = new RecordingConnection { Answer = sql => Answer(sql), Fails = (refused, new InvalidOperationException("The predicate source is invalid.")) };

        await Repository(conn).StartTraceAsync(SpTraceOptions.Default);

        var created = conn.Commands.Last(c => c.Sql.Contains(Create, StringComparison.Ordinal)).Sql;
        Assert.DoesNotContain(refused, created, StringComparison.Ordinal);
        Assert.Contains("sqlserver.rpc_completed", created, StringComparison.Ordinal);
        Assert.Contains("sqlserver.module_end", created, StringComparison.Ordinal);
        Assert.Contains("sqlserver.error_reported", created, StringComparison.Ordinal);
        Assert.Equal(batches, created.Contains("sql_batch_completed", StringComparison.Ordinal));
        Assert.Equal(batches, created.Contains("N'%EXEC%'", StringComparison.Ordinal));
        Assert.Equal(!batches, created.Contains("object_type, 'P%'", StringComparison.Ordinal));
        new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(new StringReader(created), out var errors);
        Assert.Empty(errors);
    }

    // Each attempt would wait as long again (#308).
    [Fact]
    public async Task AServerThatDoesntAnswer_IsAskedOnce()
    {
        var slow = new WaitStatsException("SpTraceRepository", "Start", new TimeoutException("Timeout expired."), new SqlFailure(SqlFailureKind.Timeout, SqlFailure.CommandTimeoutError));
        var conn = new RecordingConnection { Answer = sql => Answer(sql), Fails = (Create, slow) };

        await Assert.ThrowsAsync<WaitStatsException>(() => Repository(conn).StartTraceAsync(SpTraceOptions.Default));

        Assert.Equal(1, conn.Commands.Count(c => c.Sql.Contains(Create, StringComparison.Ordinal)));
    }

    // Only what was ticked is asked of the server, narrowed there (#308).
    [Theory]
    [InlineData(true, false, false, "rpc_completed sql_batch_completed module_end", "object_name <> N'sp_executesql'", "batch_text, N'%EXEC%'", "N'%sp_executesql%EXEC%'")]
    [InlineData(false, true, false, "rpc_completed sql_batch_completed", "object_name = N'sp_executesql'")]
    [InlineData(false, false, true, "sp_statement_completed", "object_type = 8272", "SET collect_object_name = 1")]
    [InlineData(true, true, false, "rpc_completed sql_batch_completed module_end")]
    [InlineData(true, true, true, "rpc_completed sql_batch_completed module_end sp_statement_completed", "object_type = 8272")]
    public void TheSession_HasTheEventsTicked_NarrowedOnTheServer(bool procedures, bool queries, bool statements, string events, params string[] filters)
    {
        var options = new SpTraceOptions(MinDurationMs: 50, Procedures: procedures, Queries: queries, Statements: statements);

        foreach (var attempt in TraceSessionSql.Attempts(options))
        {
            var sql = TraceSessionSql.Create("SqlVitals_SpTrace", "SERVER", " AND sqlserver.database_id = 5", options, attempt);

            new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(new StringReader(sql), out var errors);
            Assert.Empty(errors);
            Assert.DoesNotContain("/*", sql, StringComparison.Ordinal);
            var asked = System.Text.RegularExpressions.Regex.Matches(sql, @"ADD EVENT sqlserver\.(\w+)").Select(m => m.Groups[1].Value).ToList();
            if (attempt != TraceFilters.All)
                continue;
            Assert.Equal([.. events.Split(' ').Order(), SpTraceEvent.ErrorReported], [.. asked.SkipLast(1).Order(), asked[^1]]);
            Assert.All(filters, f => Assert.Contains(f, sql, StringComparison.Ordinal));
            Assert.Equal(asked.Count - 1, sql.Split("duration >= 50000 AND sqlserver.database_id = 5").Length - 1);
            Assert.Equal(procedures && !queries, sql.Contains("%EXEC%", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task WithoutThePermissionToDrop_NothingIsMadeOnTheServer()
    {
        var conn = new RecordingConnection { Answer = sql => sql.Contains("AlterAny", StringComparison.Ordinal) ? Permissions(0) : Answer(sql) };
        var repo = Repository(conn);

        var refused = await Assert.ThrowsAsync<TracePermissionException>(() => repo.StartTraceAsync(SpTraceOptions.Default));

        Assert.Equal("DROP ANY EVENT SESSION", Assert.Single(refused.Report.Missing).Permission);
        Assert.DoesNotContain(conn.Commands, c => c.Sql.Contains("EVENT SESSION [", StringComparison.Ordinal));
        Assert.False((await repo.StopTraceAsync()).IsRunning);
        Assert.Empty(await repo.PollTraceEventsAsync());
    }

    [Fact]
    public async Task ASessionTheServerRefuses_IsDropped_AndTheStartFails()
    {
        var conn = new RecordingConnection { Answer = sql => Answer(sql), Fails = ("STATE = START", new InvalidOperationException("Read-only.")) };
        var repo = Repository(conn);

        await Assert.ThrowsAsync<WaitStatsException>(() => repo.StartTraceAsync(SpTraceOptions.Default));

        Assert.Contains(Drop, conn.Commands[^1].Sql, StringComparison.Ordinal);
        Assert.False((await repo.GetTraceStatusAsync()).IsRunning);
    }

    private static DataTable Buffer(long processed, params int[] sequences) => RecordingConnection.Row(("TargetData",
        $"<RingBufferTarget truncated=\"0\" totalEventsProcessed=\"{processed}\" eventCount=\"{sequences.Length}\" droppedCount=\"0\">"
        + string.Concat(sequences.Select(i => $"<event name=\"rpc_completed\" timestamp=\"2026-12-23T10:00:00.000Z\"><data name=\"object_name\"><value>usp_{i}</value></data><action name=\"attach_activity_id\"><value>5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F-{i}</value></action></event>"))
        + "</RingBufferTarget>"));

    // droppedCount stays 0 when the buffer discards its oldest events: what was missed is what it
    // took in, less what was read. And one poll is one read of it (#308).
    [Fact]
    public async Task EventsTheBufferDiscardedUnread_AreCounted_AndAQuietTraceMissesNone()
    {
        var buffer = Buffer(3, 1, 2, 3);
        var conn = new RecordingConnection { Answer = sql => sql.Contains("target_data", StringComparison.Ordinal) ? buffer : Answer(sql) };
        var repo = Repository(conn);
        await repo.StartTraceAsync(SpTraceOptions.Default);
        async Task<(int Fresh, long Read, long Missed)> Poll()
        {
            var fresh = await repo.PollTraceEventsAsync();
            var status = await repo.GetTraceStatusAsync();
            return (fresh.Count, status.EventsCaptured, status.EventsMissed);
        }

        conn.Commands.Clear();
        Assert.Equal((3, 3, 0), await Poll());
        Assert.Single(conn.Commands);
        Assert.Equal((0, 3, 0), await Poll());   // nothing new

        buffer = Buffer(10, 8, 9, 10);           // 4 to 7 came and went
        Assert.Equal((3, 6, 4), await Poll());
        buffer = Buffer(11, 9, 10, 11);
        Assert.Equal((1, 7, 4), await Poll());

        await repo.StopTraceAsync();
        Assert.Equal(4, (await repo.GetTraceStatusAsync()).EventsMissed);   // said of what was captured
        await repo.StartTraceAsync(SpTraceOptions.Default);
        Assert.Equal(0, (await repo.GetTraceStatusAsync()).EventsMissed);
    }
}
