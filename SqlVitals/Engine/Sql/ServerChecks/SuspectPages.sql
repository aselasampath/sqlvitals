-- The pages SQL Server met damaged (#289), and those since restored or repaired (msdb keeps 1,000 rows at most).
-- Only rows since the database was created: an id is used again after a database is dropped, and tempdb is made
-- again at each start. A database that is gone has no row in sys.databases, so its pages are left out.
SELECT d.name                                 AS DatabaseName,
       CAST(sp.file_id AS INT)                AS FileId,
       f.name                                 AS FileName,
       CAST(sp.page_id AS BIGINT)             AS PageId,
       CAST(sp.event_type AS INT)             AS EventType,
       CAST(sp.error_count AS INT)            AS ErrorCount,
       sp.last_update_date                    AS LastSeen
FROM msdb.dbo.suspect_pages sp
JOIN sys.databases d ON d.database_id = sp.database_id AND sp.last_update_date >= d.create_date
LEFT JOIN sys.master_files f ON f.database_id = sp.database_id AND f.file_id = sp.file_id
