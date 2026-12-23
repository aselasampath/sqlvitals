using System.Text.Json.Serialization;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Models;

/// <summary>A missing index suggestion from the DMV.</summary>
public record MissingIndex(
    string   DatabaseName,
    string   SchemaName,
    string   TableName,
    string?  EqualityColumns,
    string?  InequalityColumns,
    string?  IncludedColumns,
    long     UniqueCompiles,
    long     UserSeeks,
    long     UserScans,
    DateTime? LastUserSeek,
    DateTime? LastUserScan,
    double   AvgTotalUserCost,
    double   AvgUserImpact,
    double   ImpactScore,
    string   Severity,           // CRITICAL / WARNING / INFO, from MissingIndexAdvice
    string   CreateIndexStatement,
    DateTime CaptureTime
)
{
    /// <summary>How it compares with the table's existing indexes (#285).</summary>
    public MissingIndexMatch Match { get; init; }

    /// <summary>The index that covers it, or that would once extended; null for none.</summary>
    public string? ExistingIndex { get; init; }

    /// <summary>The key columns <see cref="ExistingIndex"/> lacks, quoted; null for none.</summary>
    public string? KeyColumnsToAdd { get; init; }

    /// <summary>The columns <see cref="ExistingIndex"/> would need to include, quoted; null for none.</summary>
    public string? IncludeColumnsToAdd { get; init; }

    /// <summary>How many other suggestions on the table one index could serve together with this one.</summary>
    public int OverlappingOthers { get; init; }

    /// <summary>The comparison in a line: "Extend IX_Orders_Customer: key [Status]; include [Total]".</summary>
    [JsonIgnore]
    public string Comparison => ScriptText.OneLine((Match switch
    {
        MissingIndexMatch.Covered => $"Covered by {ExistingIndex}",
        MissingIndexMatch.Extend  => $"Extend {ExistingIndex}: " + ColumnsToAdd,
        MissingIndexMatch.New     => "New",
        _                         => "Not compared",
    }) + (OverlappingOthers > 0 ? $" · overlaps {OverlappingOthers} other suggestion{(OverlappingOthers == 1 ? "" : "s")}" : ""));

    /// <summary>"key [Status]; include [Total]".</summary>
    [JsonIgnore]
    public string ColumnsToAdd => string.Join("; ", new[]
    {
        KeyColumnsToAdd is null ? null : "key " + KeyColumnsToAdd,
        IncludeColumnsToAdd is null ? null : "include " + IncludeColumnsToAdd,
    }.OfType<string>());
}

/// <summary>An index that is being maintained but never read.</summary>
public record UnusedIndex(
    string   DatabaseName,
    string   SchemaName,
    string   TableName,
    string   IndexName,
    string   IndexType,
    bool     IsUnique,
    bool     IsPrimaryKey,
    bool     IsUniqueConstraint,
    long     UserSeeks,
    long     UserScans,
    long     UserLookups,
    long     UserUpdates,
    DateTime? LastUserSeek,
    DateTime? LastUserScan,
    DateTime? LastUserUpdate,
    long     TotalReads,
    long     TableRows,
    DateTime CaptureTime
);
