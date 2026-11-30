-- The server-info cache's validator (#257): the version string, and when tempdb was created, which is
-- when the instance last started. Both change on an upgrade or a restart. sys.databases always lists
-- tempdb to every login on SQL Server; Azure SQL Database lists no tempdb row here, so it is NULL.
SELECT @@VERSION AS Version,
       (SELECT create_date FROM sys.databases WHERE database_id = 2) AS StartedAt
