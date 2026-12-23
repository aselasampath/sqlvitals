-- The constraints to name and script (#293): disabled ones, and enabled ones SQL Server doesn't trust. One marked
-- NOT FOR REPLICATION stays not trusted whatever is done, so it is only counted. A row per foreign key column.
WITH found AS (
    SELECT TOP (@maxConstraints) c.object_id, c.parent_object_id, c.name, c.is_disabled, c.referenced_object_id, c.definition
    FROM (SELECT object_id, parent_object_id, name, is_disabled, is_not_trusted, is_not_for_replication,
                 referenced_object_id, CAST(NULL AS NVARCHAR(MAX)) AS definition
          FROM sys.foreign_keys WHERE is_ms_shipped = 0
          UNION ALL
          SELECT object_id, parent_object_id, name, is_disabled, is_not_trusted, is_not_for_replication,
                 CAST(NULL AS INT), definition
          FROM sys.check_constraints WHERE is_ms_shipped = 0) c
    WHERE c.is_disabled = 1 OR (c.is_not_trusted = 1 AND c.is_not_for_replication = 0)
    ORDER BY c.is_disabled, OBJECT_SCHEMA_NAME(c.parent_object_id), OBJECT_NAME(c.parent_object_id), c.name
)
SELECT f.object_id                                  AS Id,
       f.name                                       AS Name,
       OBJECT_SCHEMA_NAME(f.parent_object_id)       AS SchemaName,
       OBJECT_NAME(f.parent_object_id)              AS TableName,
       CAST(f.is_disabled AS INT)                   AS IsDisabled,
       CASE WHEN f.referenced_object_id IS NULL THEN 0 ELSE 1 END AS IsForeignKey,
       OBJECT_SCHEMA_NAME(f.referenced_object_id)   AS ReferencedSchema,
       OBJECT_NAME(f.referenced_object_id)          AS ReferencedTable,
       pc.name                                      AS ColumnName,
       rc.name                                      AS ReferencedColumn,
       f.definition                                 AS Definition
FROM found f
LEFT JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
LEFT JOIN sys.columns pc ON pc.object_id = k.parent_object_id AND pc.column_id = k.parent_column_id
LEFT JOIN sys.columns rc ON rc.object_id = k.referenced_object_id AND rc.column_id = k.referenced_column_id
ORDER BY f.is_disabled, SchemaName, TableName, Name, k.constraint_column_id
