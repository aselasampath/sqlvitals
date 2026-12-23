-- Each database's virtual log files (#295), from sys.dm_db_log_stats (SQL Server 2016 SP2 and later). One
-- database at a time inside this batch, so one that can't be read says why and doesn't lose the others, and
-- hundreds of databases are still one round trip. One that isn't online is listed with its state, not read.
SET NOCOUNT ON;
DECLARE @logs TABLE (database_id INT NOT NULL PRIMARY KEY, vlfs BIGINT NULL, size_mb FLOAT NULL,
                     error_number INT NULL, error_message NVARCHAR(4000) NULL);
DECLARE @id INT;
DECLARE dbs CURSOR LOCAL FAST_FORWARD FOR
    SELECT database_id FROM sys.databases
    WHERE database_id <> 2 AND source_database_id IS NULL AND state = 0;
OPEN dbs;
FETCH NEXT FROM dbs INTO @id;
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRY
        INSERT @logs (database_id, vlfs, size_mb)
        SELECT TOP (1) @id, s.total_vlf_count, s.total_log_size_mb
        FROM sys.dm_db_log_stats(@id) s;
    END TRY
    BEGIN CATCH
        INSERT @logs (database_id, error_number, error_message) VALUES (@id, ERROR_NUMBER(), ERROR_MESSAGE());
    END CATCH;
    FETCH NEXT FROM dbs INTO @id;
END;
CLOSE dbs;
DEALLOCATE dbs;

SELECT d.name                                            AS Name,
       l.vlfs                                            AS Fragments,
       CAST(l.size_mb AS FLOAT)                          AS SizeMb,
       l.error_number                                    AS ErrorNumber,
       l.error_message                                   AS ErrorMessage,
       CASE WHEN d.state <> 0 THEN d.state_desc END      AS NotOnline,
       ISNULL(d.recovery_model_desc, N'')                AS RecoveryModel,
       f.name                                            AS LogFile,
       f.size_mb                                         AS LogFileMb,
       f.files                                           AS LogFiles,
       CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END  AS InAvailabilityGroup
FROM sys.databases d
LEFT JOIN @logs l ON l.database_id = d.database_id
OUTER APPLY (SELECT TOP (1) m.name, CAST(m.size AS BIGINT) / 128 AS size_mb, COUNT(*) OVER () AS files FROM sys.master_files m
             WHERE m.database_id = d.database_id AND m.type = 1 ORDER BY m.file_id) f
WHERE d.database_id <> 2 AND d.source_database_id IS NULL
