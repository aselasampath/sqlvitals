WITH backups AS (
    SELECT d.database_id,
           b.backup_set_id,
           b.type,
           b.backup_start_date,
           b.backup_finish_date,
           CAST(ISNULL(b.compressed_backup_size, b.backup_size) AS BIGINT) AS bytes,
           CAST(b.is_copy_only AS INT) AS is_copy_only,
           b.media_set_id,
           b.first_lsn,
           b.last_lsn,
           -- Why it can't be relied on, or NULL. A differential is no better than the full it is
           -- based on, looked up whatever its age; one msdb doesn't know is given the benefit of the doubt.
           CASE WHEN lost.own = 1               THEN 'NUL'
                WHEN b.is_damaged = 1           THEN 'DAMAGED'
                WHEN lost.base = 1              THEN 'BASE_NUL'
                WHEN base.is_damaged = 1        THEN 'BASE_DAMAGED'
           END AS reason
    FROM msdb.dbo.backupset b
    JOIN sys.databases d
      ON d.name = b.database_name COLLATE DATABASE_DEFAULT
     AND b.backup_finish_date >= d.create_date
    LEFT JOIN msdb.dbo.backupset base ON b.type = 'I' AND base.backup_set_uuid = b.differential_base_guid
    -- Its media set, or its full's, can't be read back: a family went to NUL, with no mirror kept.
    -- By media_set_id, the primary key's first column, so only the sets of the backups read.
    -- (The flags are columns first: an aggregate can't mix its own columns with outer ones.)
    OUTER APPLY (SELECT MAX(f.own) AS own, MAX(f.base) AS base
                 FROM (SELECT CASE WHEN n.media_set_id = b.media_set_id    THEN 1 END AS own,
                              CASE WHEN n.media_set_id = base.media_set_id THEN 1 END AS base
                       FROM (SELECT mf.media_set_id
                             FROM msdb.dbo.backupmediafamily mf
                             WHERE mf.media_set_id IN (b.media_set_id, base.media_set_id)
                             GROUP BY mf.media_set_id, mf.family_sequence_number
                             HAVING MIN(CASE WHEN UPPER(LTRIM(RTRIM(mf.physical_device_name))) IN (N'NUL', N'NUL:')
                                             THEN 1 ELSE 0 END) = 1) n) f) lost
    WHERE b.type IN ('D', 'I', 'L')
      AND (@windowMinutes IS NULL OR b.backup_finish_date >= DATEADD(MINUTE, -@windowMinutes, SYSDATETIME()))
),
ranked AS (
    -- The newest of each type that counts, and the newest passed over. data_lsn is how far the
    -- newest full or differential that counts reaches: log backups are restored on top of it.
    SELECT b.*,
           ROW_NUMBER() OVER (PARTITION BY b.database_id, b.type, CASE WHEN b.reason IS NULL THEN 0 ELSE 1 END
                              ORDER BY b.backup_finish_date DESC, b.backup_set_id DESC) AS rn,
           MAX(CASE WHEN b.type IN ('D', 'I') AND b.reason IS NULL THEN b.last_lsn END)
               OVER (PARTITION BY b.database_id) AS data_lsn
    FROM backups b
),
gaps AS (
    -- Where the log chain breaks: the first log backup past data_lsn whose log is lost. A copy-only
    -- one doesn't truncate the log, so the next log backup has it all again.
    SELECT r.*,
           MIN(CASE WHEN r.type = 'L' AND r.reason IS NOT NULL AND r.is_copy_only = 0 AND r.last_lsn > r.data_lsn
                    THEN r.first_lsn END) OVER (PARTITION BY r.database_id) AS gap_lsn
    FROM ranked r
),
chained AS (
    SELECT g.*,
           -- The newest log backup that can still be restored: none past the gap.
           MAX(CASE WHEN g.type = 'L' AND g.reason IS NULL AND g.last_lsn <= g.gap_lsn
                    THEN g.backup_finish_date END) OVER (PARTITION BY g.database_id) AS log_before_gap,
           MAX(CASE WHEN g.type = 'L' AND g.reason IS NOT NULL AND g.is_copy_only = 0 AND g.first_lsn = g.gap_lsn
                    THEN g.backup_finish_date END) OVER (PARTITION BY g.database_id) AS gap_finish,
           MAX(CASE WHEN g.type = 'L' AND g.reason IS NOT NULL AND g.is_copy_only = 0 AND g.first_lsn = g.gap_lsn
                    THEN g.reason END) OVER (PARTITION BY g.database_id) AS gap_reason
    FROM gaps g
),
latest AS (
    SELECT r.database_id,
           CASE WHEN r.reason IS NULL THEN r.type END AS type,
           CASE WHEN r.reason IS NOT NULL THEN r.type END AS skipped_type,
           r.backup_start_date, r.backup_finish_date, r.bytes, r.is_copy_only, r.reason,
           r.log_before_gap, r.gap_finish, r.gap_reason,
           (SELECT TOP (1) mf.physical_device_name
            FROM msdb.dbo.backupmediafamily mf
            WHERE mf.media_set_id = r.media_set_id
            ORDER BY mf.family_sequence_number) AS device
    FROM chained r
    WHERE r.rn = 1
),
pivoted AS (
    SELECT l.database_id,
           MAX(CASE WHEN l.type = 'D' THEN l.backup_start_date END)  AS FullStart,
           MAX(CASE WHEN l.type = 'D' THEN l.backup_finish_date END) AS FullFinish,
           MAX(CASE WHEN l.type = 'D' THEN l.bytes END)              AS FullBytes,
           MAX(CASE WHEN l.type = 'D' THEN l.is_copy_only END)       AS FullCopyOnly,
           MAX(CASE WHEN l.type = 'D' THEN l.device END)             AS FullDevice,
           MAX(CASE WHEN l.type = 'I' THEN l.backup_start_date END)  AS DiffStart,
           MAX(CASE WHEN l.type = 'I' THEN l.backup_finish_date END) AS DiffFinish,
           MAX(CASE WHEN l.type = 'I' THEN l.bytes END)              AS DiffBytes,
           MAX(CASE WHEN l.type = 'I' THEN l.is_copy_only END)       AS DiffCopyOnly,
           MAX(CASE WHEN l.type = 'I' THEN l.device END)             AS DiffDevice,
           MAX(CASE WHEN l.type = 'L' THEN l.backup_start_date END)  AS LogStart,
           MAX(CASE WHEN l.type = 'L' THEN l.backup_finish_date END) AS LogFinish,
           MAX(CASE WHEN l.type = 'L' THEN l.bytes END)              AS LogBytes,
           MAX(CASE WHEN l.type = 'L' THEN l.is_copy_only END)       AS LogCopyOnly,
           MAX(CASE WHEN l.type = 'L' THEN l.device END)             AS LogDevice,
           MAX(CASE WHEN l.skipped_type = 'D' THEN l.backup_finish_date END) AS SkippedFullFinish,
           MAX(CASE WHEN l.skipped_type = 'D' THEN l.reason END)             AS SkippedFullReason,
           MAX(CASE WHEN l.skipped_type = 'I' THEN l.backup_finish_date END) AS SkippedDiffFinish,
           MAX(CASE WHEN l.skipped_type = 'I' THEN l.reason END)             AS SkippedDiffReason,
           MAX(CASE WHEN l.skipped_type = 'L' THEN l.backup_finish_date END) AS SkippedLogFinish,
           MAX(CASE WHEN l.skipped_type = 'L' THEN l.reason END)             AS SkippedLogReason,
           MAX(l.gap_finish)     AS LogGapFinish,
           MAX(l.gap_reason)     AS LogGapReason,
           MAX(l.log_before_gap) AS LogBeforeGap
    FROM latest l
    GROUP BY l.database_id
)
SELECT d.name                  AS Name,
       d.recovery_model_desc   AS RecoveryModel,
       d.state_desc            AS State,
       CAST(d.is_read_only AS INT) AS IsReadOnly,
       d.create_date           AS CreateDate,
       CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END              AS InAvailabilityGroup,
       CASE WHEN d.replica_id IS NULL THEN 1
            ELSE CAST(sys.fn_hadr_backup_is_preferred_replica(d.name) AS INT) END AS PreferredBackupReplica,
       CASE WHEN drs.database_id IS NULL THEN 0 ELSE 1 END           AS LogChainKnown,
       CASE WHEN drs.last_log_backup_lsn IS NULL THEN 0 ELSE 1 END   AS LogChainStarted,
       p.FullStart, p.FullFinish, p.FullBytes, p.FullCopyOnly, p.FullDevice,
       p.DiffStart, p.DiffFinish, p.DiffBytes, p.DiffCopyOnly, p.DiffDevice,
       p.LogStart,  p.LogFinish,  p.LogBytes,  p.LogCopyOnly,  p.LogDevice,
       p.SkippedFullFinish, p.SkippedFullReason, p.SkippedDiffFinish, p.SkippedDiffReason,
       p.SkippedLogFinish,  p.SkippedLogReason,  p.LogGapFinish, p.LogGapReason, p.LogBeforeGap
FROM sys.databases d
LEFT JOIN sys.database_recovery_status drs ON drs.database_id = d.database_id
LEFT JOIN pivoted p ON p.database_id = d.database_id
WHERE d.database_id <> 2
  AND d.source_database_id IS NULL
OPTION (RECOMPILE)
