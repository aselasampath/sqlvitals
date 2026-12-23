-- The indexes of the tables SQL Server suggests a missing index on (#285), a row per column, to compare the
-- suggestions with. A heap is a row with no column, so a table with no row at all is one whose indexes the
-- login can't see. A partitioning column that isn't in the key has key_ordinal 0, as an included one has.
SELECT OBJECT_SCHEMA_NAME(ix.object_id) AS SchemaName,
    OBJECT_NAME(ix.object_id) AS TableName,
    ix.index_id AS IndexId, ix.name AS IndexName,
    CAST(ix.type AS INT) AS IndexType,
    CAST(ISNULL(ix.is_unique,0) AS BIT) AS IsUnique,
    CAST(CASE WHEN ix.is_primary_key=1 OR ix.is_unique_constraint=1 THEN 1 ELSE 0 END AS BIT) AS BacksConstraint,
    CAST(ISNULL(ix.has_filter,0) AS BIT) AS IsFiltered,
    CAST(ISNULL(ix.is_disabled,0) AS BIT) AS IsDisabled,
    CAST(ISNULL(ix.is_hypothetical,0) AS BIT) AS IsHypothetical,
    c.name AS ColumnName,
    CAST(ISNULL(ic.key_ordinal,0) AS INT) AS KeyOrdinal
FROM sys.indexes ix
LEFT JOIN sys.index_columns ic ON ic.object_id=ix.object_id AND ic.index_id=ix.index_id
LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE ix.object_id IN (SELECT mid.object_id FROM sys.dm_db_missing_index_details mid WHERE mid.database_id=DB_ID())
ORDER BY ix.object_id, ix.index_id, KeyOrdinal, ic.index_column_id
