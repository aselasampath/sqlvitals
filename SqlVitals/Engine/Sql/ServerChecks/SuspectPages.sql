-- The pages SQL Server met damaged (#289), and those since restored or repaired (msdb keeps 1,000 rows at most).
-- A row older than the database's last clean DBCC CHECKDB is left out: that read every page and found none damaged.
-- An older row can belong to a dropped database whose id is used again, but create_date can't tell: a rename moves it
-- too, and would hide real damage. Only tempdb, made again at each start and never renamed, goes by it. A database
-- that is gone has no row in sys.databases, so its pages are left out.
SELECT d.name                                 AS DatabaseName,
       CAST(sp.file_id AS INT)                AS FileId,
       f.name                                 AS FileName,
       CAST(sp.page_id AS BIGINT)             AS PageId,
       CAST(sp.event_type AS INT)             AS EventType,
       CAST(sp.error_count AS INT)            AS ErrorCount,
       sp.last_update_date                    AS LastSeen
FROM msdb.dbo.suspect_pages sp
JOIN sys.databases d ON d.database_id = sp.database_id
LEFT JOIN sys.master_files f ON f.database_id = sp.database_id AND f.file_id = sp.file_id
CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS DATETIME) AS LastGood) checked
WHERE (d.database_id <> 2 OR sp.last_update_date >= d.create_date)
  AND (checked.LastGood IS NULL OR sp.last_update_date > checked.LastGood)
