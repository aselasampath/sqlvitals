SELECT OBJECT_SCHEMA_NAME(s.object_id) AS SchemaName,
    OBJECT_NAME(s.object_id) AS TableName, s.name AS StatisticsName,
    STATS_DATE(s.object_id,s.stats_id) AS LastUpdated,
    DATEDIFF(DAY,STATS_DATE(s.object_id,s.stats_id),GETDATE()) AS DaysOld,
    sp.rows AS RowsInTable, sp.rows_sampled AS RowsSampled,
    CAST(sp.rows_sampled*100.0/NULLIF(sp.rows,0) AS DECIMAL(10,1)) AS SamplePct,
    sp.modification_counter AS ModificationsSinceLastUpdate,
    /*INCREMENTAL*/ AS IsIncremental, s.auto_created AS AutoCreated,
    s.user_created AS UserCreated, s.no_recompute AS NoRecompute,
    d.CompatibilityLevel, d.AutoUpdateOn, DB_NAME() AS DatabaseName,
    GETDATE() AS CaptureTime
FROM sys.stats s
CROSS APPLY sys.dm_db_stats_properties(s.object_id,s.stats_id) sp
-- What decides an automatic update (#286). No row leaves both NULL: unknown.
LEFT JOIN (SELECT CAST(compatibility_level AS INT) AS CompatibilityLevel, is_auto_update_stats_on AS AutoUpdateOn
           FROM sys.databases WHERE database_id=DB_ID()) d ON 1=1
WHERE OBJECTPROPERTY(s.object_id,'IsUserTable')=1 AND sp.modification_counter>0
ORDER BY sp.modification_counter DESC
