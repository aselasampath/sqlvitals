-- What says a cached Table Statistics result still holds (#260), read before it is shown: which database
-- and when it was created (a restore changes it); how many user tables it has and the last one created or
-- altered (modify_date also moves when an index on it is created, altered or rebuilt); and for one table,
-- its own modify_date and its indexes. Catalog views only, under READ UNCOMMITTED, so nothing here waits
-- on a schema change (checked on 2017-2025, #242). With no @ObjectId the table's columns are NULL.
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET LOCK_TIMEOUT 2000;
SELECT DB_ID() AS DatabaseId,
       d.create_date AS CreatedAt,
       (SELECT COUNT(*) FROM sys.tables t WHERE t.is_ms_shipped = 0) AS UserTables,
       (SELECT MAX(t.modify_date) FROM sys.tables t WHERE t.is_ms_shipped = 0) AS TablesChangedAt,
       (SELECT t.modify_date FROM sys.tables t WHERE t.object_id = @ObjectId) AS TableChangedAt,
       CASE WHEN @ObjectId IS NOT NULL THEN (SELECT COUNT(*) FROM sys.indexes i WHERE i.object_id = @ObjectId) END AS IndexCount,
       (SELECT CHECKSUM_AGG(CHECKSUM(i.index_id, i.name, i.type, i.is_disabled, i.has_filter))
        FROM sys.indexes i
        WHERE i.object_id = @ObjectId) AS IndexesChecksum
FROM sys.databases d
WHERE d.database_id = DB_ID()
