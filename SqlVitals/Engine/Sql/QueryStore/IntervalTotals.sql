-- The database's totals per Query Store interval in the period, with when each interval ends, so the cache
-- (#259) can keep those that have ended. Summed per interval, they are what OverTime.sql sums per slot.
/*PERIOD*/
SELECT i.start_time AS StartTime,
       i.end_time   AS EndTime,
       /*TOTALS*/
FROM sys.query_store_runtime_stats_interval i
JOIN sys.query_store_runtime_stats rs ON rs.runtime_stats_interval_id = i.runtime_stats_interval_id
WHERE i.start_time >= @periodFrom AND i.start_time < @periodTo
GROUP BY i.start_time, i.end_time
ORDER BY i.start_time
