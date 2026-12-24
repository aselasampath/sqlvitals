-- A plan writes a key lookup as a Clustered Index Seek whose IndexScan has Lookup="1" (#316), and a RID
-- lookup by its name. With the quotes, neither matches a query's own text, where a quote is &quot;.
-- Each row is one statement, read with its own part of the plan: a procedure's others don't count as lookups.
-- SqlVitals' own queries are left out before the TOP 500, so they don't use it up.
SELECT
    t.LookupType,
    t.execution_count                 AS ExecutionCount,
    t.total_logical_reads             AS TotalLogicalReads,
    CAST(t.total_logical_reads AS FLOAT)/NULLIF(t.execution_count,0) AS AvgLogicalReads,
    DB_NAME(ISNULL(t.dbid, pa.dbid))  AS DatabaseName,
    OBJECT_NAME(t.objectid, t.dbid)   AS ObjectName,
    SUBSTRING(REPLACE(REPLACE(ISNULL(SUBSTRING(t.text,(t.statement_start_offset/2)+1,
        ((CASE t.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE t.statement_end_offset END
          - t.statement_start_offset)/2)+1),''),CHAR(13),' '),CHAR(10),' '),1,400) AS QueryText
FROM (
    SELECT TOP 40
        CASE
            WHEN tqp.query_plan LIKE '%PhysicalOp="RID Lookup"%' THEN 'RID Lookup'
            ELSE 'Key Lookup'
        END AS LookupType,
        qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset, qs.execution_count,
        qs.total_logical_reads, qs.dbid, qs.objectid, qs.text
    FROM (
        SELECT TOP 500 s.plan_handle, s.statement_start_offset, s.statement_end_offset, s.execution_count,
               s.total_logical_reads, st.dbid, st.objectid, st.text
        FROM sys.dm_exec_query_stats s
        CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) st
        WHERE ISNULL(CHARINDEX(N'/* SqlVitals */', LEFT(st.text, 4000)), 0) = 0
        ORDER BY s.total_logical_reads DESC
    ) qs
    CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset) tqp
    WHERE tqp.query_plan LIKE '%Lookup="1"%'
       OR tqp.query_plan LIKE '%Lookup="true"%'
       OR tqp.query_plan LIKE '%PhysicalOp="RID Lookup"%'
    ORDER BY qs.total_logical_reads DESC
) t
-- An ad hoc or prepared statement's text has no dbid; its plan has.
OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid
                 FROM sys.dm_exec_plan_attributes(t.plan_handle) a
                 WHERE a.attribute = N'dbid' AND t.dbid IS NULL) pa
ORDER BY t.total_logical_reads DESC;
