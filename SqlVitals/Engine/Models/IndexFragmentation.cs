namespace SqlVitals.Engine.Models;

/// <summary>Index fragmentation data from dm_db_index_physical_stats.</summary>
/// <param name="RecordCount">The partition's stored row count (dm_db_partition_stats); null when the server gave none.</param>
public record IndexFragmentation(
    string   SchemaName,
    string   TableName,
    string?  IndexName,
    string   IndexType,
    double   FragmentationPercent,
    long     PageCount,
    long?    RecordCount,
    string   DatabaseName,
    string   RecommendedAction,   // No Action Needed / Reorganize / Rebuild
    DateTime CaptureTime
);
