-- When each database last passed DBCC CHECKDB (#289): LastGoodCheckDbTime, SQL Server 2016 SP2 and later;
-- 1900-01-01 for one never checked, NULL where it can't be read. The age is in whole days on the server's clock.
SELECT d.name                                                  AS Name,
       checked.LastGood                                        AS LastGood,
       DATEDIFF(HOUR, checked.LastGood, GETDATE()) / 24        AS AgeDays,
       CAST(d.is_read_only AS INT)                             AS IsReadOnly,
       CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END        AS InAvailabilityGroup
FROM sys.databases d
CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS DATETIME) AS LastGood) checked
WHERE d.database_id <> 2
  AND d.source_database_id IS NULL
  AND d.state = 0
