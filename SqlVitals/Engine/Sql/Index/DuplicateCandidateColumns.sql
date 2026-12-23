-- The columns of the indexes DuplicateCandidates.sql lists (#292), a row per column. An included column, and a
-- partitioning column that isn't in the key, have key_ordinal 0. partition_ordinal is above 0 for the
-- partitioning column, in the key or not.
SET LOCK_TIMEOUT 2000;
SELECT ic.object_id AS ObjectId, ic.index_id AS IndexId,
    c.name AS ColumnName,
    CAST(ic.key_ordinal AS INT) AS KeyOrdinal,
    CAST(ic.partition_ordinal AS INT) AS PartitionOrdinal,
    CAST(ISNULL(ic.is_descending_key,0) AS BIT) AS IsDescending
FROM sys.index_columns ic
JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
JOIN sys.objects o ON o.object_id=ic.object_id
WHERE o.type='U' AND o.is_ms_shipped=0
  AND EXISTS (SELECT 1 FROM sys.indexes nc WHERE nc.object_id=ic.object_id AND nc.type=2 AND nc.is_disabled=0 AND nc.is_hypothetical=0)
  AND EXISTS (SELECT 1 FROM sys.indexes ix
              WHERE ix.object_id=ic.object_id AND ix.index_id=ic.index_id
                AND ix.type IN (1,2) AND ix.is_disabled=0 AND ix.is_hypothetical=0)
ORDER BY ic.object_id, ic.index_id, ic.key_ordinal, ic.index_column_id
