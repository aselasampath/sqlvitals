SELECT
    DB_NAME(ISNULL(t.dbid, pa.dbid)) AS DatabaseName,
    ISNULL(OBJECT_NAME(t.objectid,t.dbid),'') AS ObjectName,
    t.usecounts AS ExecutionCount,
    t.size_in_bytes/1024 AS PlanSizeKB,
    SUBSTRING(REPLACE(REPLACE(ISNULL(t.text,''),CHAR(13),' '),CHAR(10),' '),1,500) AS QueryText,
    GETDATE() AS CaptureTime
FROM (
    SELECT TOP 50 cp.plan_handle, cp.usecounts, cp.size_in_bytes, qt.dbid, qt.objectid, qt.text
    FROM sys.dm_exec_cached_plans cp
    CROSS APPLY sys.dm_exec_query_plan(cp.plan_handle) qp
    CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) qt
    WHERE CAST(qp.query_plan AS NVARCHAR(MAX)) LIKE '%CONVERT_IMPLICIT%'
    ORDER BY cp.usecounts DESC
) t
-- An ad hoc or prepared statement's text has no dbid; its plan has.
OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid
                 FROM sys.dm_exec_plan_attributes(t.plan_handle) a
                 WHERE a.attribute = N'dbid' AND t.dbid IS NULL) pa
ORDER BY t.usecounts DESC
