using SqlVitals.Engine.Tracing;

namespace SqlVitals.Engine.Tests.Tracing;

/// <summary>A captured call's real values (#308), read out of the statement the trace has.</summary>
public class CallTextReaderTests
{
    private static string? Line(string sql) => CallTextReader.Read(sql)?.Line;

    [Theory]
    [InlineData("exec dbo.usp_X @Id=8812,@Name=N'O''Brien, é中',@Code='a,b'", "@Id=8812, @Name=N'O''Brien, é中', @Code='a,b'")]
    [InlineData("exec dbo.usp_X @D='2026-01-02 03:04:05',@B=0x01AB,@M=-12.50,@F=-1.5E0,@N=NULL", "@D='2026-01-02 03:04:05', @B=0x01AB, @M=-12.50, @F=-1.5E0, @N=NULL")]
    [InlineData("EXEC [dbo].[usp X] 8812, default", "8812, default")]
    [InlineData("dbo.usp_X 8813, N'noexec'", "8813, N'noexec'")]
    [InlineData("exec dbo.usp_X", "")]
    public void AProceduresParameters_AreReadAsWritten(string sql, string expected)
    {
        var call = CallTextReader.Read(sql)!;

        Assert.True(call.IsOneCall);
        Assert.Equal(expected, call.Line);
        Assert.All(call.Parameters, p => Assert.True(p.IsValue));
    }

    [Fact]
    public void AnOutputParameter_ShowsWhatTheTraceDeclaredForIt() =>
        Assert.Equal("@I=1, @O=42 OUTPUT", Line("declare @p8 int\nset @p8=42\nexec dbo.usp_X @I=1,@O=@p8 output\nselect @p8"));

    [Fact]
    public void ATableValuedParameter_SaysHowManyRows() =>
        Assert.Equal("@T=(table: 2 rows)", Line("declare @p1 dbo.Ids\ninsert into @p1 values(1,N'o''x')\ninsert into @p1 values(2,N'b')\n\nexec dbo.usp_T @T=@p1"));

    [Theory]
    [InlineData("exec sp_executesql N'SELECT Name FROM dbo.Customers WHERE Code = @p0',N'@p0 nvarchar(6)',@p0=N'C00017'")]
    [InlineData("exec sp_executesql N'SELECT Name FROM dbo.Customers WHERE Code = @p0',N'@p0 nvarchar(6)',N'C00017'")]
    [InlineData("declare @p1 int\nset @p1=3\nexec sp_prepexec @p1 output,N'@p0 nvarchar(6)',N'SELECT Name FROM dbo.Customers WHERE Code = @p0',@p0=N'C00017'\nselect @p1")]
    public void AParameterisedQuery_IsTheQuery_ThenItsValues(string sql)
    {
        var call = CallTextReader.Read(sql)!;

        Assert.False(call.IsOneCall);
        Assert.Empty(call.Calls);
        Assert.Equal("SELECT Name FROM dbo.Customers WHERE Code = @p0 · @p0=N'C00017'", call.Line);
    }

    // How EF Core's FromSql and Dapper's Execute send a procedure: the call names the driver's parameter, not a value.
    [Fact]
    public void ExecInsideSpExecutesql_IsTheProceduresCall_WithTheRealValues()
    {
        var call = CallTextReader.Read("exec sp_executesql N'EXEC dbo.usp_X @CustId = @p0, @From = @p1',N'@p0 int,@p1 datetime2(7)',@p0=8812,@p1='2026-01-01'")!;

        Assert.True(call.IsOneCall);
        Assert.Equal("dbo.usp_X", call.Calls[0].Procedure);
        Assert.Equal("@CustId=8812, @From='2026-01-01'", call.Line);
    }

    [Fact]
    public void APreparedStatementRunByItsHandle_SaysSo() =>
        Assert.Equal("(prepared statement 3) · @c='C00002'", Line("exec sp_execute 3,@c='C00002'"));

    [Theory]
    [InlineData("EXEC dbo.usp_B @Id = @CustId", "@Id=@CustId (variable)")]
    [InlineData("EXEC dbo.usp_B @Id = @@SPID", "@Id=@@SPID (variable)")]
    [InlineData("DECLARE @i int = 5; EXEC dbo.usp_B @Id = @i", "@Id=5")]
    [InlineData("DECLARE @i int; SET @i = 5; EXEC dbo.usp_B @i", "5")]
    [InlineData("DECLARE @i int; EXEC dbo.usp_B @i", "NULL")]
    [InlineData("DECLARE @i int = 5; SET @i += 1; EXEC dbo.usp_B @i", "@i (variable)")]
    [InlineData("DECLARE @i int = 5; SET @i = @i + 1; EXEC dbo.usp_B @i", "@i (variable)")]
    [InlineData("DECLARE @d datetime = GETDATE(); EXEC dbo.usp_B @d", "@d (variable)")]
    public void AVariable_IsAValueOnlyWhenTheTextSaysWhatItHolds(string sql, string expected)
    {
        Assert.Equal(expected, Line(sql));
        Assert.Equal(expected.EndsWith("(variable)", StringComparison.Ordinal), !CallTextReader.Read(sql)!.Parameters[0].IsValue);
    }

    [Theory]
    [InlineData("DECLARE @i int = 1; SELECT @i = MAX(Id) FROM dbo.T; EXEC dbo.usp_B @i")]
    [InlineData("DECLARE @i int = 1; IF @@SPID > 5 SET @i = 2; EXEC dbo.usp_B @i")]
    [InlineData("DECLARE @i int = 1; WHILE @i < 9 BEGIN EXEC dbo.usp_B @i; SET @i = @i + 1; END")]
    [InlineData("DECLARE @i int = 1; EXEC dbo.usp_A @i OUTPUT; EXEC dbo.usp_B @i")]
    [InlineData("DECLARE @i int = 1; EXEC @i = dbo.usp_A; EXEC dbo.usp_B @i")]
    public void AVariableSomethingElseMayHaveSet_IsNotKnown(string sql) =>
        Assert.False(CallTextReader.Read(sql)!.Calls[^1].Parameters[0].IsValue);

    [Fact]
    public void SsmsExecuteProcedure_IsOneCall() =>
        Assert.True(CallTextReader.Read("USE [SalesDb]\nDECLARE @return_value int\nEXEC @return_value = [dbo].[usp_X] @CustId = 8812\nSELECT 'Return Value' = @return_value")!.IsOneCall);

    [Theory]
    [InlineData("EXEC dbo.A 1; EXEC dbo.B 2", 2)]
    [InlineData("SELECT * FROM dbo.T; EXEC dbo.A 1", 1)]
    [InlineData("INSERT INTO #t EXEC dbo.A 1", 1)]
    [InlineData("SELECT 1 -- EXEC dbo.A", 0)]
    [InlineData("EXEC('SELECT 5')", 0)]
    [InlineData("CREATE PROCEDURE dbo.P AS EXEC dbo.A", 0)]
    public void ABatchThatDoesMore_IsNotOneCall(string sql, int calls)
    {
        var read = CallTextReader.Read(sql)!;

        Assert.False(read.IsOneCall);
        Assert.Equal(calls, read.Calls.Count);
        Assert.Equal(SqlVitals.Engine.Scripting.SqlPreview.Line(sql), read.Line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("exec dbo.usp_X @Name=N'cut off")]
    [InlineData("this is not sql (")]
    public void WhatCantBeParsed_IsNull(string? sql) => Assert.Null(CallTextReader.Read(sql));

    [Fact]
    public void AVeryLongText_IsNotParsed() =>
        Assert.Null(CallTextReader.Read("EXEC dbo.A '" + new string('x', CallTextReader.MaxTextLength) + "'"));

    [Fact]
    public void LongValues_AreCutInTheGrid_AndWholeInTheParameter()
    {
        var call = CallTextReader.Read($"exec dbo.A @X='{new string('x', 5000)}'")!;

        Assert.Equal(CallText.MaxLineLength + 1, call.Line.Length);
        Assert.Equal(5002, call.Parameters[0].Text.Length);
    }
}
