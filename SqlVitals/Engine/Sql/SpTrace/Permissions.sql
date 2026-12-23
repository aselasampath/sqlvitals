-- What the login may do with event sessions (#308): one row. HAS_PERMS_BY_NAME answers for the
-- effective permissions, so a role, a Windows group or a broader permission counts. NULL is a name
-- the server doesn't have: SQL Server 2022 split the broad one into the narrow ones. Azure SQL
-- Database's belong to the database.
DECLARE @edition INT = CAST(SERVERPROPERTY('EngineEdition') AS INT);
DECLARE @database NVARCHAR(258) = QUOTENAME(DB_NAME());   -- read as a name of parts: a dot in it would split it

IF @edition = 5
    SELECT @edition        AS Edition,
           SUSER_SNAME()   AS LoginName,
           USER_NAME()     AS UserName,
           DB_NAME()       AS DatabaseName,
           -- 0 when the user signs in through a Microsoft Entra group: the database has no user to grant to.
           CASE WHEN EXISTS (SELECT 1 FROM sys.database_principals WHERE name = USER_NAME()) THEN 1 ELSE 0 END AS LoginIsOwn,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION')         AS AlterAny,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'CREATE ANY DATABASE EVENT SESSION')        AS CreateAny,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION ENABLE')  AS EnableAny,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION DISABLE') AS DisableAny,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'DROP ANY DATABASE EVENT SESSION')          AS DropAny,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'VIEW DATABASE STATE')                      AS ViewState,
           HAS_PERMS_BY_NAME(@database, 'DATABASE', 'VIEW DATABASE PERFORMANCE STATE')          AS ViewPerformanceState;
ELSE
    SELECT @edition        AS Edition,
           SUSER_SNAME()   AS LoginName,
           USER_NAME()     AS UserName,
           DB_NAME()       AS DatabaseName,
           -- 0 when the login signs in through a Windows group: there is no login of its own to grant to.
           CASE WHEN EXISTS (SELECT 1 FROM sys.server_principals WHERE sid = SUSER_SID()) THEN 1 ELSE 0 END AS LoginIsOwn,
           HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION')         AS AlterAny,
           HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY EVENT SESSION')        AS CreateAny,
           HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION ENABLE')  AS EnableAny,
           HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION DISABLE') AS DisableAny,
           HAS_PERMS_BY_NAME(NULL, NULL, 'DROP ANY EVENT SESSION')          AS DropAny,
           HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE')               AS ViewState,
           HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE')   AS ViewPerformanceState;
