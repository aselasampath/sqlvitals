using SqlVitals.Engine.History;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Regressions;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Regressions;

/// <summary>
/// A query slowed by blocking or disk uses little CPU (#287): the history keeps it for its duration,
/// from the server's totals through the file, so Query Regressions can report it.
/// </summary>
public sealed class LowCpuRegressionTests : IDisposable
{
    private static readonly DateTime Baseline = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Recent   = Baseline.AddDays(7);

    private readonly string _dir = Directory.CreateTempSubdirectory("SqlVitalsLowCpu").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void AQueryThatGotSlowWithoutUsingCpu_IsFoundFromTheHistory()
    {
        var path = Path.Combine(_dir, "history.db");
        using (var store = new HistoryStore(path))
        {
            store.Open();
            Record(store, Baseline, blockedElapsedUs: 4_000_000);
            Record(store, Recent, blockedElapsedUs: 900_000_000);
        }

        var reader = new HistoryReader(path);
        IEnumerable<HistoryQueryTotals> Read(DateTime from) => reader.ReadQueryTotals(HistoryStoreTests.Conn.Id, from, from.AddHours(1));
        var found = QueryRegressionDetector.Detect(QueryRegressionDetector.FromHistory(Read(Baseline), Read(Recent)), RegressionCriteria.Default);

        var regression = Assert.Single(found);
        Assert.Equal("0xBLOCKED", regression.QueryKey);
        Assert.True(regression is { DurationRegressed: true, CpuRegressed: false }, regression.ToString());
    }

    // Code review: periods recorded by CPU alone (before 0.96.0) are told from those recorded since.
    [Fact]
    public void TheMostQueriesASnapshotHolds_TellHowItWasRecorded()
    {
        var path = Path.Combine(_dir, "history.db");
        using (var store = new HistoryStore(path))
        {
            store.Open();
            Record(store, Recent, blockedElapsedUs: 900_000_000);
        }

        IHistoryReader reader = new HistoryReader(path);
        Assert.InRange(reader.ReadMostQueriesPerSnapshot(HistoryStoreTests.Conn.Id, Recent, Recent.AddHours(1)), HistoryRecorder.TopQueries + 1, HistoryRecorder.TopQueries * 3);
        Assert.Equal(0, reader.ReadMostQueriesPerSnapshot(HistoryStoreTests.Conn.Id, Baseline, Baseline.AddHours(1)));
    }

    // One interval in which 40 queries used more CPU than the blocked one, none of them for as long.
    private static void Record(HistoryStore store, DateTime at, long blockedElapsedUs)
    {
        var tracker = new HistoryDetailTracker();
        tracker.Add(Snap(at, []), HistoryRecorder.TopQueries);
        List<QueryTotals> ran = [.. Enumerable.Range(0, 40).Select(i => new QueryTotals($"0x{i:00}", 100, 50_000, 60_000, 500, 0, at.AddMinutes(1))),
                                 new QueryTotals("0xBLOCKED", 100, 2_000, blockedElapsedUs, 3, 0, at.AddMinutes(1))];
        var detail = tracker.Add(Snap(at.AddMinutes(5), ran), HistoryRecorder.TopQueries)!;
        store.Write([new DetailRecord(HistoryStoreTests.Conn, at.AddMinutes(5), detail, [])]);
    }

    private static HistoryDetailSnapshot Snap(DateTime time, IReadOnlyList<QueryTotals> queries) =>
        new(time, Baseline.AddDays(-30), [], [], queries, null);
}
