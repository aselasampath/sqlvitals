-- A plan writes a key lookup as a Clustered Index Seek whose IndexScan has Lookup="1" (#316), and a RID
-- lookup by its name. With the quotes, neither matches a query's own text, where a quote is &quot;.
SELECT
    t.LookupType,
    t.execution_count                 AS ExecutionCount,
    t.total_logical_reads             AS TotalLogicalReads,
    CAST(t.total_logical_reads AS FLOAT)/NULLIF(t.execution_count,0) AS AvgLogicalReads,
    DB_NAME(ISNULL(t.dbid, pa.dbid))  AS DatabaseName,
    OBJECT_NAME(t.objectid, t.dbid)   AS ObjectName,
    SUBSTRING(REPLACE(REPLACE(ISNULL(t.text,''),CHAR(13),' '),CHAR(10),' '),1,400) AS QueryText
FROM (
    SELECT TOP 40
        CASE
            WHEN tqp.query_plan LIKE '%PhysicalOp="RID Lookup"%' THEN 'RID Lookup'
            ELSE 'Key Lookup'
        END AS LookupType,
        qs.plan_handle, qs.execution_count, qs.total_logical_reads, st.dbid, st.objectid, st.text
    FROM (
        SELECT TOP 500 plan_handle, sql_handle, execution_count, total_logical_reads
        FROM sys.dm_exec_query_stats
        ORDER BY total_logical_reads DESC
    ) qs
    CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, 0, -1) tqp
    CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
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
