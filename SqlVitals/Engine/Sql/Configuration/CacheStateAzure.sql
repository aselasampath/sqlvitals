-- What says cached config checks still hold on Azure SQL Database (#261): its version, the connection's
-- database, the database's MAXDOP and each database's options it lists (this one and master). It has no
-- start time, server permissions, sp_configure options or TempDB files to read, so those columns are NULL.
-- Lists are summed over each row's own hash, as in CacheState.sql.
SELECT @@VERSION                                                          AS Version,
       CAST(NULL AS DATETIME)                                             AS StartedAt,
       DB_NAME()                                                          AS DatabaseName,
       CAST(NULL AS INT)                                                  AS ServerState,
       CAST(NULL AS INT)                                                  AS PerformanceState,
       (SELECT CHECKSUM_AGG(CHECKSUM(CAST(value AS BIGINT)))
        FROM sys.database_scoped_configurations
        WHERE name = N'MAXDOP')                                           AS Options,
       (SELECT COUNT(*) FROM sys.databases WHERE source_database_id IS NULL) AS Databases,
       (SELECT SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(database_id, '|', name, '|', compatibility_level, '|', is_auto_shrink_on, '|', page_verify_option)), 1, 6) AS BIGINT))
        FROM sys.databases
        WHERE source_database_id IS NULL)                                 AS DatabaseOptions,
       CAST(NULL AS INT)                                                  AS TempDbFiles,
       CAST(NULL AS INT)                                                  AS TempDbFileSizes,
       -- The connected database's constraints (#293): switched off, or back on without checking the rows.
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(object_id, '|', name, '|', is_disabled, '|', is_not_trusted, '|', is_not_for_replication, '|', CONVERT(VARCHAR(30), modify_date, 126))), 1, 6) AS BIGINT)), 0)
        FROM sys.foreign_keys)                                            AS ForeignKeys,
       (SELECT ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(object_id, '|', name, '|', is_disabled, '|', is_not_trusted, '|', is_not_for_replication, '|', CONVERT(VARCHAR(30), modify_date, 126))), 1, 6) AS BIGINT)), 0)
        FROM sys.check_constraints)                                       AS CheckConstraints,
       ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) AS SeesAllTables,
       CAST(NULL AS INT)                                                  AS SeesSuspectPages,
       CAST(NULL AS INT)                                                  AS LastChecks,
       CAST(NULL AS INT)                                                  AS FileGrowth
