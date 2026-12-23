-- Whether a log was grown or shrunk since the config checks were kept (#295): a log's fragments change only then.
-- Its size alone can't tell, since the fix shrinks it and grows it back. Needs VIEW SERVER STATE (from SQL Server
-- 2022, VIEW SERVER PERFORMANCE STATE), as the fragments do. The counters start again with the server.
SELECT ISNULL(CHECKSUM_AGG(CHECKSUM(RTRIM(instance_name), RTRIM(counter_name), cntr_value)), 0) AS LogChanges
FROM sys.dm_os_performance_counters
WHERE object_name LIKE N'%:Databases%'
  AND counter_name IN (N'Log Growths', N'Log Shrinks')
