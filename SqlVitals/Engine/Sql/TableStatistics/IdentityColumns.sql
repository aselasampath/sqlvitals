-- Each user table's identity column (#291). Which column it is comes from plain catalog views; its seed,
-- increment and last value come from sys.identity_columns, which can wait on a table under a schema
-- change. So nothing waits: when the read of them all meets a lock, each table is read on its own, and
-- one that is locked is listed without its values. A dirty read can meet a row twice while tables change, so a
-- repeat is ignored. The values are text, since decimal(38) is larger than a .NET decimal.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET LOCK_TIMEOUT 2000;
DECLARE @columns TABLE (object_id INT NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON), name NVARCHAR(128) NOT NULL, type_name NVARCHAR(128) NOT NULL, type_precision INT NOT NULL);
DECLARE @values TABLE (object_id INT NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON), seed VARCHAR(41) NULL, increment VARCHAR(41) NULL, last_value VARCHAR(41) NULL);
INSERT @columns (object_id, name, type_name, type_precision)
SELECT c.object_id, c.name, ty.name, c.precision
FROM sys.columns c
JOIN sys.tables t ON t.object_id = c.object_id
JOIN sys.types ty ON ty.user_type_id = c.system_type_id
WHERE c.is_identity = 1 AND t.is_ms_shipped = 0;

SET LOCK_TIMEOUT 0;
BEGIN TRY
    INSERT @values (object_id, seed, increment, last_value)
    SELECT i.object_id, CONVERT(VARCHAR(41), i.seed_value), CONVERT(VARCHAR(41), i.increment_value), CONVERT(VARCHAR(41), i.last_value)
    FROM sys.identity_columns i
    JOIN @columns c ON c.object_id = i.object_id;
END TRY
BEGIN CATCH
    IF ERROR_NUMBER() <> 1222 THROW;
    DECLARE @id INT;
    DECLARE one CURSOR LOCAL FAST_FORWARD FOR SELECT object_id FROM @columns;
    OPEN one;
    FETCH NEXT FROM one INTO @id;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        BEGIN TRY
            INSERT @values (object_id, seed, increment, last_value)
            SELECT i.object_id, CONVERT(VARCHAR(41), i.seed_value), CONVERT(VARCHAR(41), i.increment_value), CONVERT(VARCHAR(41), i.last_value)
            FROM sys.identity_columns i
            WHERE i.object_id = @id;
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER() <> 1222 THROW;
        END CATCH;
        FETCH NEXT FROM one INTO @id;
    END;
    CLOSE one;
    DEALLOCATE one;
END CATCH;

SELECT c.object_id AS ObjectId, c.name AS ColumnName, c.type_name AS TypeName, c.type_precision AS TypePrecision,
       v.seed AS Seed, v.increment AS Increment, v.last_value AS LastValue
FROM @columns c
LEFT JOIN @values v ON v.object_id = c.object_id
