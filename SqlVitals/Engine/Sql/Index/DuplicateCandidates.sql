-- The rowstore indexes of the connection's database that could duplicate each other (#292): those of user
-- tables with a nonclustered index and at least one more, each with its size, use and options. Disabled,
-- hypothetical, columnstore, XML, spatial and hash indexes are never compared. A memory-optimized table's
-- indexes aren't either: they take no pages, and are dropped by ALTER TABLE. A table under a schema change
-- holds this up, so it gives up after 2 s: the page's other lists don't need it.
SET LOCK_TIMEOUT 2000;
SELECT DB_NAME() AS DatabaseName,
    OBJECT_SCHEMA_NAME(ix.object_id) AS SchemaName,
    OBJECT_NAME(ix.object_id) AS TableName,
    ix.object_id AS ObjectId, ix.index_id AS IndexId, ix.name AS IndexName,
    CAST(ix.type AS INT) AS IndexType,
    CAST(ISNULL(ix.is_unique,0) AS BIT) AS IsUnique,
    CAST(ISNULL(ix.is_primary_key,0) AS BIT) AS IsPrimaryKey,
    CAST(ISNULL(ix.is_unique_constraint,0) AS BIT) AS IsUniqueConstraint,
    ix.filter_definition AS FilterDefinition,
    ix.data_space_id AS DataSpaceId,
    ISNULL(sz.ReservedKb,0) AS SizeKb,
    -- One setting for the whole index, or each partition's when they differ.
    CASE WHEN sz.LowestCompression=sz.HighestCompression THEN CAST(sz.LowestCompression AS NVARCHAR(MAX))
         ELSE (SELECT CONCAT(pn.partition_number,':',pn.data_compression,' ')
               FROM sys.partitions pn
               WHERE pn.object_id=ix.object_id AND pn.index_id=ix.index_id
               ORDER BY pn.partition_number FOR XML PATH('')) END AS Compression,
    ISNULL(ius.user_seeks+ius.user_scans+ius.user_lookups,0) AS Reads,
    ISNULL(ius.user_updates,0) AS Writes,
    GETDATE() AS CaptureTime
FROM sys.indexes ix
JOIN sys.objects o ON o.object_id=ix.object_id
LEFT JOIN (
    SELECT p.object_id, p.index_id,
        CAST(SUM(ps.reserved_page_count)*8 AS BIGINT) AS ReservedKb,
        CAST(MIN(p.data_compression) AS INT) AS LowestCompression,
        CAST(MAX(p.data_compression) AS INT) AS HighestCompression
    FROM sys.partitions p
    JOIN sys.dm_db_partition_stats ps ON ps.partition_id=p.partition_id
    GROUP BY p.object_id, p.index_id
) sz ON sz.object_id=ix.object_id AND sz.index_id=ix.index_id
LEFT JOIN sys.dm_db_index_usage_stats ius
    ON ius.object_id=ix.object_id AND ius.index_id=ix.index_id AND ius.database_id=DB_ID()
WHERE o.type='U' AND o.is_ms_shipped=0
  AND ISNULL(OBJECTPROPERTY(ix.object_id,'TableIsMemoryOptimized'),0)=0
  AND ix.type IN (1,2) AND ix.is_disabled=0 AND ix.is_hypothetical=0
  AND EXISTS (SELECT 1 FROM sys.indexes nc
              WHERE nc.object_id=ix.object_id AND nc.type=2 AND nc.is_disabled=0 AND nc.is_hypothetical=0
                AND EXISTS (SELECT 1 FROM sys.indexes other
                            WHERE other.object_id=nc.object_id AND other.index_id<>nc.index_id
                              AND other.type IN (1,2) AND other.is_disabled=0 AND other.is_hypothetical=0))
ORDER BY ix.object_id, ix.index_id
