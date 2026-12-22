-- One row per query_hash that finished a run since @since (every one, for the first read). last_execution_time
-- is when the last run started: one that waited on a lock past the previous read started before it, so its
-- duration is added, rounded up to a second. One caught twice by that has no new work, and is left out later.
-- @maxQueries is only a guard
-- for a server that runs thousands of different queries in an interval. The interval's own figures aren't
-- known here (they are worked out from the previous read), so past the guard a query is kept for its best rank
-- of six (#287): CPU, duration and reads since it was cached, and those of its last execution, which put a
-- query that has only just become slow at the top.
WITH ran AS (
    SELECT query_hash,
           SUM(execution_count)      AS Executions,
           SUM(total_worker_time)    AS WorkerTimeUs,
           SUM(total_elapsed_time)   AS ElapsedTimeUs,
           SUM(total_logical_reads)  AS LogicalReads,
           SUM(total_logical_writes) AS LogicalWrites,
           MIN(creation_time)        AS FirstPlanCreated,
           MAX(CASE WHEN @since IS NULL OR f.LastFinished >= @since THEN last_worker_time   END) AS LastWorkerTime,
           MAX(CASE WHEN @since IS NULL OR f.LastFinished >= @since THEN last_elapsed_time  END) AS LastElapsedTime,
           MAX(CASE WHEN @since IS NULL OR f.LastFinished >= @since THEN last_logical_reads END) AS LastLogicalReads
    FROM sys.dm_exec_query_stats
    CROSS APPLY (SELECT DATEADD(SECOND, CAST(last_elapsed_time / 1000000 AS int) + 1, last_execution_time) AS LastFinished) AS f
    WHERE query_hash <> 0x0000000000000000
    GROUP BY query_hash
    HAVING @since IS NULL OR MAX(f.LastFinished) >= @since
),
ranked AS (
    SELECT *,
           ROW_NUMBER() OVER (ORDER BY WorkerTimeUs     DESC) AS ByCpu,
           ROW_NUMBER() OVER (ORDER BY ElapsedTimeUs    DESC) AS ByDuration,
           ROW_NUMBER() OVER (ORDER BY LogicalReads     DESC) AS ByReads,
           ROW_NUMBER() OVER (ORDER BY LastWorkerTime   DESC) AS ByLastCpu,
           ROW_NUMBER() OVER (ORDER BY LastElapsedTime  DESC) AS ByLastDuration,
           ROW_NUMBER() OVER (ORDER BY LastLogicalReads DESC) AS ByLastReads
    FROM ran
)
SELECT TOP (@maxQueries)
       CONVERT(varchar(18), query_hash, 1) AS QueryHash,
       Executions, WorkerTimeUs, ElapsedTimeUs, LogicalReads, LogicalWrites, FirstPlanCreated
FROM ranked
CROSS APPLY (SELECT MIN(r) AS Best
             FROM (VALUES (ByCpu), (ByDuration), (ByReads), (ByLastCpu), (ByLastDuration), (ByLastReads)) AS v (r)) AS b
ORDER BY b.Best, WorkerTimeUs DESC
