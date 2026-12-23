-- Whether msdb's list of damaged pages changed since the config checks were kept (#289), read when the login may.
SELECT COUNT(*) AS SuspectPages,
       ISNULL(SUM(CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(database_id, '|', file_id, '|', page_id, '|', event_type, '|', error_count, '|', CONVERT(VARCHAR(30), last_update_date, 126))), 1, 6) AS BIGINT)), 0) AS SuspectPagesState
FROM msdb.dbo.suspect_pages
