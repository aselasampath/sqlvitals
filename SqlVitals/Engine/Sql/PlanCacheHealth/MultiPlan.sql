SELECT
    t.pc                         AS PlanCount,
    t.total_exec                 AS TotalExecutions,
    CONVERT(VARCHAR(18), t.query_hash, 1) AS QueryHash,
    t.query_text                 AS QueryText,
    DB_NAME(ISNULL(t.dbid, pa.dbid)) AS DatabaseName
FROM (
    SELECT TOP 30
        COUNT(DISTINCT qs.plan_handle)          AS pc,
        SUM(qs.execution_count)                 AS total_exec,
        qs.query_hash,
        MIN(SUBSTRING(REPLACE(REPLACE(ISNULL(st.text,''),CHAR(13),' '),CHAR(10),' '),1,400)) AS query_text,
        MIN(st.dbid)                            AS dbid,
        MIN(qs.plan_handle)                     AS plan_handle
    FROM sys.dm_exec_query_stats qs
    CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
    WHERE qs.query_hash <> 0x0000000000000000
    GROUP BY qs.query_hash
    HAVING COUNT(DISTINCT qs.plan_handle) > 5
    ORDER BY pc DESC
) t
-- An ad hoc or prepared statement's text has no dbid: one of its plans says the database.
OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid
                 FROM sys.dm_exec_plan_attributes(t.plan_handle) a
                 WHERE a.attribute = N'dbid' AND t.dbid IS NULL) pa
ORDER BY t.pc DESC;
