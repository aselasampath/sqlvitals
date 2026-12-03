-- What says cached config checks still hold (#261), read before they are shown: one row of cheap catalog reads.
-- @@VERSION and tempdb's create_date change on an upgrade or a restart (the processors and memory with them);
-- the connection's database is the one marked current; VIEW SERVER STATE (or, from SQL Server 2022, VIEW SERVER
-- PERFORMANCE STATE alone) decides whether the processors and memory can be read, so a GRANT is seen at once, and
-- when either is held the repository reads them too (Hardware.sql: process affinity and hot-added memory change
-- them without a restart); and the three options (value and value_in_use, so a change
-- before RECONFIGURE counts), each database's options and TempDB's data files are what the checks look at,
-- and change while the server runs. Every login can read these, as it can read the checks' own queries.
SELECT @@VERSION                                                          AS Version,
       (SELECT create_date FROM sys.databases WHERE database_id = 2)      AS StartedAt,
       DB_NAME()                                                          AS DatabaseName,
       ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'), 0)     AS ServerState,
       ISNULL(CASE WHEN CAST(SERVERPROPERTY('ProductMajorVersion') AS INT) >= 16
                   THEN HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER PERFORMANCE STATE') END, 0) AS PerformanceState,
       (SELECT CHECKSUM_AGG(CHECKSUM(configuration_id, CAST(value AS BIGINT), CAST(value_in_use AS BIGINT)))
        FROM sys.configurations
        WHERE name IN (N'max degree of parallelism', N'cost threshold for parallelism', N'max server memory (MB)')) AS Options,
       (SELECT COUNT(*) FROM sys.databases WHERE source_database_id IS NULL) AS Databases,
       (SELECT CHECKSUM_AGG(CHECKSUM(database_id, name, compatibility_level, is_auto_shrink_on, page_verify_option))
        FROM sys.databases
        WHERE source_database_id IS NULL)                                 AS DatabaseOptions,
       (SELECT COUNT(*) FROM tempdb.sys.database_files WHERE type = 0)    AS TempDbFiles,
       (SELECT CHECKSUM_AGG(CHECKSUM(file_id, name, physical_name, size, is_percent_growth, growth))
        FROM tempdb.sys.database_files
        WHERE type = 0)                                                   AS TempDbFileSizes
