-- Data and log files with how they grow (#294), for the databases whose files can grow. TempDB has its own check;
-- FILESTREAM and memory-optimized containers (type 2) don't grow by a setting. A database whose files the login
-- can't see (sys.master_files needs VIEW ANY DEFINITION) has one row, without a file.
SELECT d.name                                            AS DatabaseName,
       f.name                                            AS FileName,
       CAST(f.type AS INT)                               AS FileType,
       CAST(f.size AS BIGINT) * 8 / 1024                 AS SizeMb,
       CAST(f.is_percent_growth AS INT)                  AS IsPercentGrowth,
       CAST(f.growth AS BIGINT)                          AS Growth,
       CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END  AS InAvailabilityGroup
FROM sys.databases d
LEFT JOIN sys.master_files f ON f.database_id = d.database_id AND f.type IN (0, 1)
WHERE d.database_id <> 2
  AND d.source_database_id IS NULL
  AND d.state = 0
  AND d.is_read_only = 0
