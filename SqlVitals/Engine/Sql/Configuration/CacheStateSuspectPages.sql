-- Whether msdb's list of damaged pages changed since the config checks were kept (#289), read when the login may.
SELECT COUNT(*) AS SuspectPages,
       ISNULL(CHECKSUM_AGG(CHECKSUM(database_id, file_id, page_id, event_type, error_count, last_update_date)), 0) AS SuspectPagesState
FROM msdb.dbo.suspect_pages
