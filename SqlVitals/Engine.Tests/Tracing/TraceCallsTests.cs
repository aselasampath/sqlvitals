using SqlVitals.Engine.Models;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Engine.Tests.Tracing;

/// <summary>
/// The captured events as calls: each call's caller and level (#238), from its request's activity id and
/// its span, and one row a call whichever events told of it (#308).
/// </summary>
public class TraceCallsTests
{
    private const string Request = "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F";

    private static readonly DateTime T0 = new(2026, 11, 5, 10, 0, 0, DateTimeKind.Local);

    // A call that began startMs into the request and ran for durationMs, sequence seq in its request.
    private static SpTraceEvent Call(string? name, double startMs, double durationMs, int seq, string ev = "module_end",
                                     string? request = Request) =>
        new(T0.AddMilliseconds(Math.Floor(startMs + durationMs)),   // XE timestamps are whole milliseconds
            ev, name, ev == "module_end" ? "P" : null, "SalesDb", (long)durationMs, 0, 0, 0, 0, 0, 61, "app", "OrderService", "WEB01",
            null, request is null ? null : $"{request}-{seq}")
        {
            DurationUs = (long)(durationMs * 1000),
        };

    private static SpTraceEvent Rpc(string name, double startMs, double durationMs, int seq, string? request = Request) =>
        Call(name, startMs, durationMs, seq, "rpc_completed", request);

    // Each event's nesting: that of the row it is in.
    private static IReadOnlyList<CallNesting> Resolve(params SpTraceEvent[] events)
    {
        var rows = TraceCalls.Resolve(events);
        return events.Select(e => rows.Single(r => r.Sources.Any(s => ReferenceEquals(s, e))).Nesting).ToList();
    }

    private static SpTraceEvent Batch(string sql, double startMs, double durationMs, int seq, string result = "OK") =>
        Call(null, startMs, durationMs, seq, "sql_batch_completed") with { Statement = sql, CpuTimeMs = 7, LogicalReads = 90, Result = result };

    // module_end, as SQL Server writes it: no CPU, reads or writes, and the EXEC that called it.
    private static SpTraceEvent Module(string name, double startMs, double durationMs, int seq, string? exec = null) =>
        Call(name, startMs, durationMs, seq) with { Statement = exec, CpuTimeMs = null, LogicalReads = null, PhysicalReads = null, Writes = null };

    private static SpTraceEvent Error(int number, double atMs, int seq, bool caught = false) =>
        Call(null, atMs, 0, seq, "error_reported") with { ErrorNumber = number, Error = "boom", IsCaught = caught };

    [Fact]
    public void AToBToC_EachIsCalledByTheOneAbove_OneLevelDeeper()
    {
        // dbo.A (RPC) calls dbo.B, which calls dbo.C. Each ends before its caller.
        var c   = Call("C", 5, 10, 1);
        var b   = Call("B", 3, 15, 2);
        var a   = Call("A", 0.1, 20, 3);
        var rpc = Rpc("dbo.A", 0, 20.3, 4);

        var nesting = Resolve(rpc, a, b, c);

        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[0]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);
        Assert.Equal(new CallNesting("dbo.A", 2), nesting[2]);
        Assert.Equal(new CallNesting("B", 3), nesting[3]);
        Assert.Equal(3, TraceCalls.Resolve([rpc, a, b, c]).Count);   // the RPC and A's module_end are one
    }

    [Fact]
    public void TheRpcAndItsModuleEnd_AreOneCall_NeitherCallsTheOther()
    {
        var nesting = Resolve(Call("usp_GetOrders", 0.2, 40, 1), Rpc("dbo.usp_GetOrders", 0, 40.5, 2));

        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[0]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);
        Assert.All(nesting, n => Assert.False(n.IsNested));

        // One row, with the rpc_completed event's figures: the same call isn't counted twice.
        var row = Assert.Single(TraceCalls.Resolve([Module("usp_GetOrders", 0.2, 40, 1), Rpc("dbo.usp_GetOrders", 0, 40.5, 2) with { LogicalReads = 90 }]));
        Assert.Equal(("rpc_completed", 90L, 2), (row.Event.EventName, row.Event.LogicalReads, row.Sources.Count));
    }

    [Fact]
    public void AnRpcThatNamedNoProcedure_IsStillOneCallWithItsModuleEnd_AndNamedByIt()
    {
        var nesting = Resolve(Call("B", 5, 3, 1), Call("usp_A", 0.2, 20, 2), Call(null!, 0, 20.4, 3, "rpc_completed"));

        Assert.Equal(new CallNesting("usp_A", 2), nesting[0]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[2]);
    }

    [Fact]
    public void SpResetConnection_InTheSameRequest_IsTheClients_NotCalledByTheRpc()
    {
        // As SQL Server 2022 sent it: the pool's reset (7 us) is sequence 1 of the request, and it
        // ends in the millisecond the 61 ms RPC's span begins.
        var reset = new SpTraceEvent(T0.AddMilliseconds(435), "rpc_completed", "sp_reset_connection", null, "SalesDb", 0, 0, 0, 0, 0, 0,
                                     61, "app", "OrderService", "WEB01", null, $"{Request}-1") { DurationUs = 7 };
        var outer = new SpTraceEvent(T0.AddMilliseconds(496), "rpc_completed", "NestOuter", null, "SalesDb", 61, 0, 0, 0, 0, 0,
                                     61, "app", "OrderService", "WEB01", null, $"{Request}-7") { DurationUs = 61_114 };

        var nesting = Resolve(reset, outer);

        Assert.All(nesting, n => Assert.Equal(new CallNesting(CallNesting.Client, 1), n));
    }

    [Fact]
    public void TwoCallsOneAfterTheOther_AreSiblings_NotNested()
    {
        // A calls B, then C: C began after B ended, so it isn't B's.
        var nesting = Resolve(Call("B", 1, 4, 1), Call("C", 6, 7, 2), Call("A", 0.2, 14, 3), Rpc("A", 0, 14.4, 4));

        Assert.Equal(new CallNesting("A", 2), nesting[0]);
        Assert.Equal(new CallNesting("A", 2), nesting[1]);
    }

    [Fact]
    public void AShortCallRightBeforeTheNext_IsStillItsSibling()
    {
        // B takes 0.3 ms and C starts as B ends: the microsecond durations keep B out of C.
        var nesting = Resolve(Call("B", 2.1, 0.3, 1), Call("C", 2.45, 4.7, 2), Call("A", 0, 9, 3));

        Assert.Equal("A", nesting[0].CalledBy);
        Assert.Equal("A", nesting[1].CalledBy);
    }

    [Fact]
    public void ACallStartingAsItsCallerDoes_IsInside_ThoughItsStartReadsEarlier()
    {
        // A's first statement is EXEC B: B ends at 3.95 ms, read as 3, so it reads as starting at -0.9 ms;
        // A ends at 4.1, read as 4, so it reads as starting at -0.1.
        var nesting = Resolve(Call("B", 0.05, 3.9, 1), Call("A", 0.0, 4.1, 2));

        Assert.Equal(new CallNesting("A", 2), nesting[0]);
    }

    [Fact]
    public void TheSameProcedureCalledTwice_EachIsItsOwnCall()
    {
        // A calls B twice: two rows of B, both A's.
        var nesting = Resolve(Call("B", 1, 3, 1), Call("B", 5, 3, 2), Call("A", 0.2, 10, 3), Rpc("dbo.A", 0, 10.4, 4));

        Assert.Equal(new CallNesting("dbo.A", 2), nesting[0]);
        Assert.Equal(new CallNesting("dbo.A", 2), nesting[1]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[2]);
    }

    [Fact]
    public void ARecursiveCall_IsCalledByTheOuterOne_NotTheRpc()
    {
        // The client calls dbo.A, which calls itself: the outer module_end is the RPC's.
        var nesting = Resolve(Call("A", 2, 3, 1), Call("A", 0.2, 8, 2), Rpc("dbo.A", 0, 8.4, 3));

        Assert.Equal(new CallNesting("dbo.A", 2), nesting[0]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[2]);
    }

    [Fact]
    public void TwoRequests_DontMix()
    {
        var other = "0F0E0D0C-0B0A-4908-8706-050403020100";
        var nesting = Resolve(Call("B", 1, 3, 1), Rpc("A", 0, 10, 2, other), Call("A", 0.2, 9, 2));

        Assert.Equal(new CallNesting("A", 2), nesting[0]);                   // its own request's A
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);    // nothing of its own inside
    }

    [Fact]
    public void AMissingParent_LeavesCalledByEmpty_AndNothingFails()
    {
        // B's caller hasn't ended yet, or its event was lost; the request has no RPC.
        var nesting = Resolve(Call("B", 1, 3, 1));

        Assert.Null(nesting[0].CalledBy);
        Assert.Equal(1, nesting[0].Level);
        Assert.False(nesting[0].IsNested);
    }

    [Fact]
    public void AChildRead_BeforeItsCaller_GetsItOnceTheCallerIsRead()
    {
        var b = Call("B", 1, 3, 1);
        Assert.Null(Resolve(b)[0].CalledBy);

        var nesting = Resolve(b, Call("A", 0.2, 900, 2), Rpc("dbo.A", 0, 900.4, 3));

        Assert.Equal(new CallNesting("dbo.A", 2), nesting[0]);
    }

    [Fact]
    public void EventsWithNoActivityId_AreNotTied_ButAnRpcIsStillTheClients()
    {
        var nesting = Resolve(Call("B", 1, 3, 1, request: null), Rpc("A", 0, 10, 2, request: null));

        Assert.Equal(new CallNesting(null, null), nesting[0]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[1]);
    }

    [Fact]
    public void ProceduresUnderSpExecutesql_AreCalledByTheQuery()
    {
        var nesting = Resolve(Call("usp_Inner", 1, 5, 1), Rpc("sp_executesql", 0, 7, 2));

        Assert.Equal(new CallNesting(CallNesting.Query, 2), nesting[0]);
    }

    [Fact]
    public void WithoutSequences_TheOrderTheyEndedIn_IsReadFromTheirTimes()
    {
        static SpTraceEvent Bare(SpTraceEvent e) => e with { ActivityId = Request };

        var nesting = Resolve(Bare(Rpc("dbo.A", 0, 20.3, 9)), Bare(Call("C", 5, 10, 9)), Bare(Call("A", 0.1, 20, 9)), Bare(Call("B", 3, 15, 9)));

        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[0]);
        Assert.Equal(new CallNesting("B", 3), nesting[1]);
        Assert.Equal(new CallNesting(CallNesting.Client, 1), nesting[2]);
        Assert.Equal(new CallNesting("dbo.A", 2), nesting[3]);
    }

    [Theory]
    [InlineData("5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F-12", "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", 12L)]
    [InlineData("5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F:3", "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", 3L)]
    [InlineData("{5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F}-3", "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", 3L)]
    [InlineData("5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", null)]
    [InlineData("{5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F}", "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F", null)]   // one request, with or without braces
    [InlineData("A1B2C3D4-0001", "A1B2C3D4", 1L)]
    public void TheActivityId_IsReadAsRequestAndSequence(string id, string request, long? sequence) =>
        Assert.Equal((request, sequence), TraceCalls.ReadActivity(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoActivityId_IsNoRequest(string? id) => Assert.Null(TraceCalls.ReadActivity(id));

    [Fact]
    public void FiveThousandCalls_InOneRequest_AreEachTiedToTheirOwnCaller()
    {
        // A batch looping over a procedure: one request, thousands of siblings, each with a child.
        var events = new List<SpTraceEvent>();
        for (int i = 0; i < 2_500; i++)
        {
            events.Add(Call("Inner", i * 10 + 1, 2, i * 2 + 1));
            events.Add(Call("Outer", i * 10, 5, i * 2 + 2));
        }

        var nesting = TraceCalls.Resolve(events).Select(r => r.Nesting).ToList();

        Assert.All(nesting.Where((_, i) => i % 2 == 0), n => Assert.Equal(new CallNesting("Outer", 2), n));
        Assert.All(nesting.Where((_, i) => i % 2 == 1), n => Assert.Equal(new CallNesting(null, 1), n));
    }

    // ── One row a call (#308) ────────────────────────────────────────────

    [Fact]
    public void ExecSentAsText_IsOneRow_WithTheBatchsFigures_AndTheProceduresName()
    {
        var row = Assert.Single(TraceCalls.Resolve([Module("usp_X", 0.1, 20, 1, "EXEC dbo.usp_X 8812"), Batch("EXEC dbo.usp_X 8812", 0, 20.4, 2)]));

        Assert.Equal(("dbo.usp_X", "8812", 7L, 90L, "OK"),
                     (row.Event.ProcedureText, row.Event.ParametersText, row.Event.CpuTimeMs, row.Event.LogicalReads, row.Event.Result));
        Assert.Equal(new CallNesting(CallNesting.Client, 1), row.Nesting);
    }

    [Fact]
    public void ExecInsideSpExecutesql_IsOneRow_TheProcedures()
    {
        var rpc = Rpc("sp_executesql", 0, 7, 2) with { Statement = "exec sp_executesql N'EXEC dbo.usp_X @p0',N'@p0 int',@p0=77", Result = "OK" };

        var row = Assert.Single(TraceCalls.Resolve([Module("usp_X", 1, 5, 1, "EXEC dbo.usp_X @p0"), rpc]));

        Assert.Equal(("dbo.usp_X", "77", false), (row.Event.ProcedureText, row.Event.ParametersText, row.Event.IsQuery));
    }

    [Fact]
    public void ABatchRunningSeveralProcedures_IsARow_AndTheirCaller_AndGivesThemItsValues()
    {
        var rows = TraceCalls.Resolve(
        [
            Module("A", 1, 5, 1, "EXEC dbo.A @i"), Module("B", 7, 5, 2, "EXEC dbo.B @i"),
            Batch("DECLARE @i int = 5; EXEC dbo.A @i; EXEC dbo.B @i", 0, 13, 3),
        ]);

        Assert.Equal(["dbo.A", "dbo.B", "(T-SQL)"], rows.Select(r => r.Event.ProcedureText));
        Assert.Equal(["5", "5"], rows.Take(2).Select(r => r.Event.ParametersText));
        Assert.All(rows.Take(2), r => Assert.Equal(new CallNesting(CallNesting.Query, 2), r.Nesting));
        Assert.All(rows.Take(2), r => Assert.Null(r.Event.LogicalReads));   // not known, not 0
    }

    [Theory]
    [InlineData("SELECT 1 -- EXEC dbo.A", 0)]
    [InlineData("EXEC('SELECT 5')", 0)]
    [InlineData("DECLARE @s nvarchar(max) = N'SELECT * FROM dbo.T'; EXEC sp_executesql @s", 0)]
    [InlineData("EXEC dbo.Fast; EXEC dbo.Fast", 1)]        // each under Min duration: the batch still says what was slow
    [InlineData("EXEC dbo.usp_X N'cut off", 1)]            // can't be parsed: as captured
    public void ABatchThatRanNoProcedure_IsLeftOut(string sql, int rows) =>
        Assert.Equal(rows, TraceCalls.Resolve([Batch(sql, 0, 5, 1)]).Count);

    [Fact]
    public void ANestedCall_ShowsTheVariable_AsNotAValue() =>
        Assert.Equal("@Id=@CustId (variable)",
                     TraceCalls.Resolve([Module("B", 1, 3, 1, "EXEC dbo.B @Id = @CustId"), Rpc("A", 0, 5, 2)])[0].Event.ParametersText);

    // rpc_completed's result says OK after RAISERROR and after a statement that failed (SQL Server 2017-2025).
    [Fact]
    public void AnError_FailsTheCallItWasRaisedIn_AndItsCallers_NotTheOthers()
    {
        var rows = TraceCalls.Resolve(
        [
            Module("Fine", 0.5, 1, 1), Error(8134, 4, 2), Module("Fails", 2, 5, 3), Module("After", 8, 1, 4),
            Module("A", 0.2, 10, 5), Rpc("dbo.A", 0, 10.4, 6) with { Result = "OK" },
        ]);

        Assert.Equal([null, "Error", null, "Error"], rows.Select(r => r.Event.Result));
        Assert.Equal((8134, "boom"), (rows[3].Event.ErrorNumber, rows[3].Event.Error));
    }

    [Fact]
    public void ACopyWithAnotherStatement_ReadsItsOwnValues_AndReadingThemLeavesAnEventEqual()
    {
        var one = Rpc("A", 0, 5, 1) with { Statement = "EXEC dbo.A @Id = 1" };
        var same = one with { };
        Assert.Equal("@Id=1", one.ParametersText);

        Assert.Equal(same, one);
        Assert.Equal(same.GetHashCode(), one.GetHashCode());
        Assert.Equal("@Id=2", (one with { Statement = "EXEC dbo.A @Id = 2" }).ParametersText);
        Assert.Equal("", (one with { Statement = null }).ParametersText);
    }

    [Fact]
    public void ACaughtError_FailsNothing() =>
        Assert.False(Assert.Single(TraceCalls.Resolve([Error(8134, 2, 1, caught: true), Rpc("A", 0, 5, 2) with { Result = "OK" }])).Event.Failed);

    [Fact]
    public void ACancelledCall_KeepsItsAbort() =>
        Assert.Equal("Abort", Assert.Single(TraceCalls.Resolve([Rpc("A", 0, 1000, 1) with { Result = "Abort" }])).Event.Result);

    // ── What the review of #308 found ────────────────────────────────────

    [Fact]
    public void ACallJustAfterOneThatFailed_DoesntFail_ButTheBatchDoes()
    {
        // Fails ran 0.2 ms, Fine 0.3 ms after it, in the same millisecond: Fine reads as its caller.
        var rows = TraceCalls.Resolve([Error(50000, 0, 1), Module("Fails", 0, 0.2, 2), Module("Fine", 0.2, 0.3, 3), Batch("EXEC dbo.Fails; EXEC dbo.Fine", 0, 1, 4)]);

        Assert.Equal(["Error", null, "Error"], rows.Select(r => r.Event.Result));
        Assert.Equal(50000, Assert.Single(rows[0].Errors).ErrorNumber);
        Assert.Empty(rows[1].Errors);
    }

    [Fact]
    public void ValuesOfABatchWithABranch_AreNotGivenToTheCallsItRan()
    {
        const string sql = "WHILE @i<2 BEGIN IF @f=1 EXEC dbo.A 1 ELSE EXEC dbo.A 2; SET @i+=1 END";
        var rows = TraceCalls.Resolve([Module("A", 0, 5, 1, "EXEC dbo.A 2"), Module("A", 10, 5, 2, "EXEC dbo.A 2"), Batch(sql, 0, 20, 3)]);

        Assert.Equal(["2", "2"], rows.Take(2).Select(r => r.Event.ParametersText));
    }

    [Fact]
    public void ACallsOwnValues_AreKept_WhereItsBatchSaysOthers()
    {
        var rows = TraceCalls.Resolve([Module("A", 0, 5, 1, "EXEC dbo.A 7"), Module("A", 10, 5, 2, "EXEC dbo.A @x"),
                                       Batch("DECLARE @x int = 9; EXEC dbo.A @x; EXEC dbo.A @x", 0, 20, 3)]);

        Assert.Equal(["7", "9"], rows.Take(2).Select(r => r.Event.ParametersText));
    }

    // ── What was ticked: T-SQL and statements (#308) ─────────────────────

    private static readonly SpTraceOptions Everything = new(Queries: true, Statements: true);

    private static SpTraceEvent Statement(string procedure, string sql, double startMs, double durationMs, int seq, long reads = 5) =>
        Call(procedure, startMs, durationMs, seq, SpTraceEvent.StatementCompleted) with { Statement = sql, LogicalReads = reads, CpuTimeMs = 1 };

    [Fact]
    public void AStatement_IsARow_OfTheProcedureItIsIn()
    {
        var rows = TraceCalls.Resolve([Statement("A", "SELECT  *\n FROM dbo.T WHERE Id = @Id", 1, 3, 1), Module("A", 0.2, 10, 2), Rpc("dbo.A", 0, 10.4, 3)], Everything);

        Assert.Equal(["(statement)", "dbo.A"], rows.Select(r => r.Event.ProcedureText));
        Assert.Equal(("SELECT * FROM dbo.T WHERE Id = @Id", 5L), (rows[0].Event.ParametersText, rows[0].Event.LogicalReads));
        Assert.Equal(new CallNesting("dbo.A", 2), rows[0].Nesting);
        Assert.Equal("dbo.A", rows[0].Event.ObjectName);   // with the schema, which its own event doesn't have
    }

    // The EXEC in A that ran B ends just after B: one call, with what the EXEC cost.
    [Fact]
    public void TheExecOfANestedCall_IsThatCall_AndHasItsCost()
    {
        SpTraceEvent[] inner = [Statement("B", "SELECT 1", 3, 1, 1), Module("B", 2, 5, 2, "EXEC dbo.B @Id"), Statement("A", "EXEC dbo.B @Id", 1.9, 5.3, 3, reads: 77)];

        var early = TraceCalls.Resolve(inner, Everything);   // A hasn't ended
        Assert.Equal([new CallNesting("dbo.B", 3), new CallNesting("A", 2)], early.Select(r => r.Nesting));

        var rows = TraceCalls.Resolve([.. inner, Module("A", 0.2, 10, 4), Rpc("dbo.A", 0, 10.4, 5)], Everything);
        Assert.Equal(["(statement)", "dbo.B", "dbo.A"], rows.Select(r => r.Event.ProcedureText));
        Assert.Equal((77L, 1L, 2), (rows[1].Event.LogicalReads, rows[1].Event.CpuTimeMs, rows[1].Sources.Count));
        Assert.Equal([new CallNesting("dbo.B", 3), new CallNesting("dbo.A", 2), new CallNesting(CallNesting.Client, 1)], rows.Select(r => r.Nesting));
    }

    [Fact]
    public void StatementsOfAProcedureNotCaptured_StillSayWhichItIs()
    {
        var alone = Assert.Single(TraceCalls.Resolve([Statement("A", "SELECT 1", 1, 3, 1)], new(Procedures: false, Statements: true)));
        Assert.Equal(new CallNesting("A", 2), alone.Nesting);

        var under = TraceCalls.Resolve([Statement("A", "SELECT 1", 1, 3, 1), Batch("SELECT * FROM dbo.T; EXEC dbo.A", 0, 9, 2)], new(Procedures: false, Queries: true, Statements: true));
        Assert.Equal([new CallNesting("A", 3), new CallNesting(CallNesting.Client, 1)], under.Select(r => r.Nesting));
    }

    [Fact]
    public void AnError_IsNotGivenToAStatement_ButToItsProcedure()
    {
        var rows = TraceCalls.Resolve([Error(50000, 2, 1), Statement("A", "RAISERROR('boom', 16, 1)", 1, 1, 2), Rpc("A", 0, 5, 3) with { Result = "OK" }], Everything);

        Assert.Equal([null, "Error"], rows.Select(r => r.Event.Result));
    }

    // Each kind's rows, only when it is ticked, whatever the server sent.
    [Theory]
    [InlineData(true, false, false, "dbo.A,dbo.X,dbo.Y,(T-SQL) calls")]
    [InlineData(false, true, false, "(T-SQL) SELECT,(T-SQL) query,(T-SQL) calls")]
    [InlineData(false, false, true, "(statement)")]
    [InlineData(true, true, true, "(statement),dbo.A,dbo.X,(T-SQL) SELECT,(T-SQL) query,dbo.Y,(T-SQL) calls")]
    public void OnlyTheKindsTicked_AreRows(bool procedures, bool queries, bool statements, string expected)
    {
        static string R(int n) => $"0000000{n}-1B2C-4D3E-8F90-0A1B2C3D4E5F";
        static SpTraceEvent In(int n, SpTraceEvent e) => e with { ActivityId = e.ActivityId!.Replace(Request, R(n), StringComparison.Ordinal) };
        SpTraceEvent[] events =
        [
            In(1, Statement("A", "SELECT 1", 1, 1, 1)), In(1, Rpc("dbo.A", 0, 5, 2)),
            In(2, Batch("EXEC dbo.X 1", 0, 5, 1)),
            In(3, Batch("SELECT 1 -- SELECT", 0, 5, 1)),
            In(4, Rpc("sp_executesql", 0, 5, 1) with { Statement = "exec sp_executesql N'SELECT @p0 -- query',N'@p0 int',@p0=1" }),
            In(5, Module("Y", 1, 2, 1, "EXEC dbo.Y")), In(5, Batch("SELECT * FROM dbo.T; EXEC dbo.Y -- calls", 0, 5, 2)),
        ];

        var rows = TraceCalls.Resolve(events, new(Procedures: procedures, Queries: queries, Statements: statements));

        static string Of(SpTraceEvent e) => !e.IsQuery ? e.ProcedureText!
            : $"{e.ProcedureText} {(e.Statement!.Contains("calls", StringComparison.Ordinal) ? "calls" : e.Statement.Contains("query", StringComparison.Ordinal) ? "query" : "SELECT")}";
        Assert.Equal(expected, string.Join(",", rows.Select(r => Of(r.Event))));
    }

    [Fact]
    public void AClientsEventStampedLate_IsStillOneCallWithItsProcedure()
    {
        // The procedure ended at 1 ms; the client's event, 0.4 ms long, is stamped 5: it reads as starting after.
        var rpc = Assert.Single(TraceCalls.Resolve([Module("Typed", 0.7, 0.3, 1), Rpc("trace.Typed", 4.6, 0.4, 2)]));
        Assert.Equal(("trace.Typed", 2), (rpc.Event.ObjectName, rpc.Sources.Count));

        Assert.Single(TraceCalls.Resolve([Module("Typed", 0.7, 0.3, 1), Batch("EXEC trace.Typed", 4.6, 0.4, 2)]));

        // Another procedure's is not.
        Assert.Equal(2, TraceCalls.Resolve([Module("Other", 0.7, 0.3, 1), Rpc("trace.Typed", 4.6, 0.4, 2)]).Count);
    }

    // Seen on SQL Server 2019: each under a millisecond, so the times alone read the first as the second's.
    [Fact]
    public void TwoShortCallsInABatch_AreSiblings_WhenTheStatementsSaySo()
    {
        var rows = TraceCalls.Resolve(
        [
            Statement("Inner", "SELECT 1", 0.1, 0.7, 1), Module("Inner", 0.1, 0.75, 2, "EXEC dbo.Inner 1"),
            Statement("Inner", "SELECT 1", 0.9, 0.7, 3), Module("Inner", 0.9, 0.72, 4, "EXEC dbo.Inner 2"),
            Batch("EXEC dbo.Inner 1; EXEC dbo.Inner 2", 0, 1.7, 5),
        ], Everything);

        Assert.Equal([3, 2, 3, 2, 1], rows.Select(r => r.Nesting.Level!.Value));
        Assert.Equal(2, rows.Count(r => r.Nesting.CalledBy == CallNesting.Query));

        // One really nested, as short, still is.
        var nested = TraceCalls.Resolve([Module("B", 0.2, 0.3, 1, "EXEC dbo.B"), Statement("A", "EXEC dbo.B", 0.2, 0.35, 2), Module("A", 0.1, 0.5, 3), Rpc("dbo.A", 0, 0.7, 4)], Everything);
        Assert.Equal(new CallNesting("dbo.A", 2), nested[0].Nesting);
    }

    // ── Short calls one after the other, told apart by their batch's text (#316) ──

    private static readonly CallNesting InBatch = new(CallNesting.Query, 2);

    // Seen on SQL Server 2017 and 2019, with the default capture: the first read as called by the second.
    [Fact]
    public void TwoShortCallsInABatch_AreBothTheBatchs_WithoutTheStatements()
    {
        var rows = TraceCalls.Resolve(
        [
            Module("Inner", 0.3, 0.75, 1, "EXEC trace.[Inner] 1"), Module("Inner", 1.1, 0.72, 2, "EXEC trace.[Inner] 2"),
            Batch("EXEC trace.[Inner] 1; EXEC trace.[Inner] 2", 0, 1.9, 3),
        ]);

        Assert.Equal([InBatch, InBatch, new(CallNesting.Client, 1)], rows.Select(r => r.Nesting));
        Assert.Equal(["1", "2"], rows.Take(2).Select(r => r.Event.ParametersText));
    }

    // Where in a millisecond the batch begins decides how each time is cut: a first call that ended
    // before the next whole one read as ending before its batch began.
    [Theory]
    [InlineData(0.05)]
    [InlineData(0.1)]
    [InlineData(0.3)]
    [InlineData(0.75)]
    [InlineData(1.2)]
    public void TwoCallsInABatch_AreTheBatchs_WhereverInTheMillisecondItBegins(double durationMs)
    {
        var wrong = new List<string>();
        for (int at = 0; at < 200; at++)
        {
            var start = at * 0.005;
            var rows = TraceCalls.Resolve(
            [
                Module("Inner", start + 0.01, durationMs, 1, "EXEC trace.[Inner] 1"), Module("Inner", start + durationMs + 0.02, durationMs, 2, "EXEC trace.[Inner] 2"),
                Batch("EXEC trace.[Inner] 1; EXEC trace.[Inner] 2", start, 2 * durationMs + 0.03, 3),
            ]);
            if (rows[0].Nesting != InBatch || rows[1].Nesting != InBatch)
                wrong.Add($"{start:0.000}: {rows[0].Nesting}, {rows[1].Nesting}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of 200, the first at {wrong.FirstOrDefault()}");
    }

    [Fact]
    public void ABatchTakesNoCallOfTheOneBefore_InTheSameRequestAndMillisecond()
    {
        var rows = TraceCalls.Resolve(
        [
            Module("A", 0.02, 0.05, 1, "EXEC dbo.A 1"), Module("A", 0.08, 0.05, 2, "EXEC dbo.A 2"), Batch("EXEC dbo.A 1; EXEC dbo.A 2", 0, 0.15, 3),
            Rpc("sp_reset_connection", 0.2, 0.05, 4),
            Module("B", 0.32, 0.05, 5, "EXEC dbo.B 1"), Module("B", 0.38, 0.05, 6, "EXEC dbo.B 2"), Batch("EXEC dbo.B 1; EXEC dbo.B 2", 0.3, 0.15, 7),
        ]);

        var client = new CallNesting(CallNesting.Client, 1);
        Assert.Equal([InBatch, InBatch, client, client, InBatch, InBatch, client], rows.Select(r => r.Nesting));
        Assert.Equal(["1", "2"], rows.Skip(4).Take(2).Select(r => r.Event.ParametersText));
    }

    [Fact]
    public void ThreeShortCallsInABatch_AreAllTheBatchs_EachWithItsOwnValues()
    {
        var rows = TraceCalls.Resolve(
        [
            Module("A", 0.1, 0.2, 1, "EXEC dbo.A @x"), Module("A", 0.35, 0.2, 2, "EXEC dbo.A @y"), Module("A", 0.6, 0.2, 3, "EXEC dbo.A @z"),
            Batch("DECLARE @x int = 7, @y int = 8, @z int = 9; EXEC dbo.A @x; EXEC dbo.A @y; EXEC dbo.A @z", 0, 0.9, 4),
        ]);

        Assert.All(rows.Take(3), r => Assert.Equal(InBatch, r.Nesting));
        Assert.Equal(["7", "8", "9"], rows.Take(3).Select(r => r.Event.ParametersText));
    }

    [Fact]
    public void ShortCallsInsideSpExecutesql_AreAllTheQuerys()
    {
        var rpc = Rpc("sp_executesql", 0, 0.9, 3) with { Statement = "exec sp_executesql N'EXEC dbo.A @p0; EXEC dbo.B @p0',N'@p0 int',@p0=77", Result = "OK" };

        var rows = TraceCalls.Resolve([Module("A", 0.1, 0.2, 1, "EXEC dbo.A @p0"), Module("B", 0.4, 0.2, 2, "EXEC dbo.B @p0"), rpc]);

        Assert.All(rows.Take(2), r => Assert.Equal(InBatch, r.Nesting));
        Assert.Equal(["77", "77"], rows.Take(2).Select(r => r.Event.ParametersText));
    }

    [Fact]
    public void AShortCallReallyNested_StillIs_BesideOneThatIsnt()
    {
        // The batch calls Inner, then Outer, which calls Inner: all in one millisecond.
        var rows = TraceCalls.Resolve(
        [
            Module("Inner", 0.05, 0.1, 1, "EXEC dbo.[Inner] 1"), Module("Inner", 0.3, 0.1, 2, "EXEC dbo.[Inner] @Id = @CustId"),
            Module("Outer", 0.2, 0.3, 3, "EXEC dbo.[Outer] 2"), Batch("EXEC dbo.[Inner] 1; EXEC dbo.[Outer] 2", 0, 0.9, 4),
        ]);

        Assert.Equal([InBatch, new("dbo.Outer", 3), InBatch], rows.Take(3).Select(r => r.Nesting));
    }

    [Fact]
    public void ShortRecursiveCalls_StayInsideTheirOwn()
    {
        // Each A calls itself. The first pair ended a millisecond before the second pair began.
        var rows = TraceCalls.Resolve(
        [
            Module("A", 0.3, 0.2, 1, "EXEC dbo.A @n"), Module("A", 0.1, 0.8, 2, "EXEC dbo.A 5"),
            Module("A", 2.3, 0.2, 3, "EXEC dbo.A @n"), Module("A", 2.1, 0.8, 4, "EXEC dbo.A 6"),
            Batch("EXEC dbo.A 5; EXEC dbo.A 6", 0, 3.5, 5),
        ]);

        Assert.Equal([new("dbo.A", 3), InBatch, new("dbo.A", 3), InBatch], rows.Take(4).Select(r => r.Nesting));

        // Without a gap: the values say which call is the batch's own first one.
        rows = TraceCalls.Resolve(
        [
            Module("A", 0.05, 0.1, 1, "EXEC dbo.A 5"), Module("A", 0.3, 0.1, 2, "EXEC dbo.A 1"), Module("A", 0.2, 0.3, 3, "EXEC dbo.A 6"),
            Batch("EXEC dbo.A 5; EXEC dbo.A 6", 0, 0.9, 4),
        ]);

        Assert.Equal([InBatch, new("dbo.A", 3), InBatch], rows.Take(3).Select(r => r.Nesting));
    }

    // Seen on SQL Server 2019: a statement stamped as ending before its procedure, and its batch, began
    // was tied to neither, and named its procedure as the event does, without the schema.
    [Theory]
    [InlineData(0.05)]
    [InlineData(0.3)]
    [InlineData(0.69)]
    public void AShortStatement_IsItsProcedures_WhereverInTheMillisecondItRan(double procedureMs)
    {
        AssertAtEveryPhase([new("dbo.Elsewhere", 2), new(CallNesting.Client, 1)], at =>
        [
            Statement("Elsewhere", "SELECT V FROM dbo.OnlyInOther WHERE Id = @Id", at + 0.648, 0.046, 1),
            Module("Elsewhere", at + 0.697 - procedureMs, procedureMs, 2, "EXEC dbo.Elsewhere 1"), Batch("EXEC dbo.Elsewhere 1", at, 0.702, 3),
        ]);
    }

    [Fact]
    public void TheFirstStatementsOfAShortRpc_AreItsProcedures_WhereverInTheMillisecondTheyRan()
    {
        var fails = new CallNesting("trace.Fails", 2);
        AssertAtEveryPhase([fails, fails, fails, new(CallNesting.Client, 1)], at =>
        [
            Statement("Fails", "IF @How = 1", at + 0.02, 0.001, 1), Statement("Fails", "IF @How = 2", at + 0.022, 0.001, 2), Statement("Fails", "END CATCH", at + 0.1, 0.002, 8),
            Module("Fails", at + 0.015, 0.09, 9), Rpc("trace.Fails", at, 0.118, 10) with { Statement = "exec trace.Fails @How=3" },
        ]);
    }

    [Fact]
    public void AStatementOfANestedCall_IsThatCalls_WhereverInTheMillisecondItRan() =>
        AssertAtEveryPhase([new("trace.Inner", 3), new("trace.Outer", 2), new(CallNesting.Client, 1)], at =>
        [
            Statement("Inner", "SELECT 1", at + 0.05, 0.1, 1), Module("Inner", at + 0.04, 0.12, 2, "EXEC trace.[Inner] @Id = @CustId"),
            Statement("Outer", "EXEC trace.[Inner] @Id = @CustId", at + 0.03, 0.14, 3), Module("Outer", at + 0.02, 0.16, 4, "EXEC trace.[Outer] 7"),
            Batch("EXEC trace.[Outer] 7", at, 0.2, 5),
        ]);

    // The same events from 200 points of the millisecond: the rows are nested so at each of them.
    private static void AssertAtEveryPhase(CallNesting[] expected, Func<double, SpTraceEvent[]> events)
    {
        var wrong = new List<string>();
        for (int i = 0; i < 200; i++)
        {
            var nesting = TraceCalls.Resolve(events(i * 0.005), Everything).Select(r => r.Nesting).ToList();
            if (!nesting.SequenceEqual(expected))
                wrong.Add($"{i * 0.005:0.000}: {string.Join(", ", nesting)}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} of 200, the first at {wrong.FirstOrDefault()}");
    }

    [Fact]
    public void ANestedCall_DoesntTakeThePlaceOfTheBatchsOwn_ThatWasntCaptured()
    {
        // The batch's own A 1 is missing. B's has its name and value, but isn't written as the batch has it.
        var rows = TraceCalls.Resolve([Module("A", 0.3, 0.1, 1, "EXEC A 1"), Module("B", 0.2, 0.3, 2, "EXEC dbo.B 2"), Batch("EXEC dbo.A 1; EXEC dbo.B 2", 0, 0.9, 3)]);

        Assert.Equal([new("dbo.B", 3), InBatch], rows.Take(2).Select(r => r.Nesting));
    }

    [Theory]
    [InlineData("EXEC dbo.A 1;  EXEC dbo.B 2 ;", "EXEC dbo.A 1", "EXEC dbo.B 2")]
    [InlineData("EXEC dbo.A 1 ;\n\tEXEC dbo.B 2\n", "EXEC dbo.A 1 ;", "\tEXEC dbo.B 2\n")]
    [InlineData("EXEC dbo.A 1 EXEC dbo.B 2", "EXEC dbo.A 1;", " EXEC dbo.B 2;")]   // a semicolon of the event's own
    public void SemicolonsAndSpacesAroundACall_DontMatter(string sql, string first, string second)
    {
        SpTraceEvent[] calls = [Module("A", 0.1, 0.2, 1, first), Module("B", 0.4, 0.2, 2, second)];

        Assert.All(TraceCalls.Resolve([.. calls, Batch(sql, 0, 0.9, 3)]).Take(2), r => Assert.Equal(InBatch, r.Nesting));
        var rpc = Rpc("sp_executesql", 0, 0.9, 3) with { Statement = $"exec sp_executesql N'{sql}'", Result = "OK" };
        Assert.All(TraceCalls.Resolve([.. calls, rpc]).Take(2), r => Assert.Equal(InBatch, r.Nesting));
    }

    [Theory]
    [InlineData("EXEC dbo.B; EXEC dbo.A; EXEC dbo.C")]          // one of them wasn't captured
    [InlineData("EXEC dbo.C; EXEC dbo.A")]                      // not those that ran
    [InlineData("IF @f = 1 EXEC dbo.B; EXEC dbo.A")]            // which ran isn't known
    [InlineData("EXEC dbo.A")]                                  // A is its only call, so B is A's
    public void WhereTheTextDoesntLineUp_TheTimesDecide(string sql)
    {
        var rows = TraceCalls.Resolve([Module("B", 0.1, 0.2, 1), Module("A", 0.4, 0.2, 2), Batch(sql, 0, 0.9, 3)]);

        Assert.Contains(rows[0].Nesting.CalledBy, new[] { "A", "dbo.A" });
    }

    [Fact]
    public void ACallThatSurelyRanInsideAnother_IsNotMovedOut_WhateverTheTextSays()
    {
        // B ended 5 ms after A began, and A's second call wasn't captured.
        var nesting = Resolve(Module("B", 3, 3, 1), Module("A", 1, 10, 2), Batch("EXEC dbo.B; EXEC dbo.A", 0, 12, 3));

        Assert.Equal(new CallNesting("A", 3), nesting[0]);
    }

    [Fact]
    public void ManyShortCallsInABatch_AreAllTheBatchs()
    {
        var events = Enumerable.Range(0, 300).Select(i => Module("A", i * 0.01, 0.005, i + 1, $"EXEC dbo.A {i}")).ToList();
        events.Add(Batch(string.Join("; ", Enumerable.Range(0, 300).Select(i => $"EXEC dbo.A {i}")), 0, 3.5, 301));

        Assert.All(TraceCalls.Resolve(events).Take(300), r => Assert.Equal(InBatch, r.Nesting));
    }
}
