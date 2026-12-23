using System.Text.Json.Serialization;
using SqlVitals.Engine.TableStatistics;

namespace SqlVitals.Engine.Models;

/// <summary>Statistics with rows changed since they were last updated.</summary>
/// <param name="LastUpdated">Null when the statistic has never been updated (built on an empty table); so are the next three.</param>
public record StaleStatistic(
    string    SchemaName,
    string    TableName,
    string    StatisticsName,
    DateTime? LastUpdated,
    int?      DaysOld,
    long?     RowsInTable,
    long?     RowsSampled,
    double    SamplePct,
    long      ModificationsSinceLastUpdate,
    bool      IsIncremental,
    bool      AutoCreated,
    bool      UserCreated,
    string    DatabaseName,
    DateTime  CaptureTime
)
{
    /// <summary>The database's compatibility level, which picks the rule for automatic updates (#286); null when it couldn't be read.</summary>
    public int? CompatibilityLevel { get; init; }

    /// <summary>AUTO_UPDATE_STATISTICS is on for the database; null when it couldn't be read.</summary>
    public bool? AutoUpdateOn { get; init; }

    /// <summary>NORECOMPUTE is set: SQL Server never updates it by itself.</summary>
    public bool NoRecompute { get; init; }

    /// <summary>The changes that start an automatic update, by Table Statistics' rule; null when its row count is unknown.</summary>
    [JsonIgnore]
    public double? Threshold => RowsInTable is { } rows ? StatisticsFindings.AutoUpdateThreshold(rows, CompatibilityLevel) : null;

    /// <summary>It has more changes than <see cref="Threshold"/>; never when that is unknown.</summary>
    [JsonIgnore]
    public bool IsPastThreshold =>
        RowsInTable is { } rows && StatisticsFindings.IsPastAutoUpdate(rows, ModificationsSinceLastUpdate, CompatibilityLevel);

    /// <summary>Changes divided by the threshold: 1 is at it. Null when that is unknown.</summary>
    [JsonIgnore]
    public double? TimesThreshold => ModificationsSinceLastUpdate / Threshold;
}
