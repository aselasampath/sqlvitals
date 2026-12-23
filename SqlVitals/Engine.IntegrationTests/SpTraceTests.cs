using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>Profiler: an Extended Events session made, read and dropped on the server.</summary>
[Collection(SqlServerTestGroup.Name)]
public class SpTraceTests(SqlServerFixture server)
{
    // #288: what a copy that has gone left is dropped on the next connection; sessions that aren't
    // SqlVitals', or that a running copy or another PC made, stay.
    [SqlServerFact]
    [Covers(nameof(ISpTraceRepository.DropLeftoverTracesAsync))]
    public async Task ALeftoverSession_IsDropped_AndNoOther()
    {
        const string Base = SqlTarget.DefaultTraceSessionName;
        var me       = TraceSessionName.Me;
        var leftover = TraceSessionName.Format(Base, me with { ProcessId = int.MaxValue }, 1);
        var reused   = TraceSessionName.Format(Base, me with { Started = me.Started - 86_400 }, 1);
        string[] others =
        [
            "DbaOwnTrace",
            Base + "_Mine",
            TraceSessionName.Format(Base, me with { Machine = me.Machine == "00000000" ? "11111111" : "00000000", ProcessId = int.MaxValue }, 1),
        ];

        var running = server.NewRepository();
        var started = await running.StartTraceAsync(SpTraceOptions.Default);
        try
        {
            Assert.True(started.IsRunning);
            foreach (var name in (string[])[leftover, reused, .. others])
                await server.RunAsync($"CREATE EVENT SESSION [{name}] ON SERVER ADD EVENT sqlserver.rpc_completed ADD TARGET package0.ring_buffer; ALTER EVENT SESSION [{name}] ON SERVER STATE = START;");

            Assert.Equal(2, await server.NewRepository().DropLeftoverTracesAsync());

            var left = await server.DescribeAsync("SELECT name FROM sys.server_event_sessions");
            Assert.DoesNotContain(leftover, left, StringComparison.Ordinal);
            Assert.DoesNotContain(reused, left, StringComparison.Ordinal);
            Assert.Contains(started.SessionName, left, StringComparison.Ordinal);
            Assert.All(others, name => Assert.Contains(name, left, StringComparison.Ordinal));
            Assert.Equal(0, await server.NewRepository().DropLeftoverTracesAsync());
        }
        finally
        {
            await running.StopTraceAsync();
            foreach (var name in (string[])[leftover, reused, .. others])
                await server.RunAsync($"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{name}') DROP EVENT SESSION [{name}] ON SERVER;");
        }
        Assert.DoesNotContain(started.SessionName, await server.DescribeAsync("SELECT name FROM sys.server_event_sessions"), StringComparison.Ordinal);
    }

    [SqlServerFact]
    [Covers(nameof(ISpTraceRepository.StartTraceAsync), nameof(ISpTraceRepository.PollTraceEventsAsync),
            nameof(ISpTraceRepository.GetProcedureStatsTotalsAsync),
            nameof(ISpTraceRepository.GetTraceStatusAsync), nameof(ISpTraceRepository.StopTraceAsync))]
    public async Task Trace_CapturesTheProcedureCalls_ThenDropsItsSession()
    {
        var repo = server.NewRepository();

        var started = await repo.StartTraceAsync(SpTraceOptions.Default);
        try
        {
            Assert.True(started.IsRunning);

            await server.RunProceduresAsync(5);

            // The session hands events to its ring buffer within its 2-second dispatch latency.
            var events = new List<SpTraceEvent>();
            var clock = Stopwatch.StartNew();
            while (events.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                events.AddRange(await repo.PollTraceEventsAsync());
            }
            Assert.Contains(events, e => e.ObjectName is { } name && name.Contains("GetCustomerOrders", StringComparison.Ordinal));

            Assert.Contains(await repo.GetProcedureStatsTotalsAsync(), r => r.ProcedureName == "GetCustomerOrders");

            var status = await repo.GetTraceStatusAsync();
            Assert.True(status.IsRunning);
            Assert.True(status.EventsCaptured > 0);
            Assert.Equal(0, status.EventsMissed);
        }
        finally
        {
            Assert.False((await repo.StopTraceAsync()).IsRunning);
        }
    }

    [SqlServerFact]
    public async Task NestedCalls_SayWhatCalledThem_AndTheirLevel()
    {
        var repo = server.NewRepository();

        var started = await repo.StartTraceAsync(SpTraceOptions.Default);
        try
        {
            Assert.True(started.IsRunning);

            await server.RunNestedProceduresAsync();

            // The RPC ends last: once it is read, so are the calls it made.
            var events = new List<SpTraceEvent>();
            var clock = Stopwatch.StartNew();
            while (!events.Exists(IsOuterRpc) && clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                events.AddRange(await repo.PollTraceEventsAsync());
            }
            var rpc = events.Find(IsOuterRpc);
            Assert.True(rpc is not null, Describe(events));

            // The calls of that request, and what called each.
            var request = TraceCalls.ReadActivity(rpc.ActivityId)?.Request;
            Assert.True(request is not null, $"no activity id: {Describe(events)}");
            // The pool's sp_reset_connection comes in the same request, before the call: the client's too.
            var calls = events.Where(e => TraceCalls.ReadActivity(e.ActivityId)?.Request == request).ToList();
            Assert.All(calls, c => Assert.NotNull(TraceCalls.ReadActivity(c.ActivityId)?.Sequence));
            var rows = TraceCalls.Resolve(calls).Select(r => (r.Event.EventName, Name: Last(r.Event.ObjectName), CalledBy: Last(r.Nesting.CalledBy), r.Nesting.Level)).ToList();
            var described = string.Join(Environment.NewLine, rows) + Environment.NewLine + Describe(calls) + Environment.NewLine +
                await server.DescribeAsync(
                    "SELECT e.name, e.predicate FROM sys.server_event_session_events e " +
                    "JOIN sys.server_event_sessions s ON s.event_session_id = e.event_session_id WHERE s.name = N'" + started.SessionName + "'") +
                Environment.NewLine +
                await server.DescribeAsync("SELECT map_key, map_value FROM sys.dm_xe_map_values WHERE name = N'object_type' AND map_key IN (8272, 20816, 17232)") +
                Environment.NewLine +
                await server.DescribeAsync(
                    @"SELECT CAST(t.target_data AS xml).value('count(/RingBufferTarget/event[@name=""module_end""])', 'int') AS ModuleEnds, " +
                    @"CAST(t.target_data AS xml).value('(/RingBufferTarget/event[@name=""module_end""]/data[@name=""object_type""]/text)[1]', 'nvarchar(60)') AS ObjectTypeText, " +
                    @"CAST(CAST(t.target_data AS xml).query('(/RingBufferTarget/event[@name=""module_end""]/data[@name=""object_type""])[1]') AS nvarchar(max)) AS ObjectTypeXml " +
                    "FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address WHERE s.name = N'" + started.SessionName + "'");

            Assert.True(rows.Count(r => r.Name != "sp_reset_connection") == 5, described);
            Assert.All(rows.Where(r => r.Name == "sp_reset_connection"), r => Assert.True(r is { CalledBy: CallNesting.Client, Level: 1 }, described));
            Assert.True(rows.Count(r => r is { EventName: "rpc_completed", Name: "NestOuter", CalledBy: CallNesting.Client, Level: 1 }) == 1, described);
            Assert.True(rows.Count(r => r is { Name: "NestMiddle", CalledBy: "NestOuter", Level: 2 }) == 2, described);
            Assert.True(rows.Count(r => r is { Name: "NestInner", CalledBy: "NestMiddle", Level: 3 }) == 2, described);
        }
        finally
        {
            Assert.False((await repo.StopTraceAsync()).IsRunning);
        }

        static bool IsOuterRpc(SpTraceEvent e) => e.EventName == "rpc_completed" && Last(e.ObjectName) == "NestOuter";

        static string? Last(string? name) => name?[(name.LastIndexOf('.') + 1)..];

        static string Describe(IEnumerable<SpTraceEvent> events) => string.Join(Environment.NewLine,
            events.Select(e => $"{e.EventName} {e.ObjectName} {e.EventTime:HH:mm:ss.fffffff} {e.DurationUs} us {e.ActivityId}"));
    }

    // #308: every way an application calls a procedure is one row, with its real values, cost and result.
    [SqlServerFact]
    public async Task EachCall_IsOneRow_WithItsValuesItsCostAndItsResult()
    {
        const string App = "SqlVitals call tests";
        var repo = server.NewRepository();
        var started = await repo.StartTraceAsync(SpTraceOptions.Default);
        try
        {
            Assert.True(started.IsRunning);
            await server.RunCallsAsync(App);

            // The last call the workload makes, once read, says the others were too.
            var events = new List<SpTraceEvent>();
            var clock = Stopwatch.StartNew();
            while (!events.Exists(e => e.Statement == SqlServerFixture.LastCall && e.EventName == SpTraceEvent.Batch) && clock.Elapsed < TimeSpan.FromSeconds(40))
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                events.AddRange((await repo.PollTraceEventsAsync()).Where(e => e.ClientAppName == App));
            }
            var rows = TraceCalls.Resolve(events);
            var all = string.Join(Environment.NewLine, rows.Select(r =>
                $"{r.Event.EventName} | {r.Event.ProcedureText} | {r.Event.ParametersText} | {r.Event.Result} {r.Event.ErrorNumber} | {r.Event.CpuTimeMs} {r.Event.LogicalReads} {r.Event.PhysicalReads} {r.Event.Writes} {r.Event.RowsReturned} | {r.Nesting}"));

            TraceCall One(string procedure, string parameters)
            {
                var found = rows.Where(r => r.Event.ProcedureText == procedure && r.Event.ParametersText == parameters).ToList();
                Assert.True(found.Count == 1, $"{found.Count} rows of {procedure} {parameters} in:{Environment.NewLine}{all}");
                return found[0];
            }
            void Whole(TraceCall row, string result = "OK")
            {
                Assert.True(row.Event.Result == result && row.Event is { CpuTimeMs: not null, LogicalReads: not null, PhysicalReads: not null, Writes: not null, RowsReturned: not null }, all);
                Assert.True(row.Nesting == new CallNesting(CallNesting.Client, 1), all);
            }

            Whole(One("trace.Typed", "@I=8812, @S=N'O''Brien, é中', @V='a,b', @D='2026-01-02', @B=0x01AB, @M=12.50, @N=NULL, @O=42 OUTPUT"));
            Whole(One("trace.TableOf", "@T=(table: 2 rows)"));
            Whole(One("trace.Outer", "7"));                                   // EXEC sent as text
            Whole(One("trace.Outer", "@CustId=77"));                          // EXEC inside sp_executesql
            Whole(One("trace.Fails", "1"), "Error");
            Whole(One("trace.Fails", "@How=2"), "Error");
            Whole(One("trace.Fails", "@How=3"));                              // caught: the call was fine
            Assert.True(One("trace.Slow", "").Event.Failed, all);             // the client's timeout: Abort, or Error on 2025
            Assert.True(One("trace.Fails", "1").Event.ErrorNumber == 50000, all);
            Assert.True(One("trace.Fails", "@How=2").Event.ErrorNumber == 8134, all);

            // A nested call: the variable, marked, and no figures it doesn't have.
            var inner = rows.Where(r => r.Event.ProcedureText == "trace.Inner" && r.Event.ParametersText == "@Id=@CustId (variable)").ToList();
            Assert.True(inner.Count == 2 && inner.TrueForAll(r => r is { Nesting: { CalledBy: "trace.Outer", Level: 2 }, Event: { LogicalReads: null, CpuTimeMs: null } }), all);

            // Two procedures in one batch: it is their caller. A batch that ran none isn't a row.
            Assert.True(rows.Count(r => r.Event is { ProcedureText: "trace.Inner", ParametersText: "1" or "2" } && r.Nesting == new CallNesting(CallNesting.Query, 2)) == 2, all);
            Assert.True(rows.Count(r => r.Event.EventName == SpTraceEvent.Batch && r.Event.IsQuery) == 1, all);

            // Not ticked, so the server didn't send it: the parameterised query, and the query sent as text.
            Assert.DoesNotContain(events, e => e.Statement?.Contains("FROM dbo.Customers", StringComparison.Ordinal) == true);
        }
        finally
        {
            await repo.StopTraceAsync();
        }
    }

    // #308: everything ticked, in every database. A call is still one row; the nested ones have their cost.
    [SqlServerFact]
    public async Task EveryKind_InEveryDatabase_IsCaptured_AndACallIsStillOneRow()
    {
        const string App = "SqlVitals capture tests";
        var repo = server.NewRepository();
        var options = new SpTraceOptions(MaxEventsLimit: 5000, MaxRingBufferKb: 16_384, CurrentDatabaseOnly: false, Queries: true, Statements: true);
        Assert.True((await repo.StartTraceAsync(options)).IsRunning);
        try
        {
            var other = new SqlConnectionStringBuilder(server.Target.ConnectionString) { InitialCatalog = "SqlVitalsITOther", ApplicationName = App, Pooling = false };
            await ExecuteAsync(other.ConnectionString, "EXEC dbo.Elsewhere 1");
            await server.RunCallsAsync(App);

            var rows = TraceCalls.Resolve(await ReadAsync(repo, App), options);
            var all = Describe(rows);
            TraceCall One(Func<TraceCall, bool> which, string what)
            {
                var found = rows.Where(which).ToList();
                Assert.True(found.Count == 1, $"{found.Count} rows of {what} in:{Environment.NewLine}{all}");
                return found[0];
            }

            var client = new CallNesting(CallNesting.Client, 1);
            Assert.True(One(r => r.Event.IsQuery && r.Event.ParametersText == SqlServerFixture.AdHoc, "the query sent as text") is { Event.LogicalReads: > 0 } text && text.Nesting == client, all);
            One(r => r.Event.IsQuery && r.Event.ParametersText == "SELECT Name FROM dbo.Customers WHERE Code = @p0 · @p0=N'C00017'", "the parameterised query");
            Assert.True(One(r => r.Event.ProcedureText == "dbo.Elsewhere", "the other database's call") is { Event: { DatabaseName: "SqlVitalsITOther", ParametersText: "1" } } there && there.Nesting == client, all);
            One(r => r is { Event: { IsStatement: true, DatabaseName: "SqlVitalsITOther" }, Nesting: { CalledBy: "dbo.Elsewhere", Level: 2 } }, "its statement");

            // The EXEC in trace.Outer is the call it made, and has the cost module_end doesn't.
            var inner = rows.Where(r => r.Event.ProcedureText == "trace.Inner" && r.Nesting.CalledBy == "trace.Outer").ToList();
            Assert.True(inner.Count == 2 && inner.TrueForAll(r => r is { Nesting.Level: 2, Event: { LogicalReads: > 0, CpuTimeMs: not null } }), all);
            Assert.True(rows.Count(r => r is { Event.IsStatement: true, Nesting: { CalledBy: "trace.Inner", Level: 3 } }) == 4, all);
            Assert.DoesNotContain(rows, r => r.Event.IsStatement && r.Event.Statement?.Contains("EXEC trace.[Inner]", StringComparison.Ordinal) == true);
            One(r => r.Event.ProcedureText == "trace.Fails" && r.Event.ParametersText == "1" && r.Event.Failed, "the call that failed");
        }
        finally
        {
            await repo.StopTraceAsync();
        }
    }

    // T-SQL alone: the queries, and none of the procedure calls.
    [SqlServerFact]
    public async Task QueriesAlone_AreCapturedWithoutTheProcedureCalls()
    {
        const string App = "SqlVitals query tests";
        var repo = server.NewRepository();
        var options = new SpTraceOptions(MaxEventsLimit: 5000, Procedures: false, Queries: true);
        Assert.True((await repo.StartTraceAsync(options)).IsRunning);
        try
        {
            await server.RunCallsAsync(App);

            var events = await ReadAsync(repo, App);
            var rows = TraceCalls.Resolve(events, options);
            var all = Describe(rows);
            Assert.DoesNotContain(events, e => e.EventName == SpTraceEvent.Module || e.EventName == SpTraceEvent.Rpc && !CallTextReader.IsQueryRunner(e.ObjectName));
            Assert.All(rows, r => Assert.True(r.Event.IsQuery, all));
            Assert.True(rows.Count(r => r.Event.ParametersText == SqlServerFixture.AdHoc) == 1, all);
            Assert.True(rows.Count(r => r.Event.EventName == SpTraceEvent.Rpc) == 1, all);
            Assert.True(rows.Count(r => r.Event.Statement == SqlServerFixture.LastCall) == 1, all);
        }
        finally
        {
            await repo.StopTraceAsync();
        }
    }

    // #308: a buffer that rolled over between two polls says how many events went unread.
    [SqlServerFact]
    public async Task EventsThatLeftTheBufferUnread_AreCounted()
    {
        var repo = server.NewRepository();
        Assert.True((await repo.StartTraceAsync(new(MaxEventsLimit: 100, Statements: true))).IsRunning);
        try
        {
            await server.RunProceduresAsync(100);   // 300 calls, each more than one event
            await Task.Delay(TimeSpan.FromSeconds(5));
            var read = await repo.PollTraceEventsAsync();

            var status = await repo.GetTraceStatusAsync();
            Assert.True(read.Count <= 100 && status.EventsMissed >= 500, $"read {read.Count}, missed {status.EventsMissed}");
        }
        finally
        {
            await repo.StopTraceAsync();
        }
    }

    // The workload's events: its last call, once read, says the others were too.
    private static async Task<List<SpTraceEvent>> ReadAsync(ISpTraceRepository repo, string application)
    {
        var events = new List<SpTraceEvent>();
        var clock = Stopwatch.StartNew();
        while (!events.Exists(e => e.Statement == SqlServerFixture.LastCall && e.EventName == SpTraceEvent.Batch) && clock.Elapsed < TimeSpan.FromSeconds(40))
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            events.AddRange((await repo.PollTraceEventsAsync()).Where(e => e.ClientAppName == application));
        }
        return events;
    }

    private static string Describe(IEnumerable<TraceCall> rows) => string.Join(Environment.NewLine, rows.Select(r =>
        $"{r.Event.EventName} | {r.Event.DatabaseName} | {r.Event.ProcedureText} | {r.Event.ParametersText} | {r.Event.Result} | {r.Event.DurationUs} us, {r.Event.CpuTimeMs} CPU, {r.Event.LogicalReads} reads | {r.Nesting} | {r.Event.ActivityId}"));

    // #308: the script's grants are enough on this version, each of them is needed, and without one
    // nothing is made on the server.
    [SqlServerFact]
    [Covers(nameof(ISpTraceRepository.CheckTracePermissionsAsync))]
    public async Task ABareLogin_CapturesWithTheScriptsGrants_AndMakesNothingWithoutOneOfThem()
    {
        var login = $"sqlvitals_it_{Guid.NewGuid():N}"[..24];
        const string password = "Bare-login-1!";
        var admin = new SqlConnectionStringBuilder(server.Target.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        await ExecuteAsync(admin, $"CREATE LOGIN [{login}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF;");
        try
        {
            var bare = new SqlTarget(new SqlConnectionStringBuilder(admin) { UserID = login, Password = password, IntegratedSecurity = false, Pooling = false }.ConnectionString);
            SpTraceRepository New() => new(bare);

            var missing = await New().CheckTracePermissionsAsync();
            Assert.False(missing.CanCapture);
            await ExecuteAsync(admin, missing.GrantScript!);
            var granted = await New().CheckTracePermissionsAsync();
            Assert.True(granted.CanCapture, string.Join(", ", granted.Missing) + Environment.NewLine + missing.GrantScript);
            await CapturesAsync(New());

            foreach (var permission in missing.Missing.Select(m => m.Permission))
            {
                await ExecuteAsync(admin, $"REVOKE {permission} FROM [{login}];");
                var refused = await Assert.ThrowsAsync<TracePermissionException>(() => New().StartTraceAsync(SpTraceOptions.Default));
                Assert.Equal(permission, Assert.Single(refused.Report.Missing).Permission);
                Assert.Equal(0, await SessionsAsync());

                // Its own script puts it back.
                await ExecuteAsync(admin, refused.Report.GrantScript!);
                Assert.True((await New().CheckTracePermissionsAsync()).CanCapture, permission);
            }

            // The broad one, with what reads it, is enough on every version.
            foreach (var permission in missing.Missing.Select(m => m.Permission).Where(p => p.Contains("EVENT SESSION", StringComparison.Ordinal)))
                await ExecuteAsync(admin, $"REVOKE {permission} FROM [{login}];");
            await ExecuteAsync(admin, $"GRANT ALTER ANY EVENT SESSION TO [{login}];");
            await CapturesAsync(New());

            // Denied one of what the broad one includes (2022 and later): it couldn't drop what it made.
            if (missing.Missing.Any(m => m.Permission == "DROP ANY EVENT SESSION"))
            {
                await ExecuteAsync(admin, $"DENY DROP ANY EVENT SESSION TO [{login}];");
                await Assert.ThrowsAsync<TracePermissionException>(() => New().StartTraceAsync(SpTraceOptions.Default));
                Assert.Equal(0, await SessionsAsync());
            }
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP LOGIN [{login}];");
        }

        async Task CapturesAsync(SpTraceRepository repo)
        {
            Assert.True((await repo.StartTraceAsync(SpTraceOptions.Default)).IsRunning);
            Assert.Equal(1, await SessionsAsync());
            await repo.PollTraceEventsAsync();
            await repo.StopTraceAsync();
            Assert.Equal(0, await SessionsAsync());
        }

        async Task<int> SessionsAsync()
        {
            await using var conn = new SqlConnection(admin);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"SELECT COUNT(*) FROM sys.server_event_sessions WHERE name LIKE N'{SqlTarget.DefaultTraceSessionName}%'", conn);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync();
    }
}
