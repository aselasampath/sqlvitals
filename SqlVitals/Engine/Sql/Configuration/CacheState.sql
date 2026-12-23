-- What says cached config checks still hold (#261), read before they are shown: one row of cheap catalog reads.
-- @@VERSION and tempdb's create_date change on an upgrade or a restart (the processors and memory with them);
-- the connection's database is the one marked current; VIEW SERVER STATE (or, from SQL Server 2022, VIEW SERVER
-- PERFORMANCE STATE alone) decides whether the processors and memory can be read, so a GRANT is seen at once, and
-- when either is held the repository reads them too (Hardware.sql: process affinity and hot-added memory change
-- them without a restart); and the three options (value and value_in_use, so a change
-- before RECONFIGURE counts), each database's options and TempDB's data files are what the checks look at,
-- and change while the server runs. Every login can read these, as it can read the checks' own queries.
-- Lists are summed over each row's own hash: CHECKSUM_AGG over CHECKSUM cancels out when two rows change alike,
-- as when a script gives several files the same growth.
SELECT @@VERSION                                                          AS Version,
       -- Not compared, only read: whether the server has the figures below 2016 SP2 it lacks (LastGoodCheckDbTime, logs).
       CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128))            AS ProductVersion,
       (SELECT create_date FROM sys.databases WHERE database_id = 2)      AS StartedAt,
       DB_NAME()                                                          AS DatabaseName,
       ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'), 0)     AS ServerState,
       ISNULL(CASE WHEN CAST(SERVERPROPERTY('ProductMajorVersion') AS INT) >= 16
                   THEN HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER PERFORMANCE STATE') END, 0) AS PerformanceState,
       (SELECT CHECKSUM_AGG(CHECKSUM(configuration_id, CAST(value AS BIGINT), CAST(value_in_use AS BIGINT)))
        FROM sys.configurations
        WHERE name IN (N'max degree of parallelism', N'cost threshold for parallelism', N'max server memory (MB)')) AS Options,
       (SELECT COUNT(*) FROM sys.databases WHERE source_database_id IS NULL) AS Databases,
       (SELECT SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(database_id, '|', name, '|', compatibility_level, '|', is_auto_shrink_on, '|', page_verify_option)), 1, 6) AS BIGINT))
        FROM sys.databases
        WHERE source_database_id IS NULL)                                 AS DatabaseOptions,
       (SELECT COUNT(*) FROM tempdb.sys.database_files WHERE type = 0)    AS TempDbFiles,
       (SELECT SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(file_id, '|', name, '|', physical_name, '|', size, '|', is_percent_growth, '|', growth)), 1, 6) AS BIGINT))
        FROM tempdb.sys.database_files
        WHERE type = 0)                                                   AS TempDbFileSizes,
       -- The connected database's constraints (#293): switched off, or back on without checking the rows.
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(object_id, '|', name, '|', is_disabled, '|', is_not_trusted, '|', is_not_for_replication, '|', CONVERT(VARCHAR(30), modify_date, 126))), 1, 6) AS BIGINT)), 0)
        FROM sys.foreign_keys)                                            AS ForeignKeys,
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(object_id, '|', name, '|', is_disabled, '|', is_not_trusted, '|', is_not_for_replication, '|', CONVERT(VARCHAR(30), modify_date, 126))), 1, 6) AS BIGINT)), 0)
        FROM sys.check_constraints)                                       AS CheckConstraints,
       ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) AS SeesAllTables,
       ISNULL(HAS_PERMS_BY_NAME('msdb.dbo.suspect_pages', 'OBJECT', 'SELECT'), 0) AS SeesSuspectPages,
       -- Each database's last clean CHECKDB and its age in days (#289), which the checks show.
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(d.database_id, '|', d.state, '|', d.is_read_only, '|', d.replica_id, '|', CONVERT(VARCHAR(30), checked.LastGood, 126), '|', DATEDIFF(HOUR, checked.LastGood, GETDATE()) / 24)), 1, 6) AS BIGINT)), 0)
        FROM sys.databases d
        CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS DATETIME) AS LastGood) checked
        WHERE d.source_database_id IS NULL AND d.database_id <> 2)        AS LastChecks,
       -- How every file grows (#294), and the size of those the checks judge by it: percentage growth and logs (#295).
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(database_id, '|', file_id, '|', type, '|', name, '|', is_percent_growth, '|', growth, '|', CASE WHEN is_percent_growth = 1 OR type = 1 THEN size END)), 1, 6) AS BIGINT)), 0)
        FROM sys.master_files
        WHERE database_id <> 2 AND type IN (0, 1))                        AS FileGrowth
