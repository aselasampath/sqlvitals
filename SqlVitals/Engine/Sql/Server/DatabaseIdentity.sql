-- What says the connection's database changed (#258), read before a cached index or statistics result is used:
-- its id, its name and when it was created (create_date changes when the database is restored); when a user
-- table was last altered (sys.objects.modify_date also changes when an index on the table is created or
-- altered: a rebuild, a new index); and the newest statistics update (STATS_DATE: any UPDATE STATISTICS,
-- manual or automatic, moves it on), its compatibility level and whether statistics update automatically (#286:
-- Stale Stats judges by both). A restart changes none of them. The database a login is connected to
-- is always listed in sys.databases, on SQL Server and Azure SQL Database alike; the two MAX are NULL in a
-- database without user tables.
SELECT DB_ID() AS DatabaseId,
       DB_NAME() AS Name,
       d.create_date AS CreatedAt,
       (SELECT MAX(o.modify_date)
        FROM sys.objects AS o
        WHERE o.type = 'U') AS SchemaChangedAt,
       (SELECT MAX(STATS_DATE(s.object_id, s.stats_id))
        FROM sys.stats AS s
        INNER JOIN sys.objects AS o ON o.object_id = s.object_id
        WHERE o.type = 'U') AS StatisticsUpdatedAt,
       CAST(d.compatibility_level AS int) AS CompatibilityLevel,
       d.is_auto_update_stats_on AS AutoUpdateStatistics
FROM sys.databases AS d
WHERE d.database_id = DB_ID()
