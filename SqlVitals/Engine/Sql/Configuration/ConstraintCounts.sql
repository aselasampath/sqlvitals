-- The connected database's foreign keys and check constraints by state (#293). Without VIEW DEFINITION the
-- catalog quietly leaves out the tables the login has no permission on, so SeesAll says whether it sees them all.
SELECT c.IsForeignKey, c.IsDisabled, c.IsNotTrusted, c.IsNotForReplication, COUNT(*) AS Constraints,
       ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) AS SeesAll
FROM (SELECT 1 AS IsForeignKey, CAST(is_disabled AS INT) AS IsDisabled, CAST(is_not_trusted AS INT) AS IsNotTrusted,
             CAST(is_not_for_replication AS INT) AS IsNotForReplication
      FROM sys.foreign_keys WHERE is_ms_shipped = 0
      UNION ALL
      SELECT 0, CAST(is_disabled AS INT), CAST(is_not_trusted AS INT), CAST(is_not_for_replication AS INT)
      FROM sys.check_constraints WHERE is_ms_shipped = 0
      UNION ALL
      SELECT NULL, NULL, NULL, NULL) c
GROUP BY c.IsForeignKey, c.IsDisabled, c.IsNotTrusted, c.IsNotForReplication
