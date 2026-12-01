-- What says the connection's database was replaced (#258): its id, its name and when it was created.
-- create_date changes when the database is restored, so a cached fragmentation scan of the old one isn't
-- shown for the new. A restart changes none of them. The database a login is connected to is always
-- listed in sys.databases, on SQL Server and Azure SQL Database alike.
SELECT DB_ID() AS DatabaseId,
       DB_NAME() AS Name,
       d.create_date AS CreatedAt
FROM sys.databases AS d
WHERE d.database_id = DB_ID()
