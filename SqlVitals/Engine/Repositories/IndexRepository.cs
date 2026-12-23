using System.Globalization;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Repositories;

/// <summary>Indexes and statistics: missing and unused indexes, usage, fragmentation and stale statistics. Split from <see cref="WaitStatsRepository"/> (#47).</summary>
public class IndexRepository(SqlTarget target, ServerCapabilitiesCache? capabilities = null) : BaseRepository(target, capabilities), IIndexRepository
{
    // ── 11. Index health ──────────────────────────────────────────────
    public async Task<(IEnumerable<MissingIndex>, IEnumerable<UnusedIndex>)> GetIndexHealthAsync(CancellationToken cancellationToken = default)
    {
        var missingSql = SqlScripts.Get("Index/Missing");

        var unusedSql = SqlScripts.Get("Index/Unused");

        using var conn = CreateConnection();
        var missing = (await Q(conn, missingSql, cancellationToken)).Select(r => new MissingIndex(
            (string)r.DatabaseName, (string)r.SchemaName, (string)r.TableName,
            (string?)r.EqualityColumns, (string?)r.InequalityColumns, (string?)r.IncludedColumns,
            (long)r.UniqueCompiles, (long)r.UserSeeks, (long)r.UserScans,
            (DateTime?)r.LastUserSeek, (DateTime?)r.LastUserScan,
            (double)r.AvgTotalUserCost, (double)r.AvgUserImpact, (double)r.ImpactScore,
            string.Empty, (string)r.CreateIndexStatement, (DateTime)r.CaptureTime)).ToList();

        var unused = (await Q(conn, unusedSql, cancellationToken)).Select(r => new UnusedIndex(
            (string)r.DatabaseName, (string)r.SchemaName, (string)r.TableName,
            (string)r.IndexName, (string)r.IndexType,
            (bool)r.IsUnique, (bool)r.IsPrimaryKey, (bool)r.IsUniqueConstraint,
            (long)r.UserSeeks, (long)r.UserScans, (long)r.UserLookups, (long)r.UserUpdates,
            (DateTime?)r.LastUserSeek, (DateTime?)r.LastUserScan, (DateTime?)r.LastUserUpdate,
            (long)r.TotalReads, (long)r.TableRows, (DateTime)r.CaptureTime));

        // The severity and the comparison are the Engine's (#285), not the query's.
        var existing = missing.Count == 0 ? [] : await ExistingIndexesAsync(cancellationToken);
        return (MissingIndexAdvice.Assess(missing, existing), unused);
    }

    // The indexes of the tables with a suggestion; null when they can't be read (a lock, a permission):
    // the suggestions are still worth showing, as not compared.
    internal async Task<IReadOnlyList<ExistingIndex>?> ExistingIndexesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var conn = CreateConnection();
            return (await Q(conn, SqlScripts.Get("Index/Existing"), cancellationToken))
                // A table the login can't name has no name to match a suggestion's with.
                .Where(r => r.SchemaName is string && r.TableName is string)
                .GroupBy(r => ((string)r.SchemaName, (string)r.TableName, (int)r.IndexId))
                .Select(g =>
                {
                    var first   = g.First();
                    var columns = g.Where(r => r.ColumnName is string).Select(r => (Name: (string)r.ColumnName, Ordinal: (int)r.KeyOrdinal)).ToList();
                    return new ExistingIndex(
                        (string)first.SchemaName, (string)first.TableName, (string?)first.IndexName, (int)first.IndexType,
                        (bool)first.IsUnique, (bool)first.BacksConstraint, (bool)first.IsFiltered, (bool)first.IsDisabled, (bool)first.IsHypothetical,
                        columns.Where(c => c.Ordinal > 0).OrderBy(c => c.Ordinal).Select(c => c.Name).ToList(),
                        columns.Where(c => c.Ordinal == 0).Select(c => c.Name).ToList());
                })
                .ToList();
        }
        catch (WaitStatsException)
        {
            return null;
        }
    }

    // ── Duplicate and overlapping indexes (#292) ──────────────────────
    public async Task<IEnumerable<DuplicateIndex>> GetDuplicateIndexesAsync(CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var indexes = (await Q(conn, SqlScripts.Get("Index/DuplicateCandidates"), cancellationToken))
            // A table the login can't name can't be compared, or scripted.
            .Where(r => r.SchemaName is string && r.TableName is string && r.IndexName is string).ToList();
        if (indexes.Count == 0)
            return [];

        var columns = (await Q(conn, SqlScripts.Get("Index/DuplicateCandidateColumns"), cancellationToken))
            .ToLookup(r => ((int)r.ObjectId, (int)r.IndexId),
                      r => (Name: (string)r.ColumnName, Ordinal: (int)r.KeyOrdinal, Partition: (int)r.PartitionOrdinal, Descending: (bool)r.IsDescending));

        var compared = indexes.Select(r =>
        {
            var own  = columns[((int)r.ObjectId, (int)r.IndexId)].ToList();
            var keys = own.Where(c => c.Ordinal > 0).OrderBy(c => c.Ordinal).ToList();
            var partitionedBy = string.Join(",", own.Where(c => c.Partition > 0).OrderBy(c => c.Partition).Select(c => UnusedIndexDropScript.QuoteName(c.Name)));
            return new ComparedIndex(
                new ExistingIndex((string)r.SchemaName, (string)r.TableName, (string)r.IndexName, (int)r.IndexType, (bool)r.IsUnique,
                                  (bool)r.IsPrimaryKey || (bool)r.IsUniqueConstraint, r.FilterDefinition is string, IsDisabled: false, IsHypothetical: false,
                                  keys.Select(c => c.Name).ToList(), own.Where(c => c.Ordinal == 0).Select(c => c.Name).ToList()),
                keys.Where(c => c.Descending).Select(c => c.Name).ToHashSet(StringComparer.Ordinal),
                (bool)r.IsPrimaryKey, (string?)r.FilterDefinition,
                string.Create(CultureInfo.InvariantCulture, $"{(int)r.DataSpaceId}|{partitionedBy}|{(string?)r.Compression}"),
                (long)r.SizeKb, (long)r.Reads, (long)r.Writes);
        });
        return DuplicateIndexes.Find((string)indexes[0].DatabaseName, compared, (DateTime)indexes[0].CaptureTime);
    }

    // ── 15. Index usage patterns ──────────────────────────────────────
    public async Task<IEnumerable<IndexUsagePattern>> GetIndexUsagePatternsAsync(CancellationToken cancellationToken = default)
    {
        var sql = SqlScripts.Get("Index/UsagePatterns");

        using var conn = CreateConnection();
        return (await Q(conn, sql, cancellationToken)).Select(r => new IndexUsagePattern(
            (string)r.TableName, (string?)r.IndexName, (string)r.IndexType,
            (long)r.UserSeeks, (long)r.UserScans, (long)r.UserLookups, (long)r.UserUpdates,
            (DateTime?)r.LastUserSeek, (DateTime?)r.LastUserScan,
            (DateTime?)r.LastUserLookup, (DateTime?)r.LastUserUpdate,
            (string)r.IndexHealth, (string)r.DatabaseName, (DateTime)r.CaptureTime));
    }

    // ── 16. Index fragmentation ───────────────────────────────────────
    public async Task<IEnumerable<IndexFragmentation>> GetIndexFragmentationAsync(double minFragmentationPercent = 10, long minPageCount = 1000, CancellationToken cancellationToken = default)
    {
        var sql = SqlScripts.Get("Index/Fragmentation");

        using var conn = CreateConnection();
        return (await Q(conn, sql, cancellationToken, new { MinFrag = minFragmentationPercent, MinPageCount = minPageCount })).Select(r =>
        {
            var row = (IDictionary<string, object>)r;
            object? Get(string k) => row.TryGetValue(k, out var v) && v is not DBNull ? v : null;
            return new IndexFragmentation(
                (string)r.SchemaName, (string)r.TableName, (string?)r.IndexName, (string)r.IndexType,
                Convert.ToDouble(Get("FragmentationPercent") ?? 0.0, CultureInfo.InvariantCulture),
                Convert.ToInt64(Get("PageCount") ?? 0L, CultureInfo.InvariantCulture),
                Convert.ToDouble(Get("AvgPageSpaceUsed") ?? 0.0, CultureInfo.InvariantCulture),
                Convert.ToInt64(Get("RecordCount") ?? 0L, CultureInfo.InvariantCulture),
                (string)r.DatabaseName, (string)r.RecommendedAction, (DateTime)r.CaptureTime);
        });
    }

    // ── 18. Stale statistics ──────────────────────────────────────────
    // A statistic built on an empty table and never updated has no date and no row counts, so
    // those read as null. sys.stats.is_incremental is SQL Server 2014+; before that it is 0.
    internal static string StaleStatisticsSql(bool hasIncremental) =>
        StaleStatisticsSqlTemplate.Replace("/*INCREMENTAL*/", hasIncremental ? "s.is_incremental" : "CAST(0 AS BIT)");

    public async Task<IEnumerable<StaleStatistic>> GetStaleStatisticsAsync(CancellationToken cancellationToken = default)
    {
        using var conn = CreateConnection();
        var sql = StaleStatisticsSql(await HasColumnAsync(conn, "sys.stats", "is_incremental", cancellationToken));
        return (await Q(conn, sql, cancellationToken)).Select(r => new StaleStatistic(
            (string)r.SchemaName, (string)r.TableName, (string)r.StatisticsName,
            (DateTime?)r.LastUpdated, (int?)r.DaysOld,
            (long?)r.RowsInTable, (long?)r.RowsSampled, (double?)r.SamplePct ?? 0,
            (long)r.ModificationsSinceLastUpdate,
            (bool)r.IsIncremental, (bool)r.AutoCreated, (bool)r.UserCreated,
            (string)r.DatabaseName, (DateTime)r.CaptureTime)
        {
            CompatibilityLevel = (int?)r.CompatibilityLevel,
            AutoUpdateOn       = (bool?)r.AutoUpdateOn,
            NoRecompute        = (bool?)r.NoRecompute ?? false,
        });
    }

    private static readonly string StaleStatisticsSqlTemplate = SqlScripts.Get("Index/StaleStatistics");
}
