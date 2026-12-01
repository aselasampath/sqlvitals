-- What says a cached Query Store result still holds (#259), read before cached intervals, a query's text or
-- its intervals are used. The database: its id and create_date (a restore changes it). Query Store: whether
-- it can be read, and its interval length (a change starts intervals of another length). Whether the newest
-- cached interval is still there (@intervalStart): ALTER DATABASE ... SET QUERY_STORE CLEAR deletes every
-- interval, and a closed interval never comes back, so it is gone for good. The server's clock, which says
-- which intervals have ended. And, for one query (@queryId), what identifies it: its text's id and handle, and
-- its object. Every column but these is NULL for a query Query Store no longer has.
SELECT DB_ID()                       AS DatabaseId,
       d.create_date                 AS CreatedAt,
       o.actual_state_desc           AS ActualState,
       o.interval_length_minutes     AS IntervalLengthMinutes,
       SYSDATETIMEOFFSET()           AS ServerNow,
       CASE WHEN @intervalStart IS NULL THEN NULL
            WHEN EXISTS (SELECT 1 FROM sys.query_store_runtime_stats_interval i WHERE i.start_time = @intervalStart) THEN 1
            ELSE 0 END               AS IntervalFound,
       q.query_text_id               AS QueryTextId,
       q.object_id                   AS ObjectId,
       /*OBJECT_NAME*/               AS ObjectName,
       CONVERT(varchar(100), qt.statement_sql_handle, 1) AS TextHandle
FROM sys.databases d
CROSS JOIN sys.database_query_store_options o
LEFT JOIN sys.query_store_query q       ON q.query_id = @queryId
LEFT JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
WHERE d.database_id = DB_ID()
