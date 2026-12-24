-- An ad hoc or prepared statement's text has no dbid: its plan says which database it was compiled in (#316).
-- The top rows are chosen first, so only their plans are read. SqlVitals' own queries start with a marker.
-- A module created WITH ENCRYPTION has no text (NULL): it is listed by its name.
SELECT
    SUBSTRING(q.text,(q.statement_start_offset/2)+1,
        ((CASE q.statement_end_offset WHEN -1 THEN DATALENGTH(q.text) ELSE q.statement_end_offset END
          - q.statement_start_offset)/2)+1) AS QueryText,
    q.execution_count AS ExecutionCount,
    q.total_logical_reads AS TotalLogicalReads,
    CAST(ROUND(CAST(q.total_logical_reads AS FLOAT) / NULLIF(q.execution_count, 0), 0) AS BIGINT) AS AvgLogicalReads,
    q.total_worker_time AS TotalCPUTime,
    CAST(ROUND(CAST(q.total_worker_time AS FLOAT) / NULLIF(q.execution_count, 0), 0) AS BIGINT) AS AvgCPUTime,
    q.total_elapsed_time AS TotalElapsedTime,
    CAST(ROUND(CAST(q.total_elapsed_time AS FLOAT) / NULLIF(q.execution_count, 0), 0) AS BIGINT) AS AvgElapsedTime,
    q.total_physical_reads AS TotalPhysicalReads,
    q.total_logical_writes AS TotalLogicalWrites,
    q.last_execution_time AS LastExecutionTime,
    q.creation_time AS PlanCreationTime,
    DB_NAME() AS DatabaseName,
    ISNULL(OBJECT_NAME(q.objectid),'') AS ObjectName,
    GETDATE() AS CaptureTime,
    CAST(qp.query_plan AS NVARCHAR(MAX)) AS QueryPlan,
    CASE
        WHEN q.objectid IS NULL THEN 'Ad-Hoc'
        ELSE ISNULL((SELECT CASE type WHEN 'P'  THEN 'Stored Proc'
                                      WHEN 'FN' THEN 'Scalar Func'
                                      WHEN 'TF' THEN 'Table Func'
                                      WHEN 'IF' THEN 'Inline Func'
                                      WHEN 'V'  THEN 'View'
                                      WHEN 'TR' THEN 'Trigger'
                                      ELSE type_desc END
                     FROM sys.objects WHERE object_id = q.objectid), 'Ad-Hoc')
    END AS ObjectType
FROM (
    SELECT TOP (@TopN)
        qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset, qs.execution_count,
        qs.total_logical_reads, qs.total_worker_time, qs.total_elapsed_time, qs.total_physical_reads,
        qs.total_logical_writes, qs.last_execution_time, qs.creation_time,
        qt.text, qt.objectid
    FROM sys.dm_exec_query_stats qs
    CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) qt
    OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid
                 FROM sys.dm_exec_plan_attributes(qs.plan_handle) a
                 WHERE a.attribute = N'dbid' AND qt.dbid IS NULL) pa
    WHERE ISNULL(qt.dbid, pa.dbid) = DB_ID()
      AND ISNULL(CHARINDEX(N'/* SqlVitals */', LEFT(qt.text, 4000)), 0) = 0
    ORDER BY qs.total_logical_reads DESC
) q
OUTER APPLY sys.dm_exec_query_plan(q.plan_handle) qp
ORDER BY q.total_logical_reads DESC
