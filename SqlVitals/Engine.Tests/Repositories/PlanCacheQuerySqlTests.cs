using System.Data;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Tests.Repositories;

/// <summary>
/// What the queries fixed in #316 ask the server for. That their answers are right is
/// WorkloadTests' to check, against a server.
/// </summary>
public class PlanCacheQuerySqlTests
{
    private static readonly SqlTarget Page = new("Server=sql01;User ID=vitals;Password=x");

    [Theory]
    [InlineData("ResourceQuery/Cpu")]
    [InlineData("ResourceQuery/Reads")]
    [InlineData("ResourceQuery/HighestReads")]
    public void ResourceQueries_TakeTheDatabaseFromThePlan_AndLeaveSqlVitalsOut(string name)
    {
        var sql = SqlScripts.Get(name);

        Assert.Contains("sys.dm_exec_plan_attributes(qs.plan_handle)", sql);
        Assert.Contains("ISNULL(qt.dbid, pa.dbid) = DB_ID()", sql);
        Assert.Contains($"ISNULL(CHARINDEX(N'{BaseRepository.OwnQueryMarker}', LEFT(qt.text, 4000)), 0) = 0", sql);   // an encrypted module's text is NULL
        // The plans of the top rows only.
        Assert.True(sql.IndexOf("TOP (@TopN)", StringComparison.Ordinal) < sql.IndexOf("sys.dm_exec_query_plan(q.plan_handle)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("History/QueryTexts")]
    [InlineData("PlanCacheHealth/KeyLookup")]
    [InlineData("PlanCacheHealth/MultiPlan")]
    [InlineData("ResourceQuery/ImplicitConversions")]
    public void AnAdHocQuerysDatabase_ComesFromItsPlan(string name) =>
        Assert.Matches(@"DB_NAME\(ISNULL\(\w+\.dbid, pa\.dbid\)\)", SqlScripts.Get(name));

    [Fact]
    public void KeyLookups_AreFoundAsAPlanWritesThem()
    {
        var sql = SqlScripts.Get("PlanCacheHealth/KeyLookup");

        Assert.Contains("LIKE '%Lookup=\"1\"%'", sql);
        Assert.Contains("LIKE '%PhysicalOp=\"RID Lookup\"%'", sql);
        Assert.DoesNotContain("%Key Lookup%", sql);
        // One statement's plan, not its whole batch's, and none of SqlVitals' own.
        Assert.Contains("sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset)", sql);
        Assert.Contains($"ISNULL(CHARINDEX(N'{BaseRepository.OwnQueryMarker}', LEFT(st.text, 4000)), 0) = 0", sql);
    }

    [Fact]
    public void Processes_LogicalReads_AreTheLogicalOnes() =>
        Assert.Contains("r.logical_reads AS LogicalReads", SqlScripts.Get("Session/Processes"));

    [Theory]
    [InlineData(48_000_000L)]
    [InlineData(null)]
    public async Task Fragmentation_RecordsNotRead_AreNotZero(long? records)
    {
        var table = new DataTable();
        foreach (var (column, type) in new (string, Type)[]
                 {
                     ("SchemaName", typeof(string)), ("TableName", typeof(string)), ("IndexName", typeof(string)), ("IndexType", typeof(string)),
                     ("FragmentationPercent", typeof(double)), ("PageCount", typeof(long)), ("RecordCount", typeof(long)),
                     ("DatabaseName", typeof(string)), ("RecommendedAction", typeof(string)), ("CaptureTime", typeof(DateTime)),
                 })
            table.Columns.Add(column, type);
        table.Rows.Add("dbo", "Orders", "IX_Orders_Date", "NONCLUSTERED INDEX", 41.5, 120_000L, (object?)records ?? DBNull.Value, "Sales", "Rebuild", DateTime.Now);
        var conn = new RecordingConnection { Answer = sql => sql.Contains("dm_db_index_physical_stats", StringComparison.Ordinal) ? table : null };

        var row = Assert.Single(await new IndexRepository(Page) { Connect = () => conn }.GetIndexFragmentationAsync());

        Assert.Equal((records, 120_000L), (row.RecordCount, row.PageCount));
    }
}
