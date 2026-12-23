namespace SqlVitals.Engine.ConfigChecks;

/// <summary>
/// One part of what the checks read, on its own: what it returned, or why it has nothing (a missing
/// permission, a version without the view), which its checks then say instead of passing.
/// </summary>
public sealed record ConfigRead<T>(T? Value, string? NoData = null) where T : class
{
    /// <summary>What to say when the part wasn't read and nothing says why.</summary>
    public string Why => string.IsNullOrWhiteSpace(NoData) ? "The server didn't report it." : NoData;
}

/// <summary>When a database last passed DBCC CHECKDB (#289), from LastGoodCheckDbTime.</summary>
/// <param name="LastGood">On the server's clock; 1900-01-01 when it never has, null when it couldn't be read.</param>
/// <param name="AgeDays">Whole days since, by the server's clock.</param>
/// <param name="IsReadOnly">SQL Server can't record a check in a read-only database.</param>
public sealed record DatabaseIntegrity(string Name, DateTime? LastGood, int AgeDays, bool IsReadOnly = false, bool InAvailabilityGroup = false)
{
    public bool NeverChecked => LastGood is { Year: <= 1900 };
}

/// <summary>A data or log file and how it grows (#294).</summary>
/// <param name="FileName">The logical name; null when the login can't see the database's files.</param>
/// <param name="Growth">A percentage when <paramref name="IsPercentGrowth"/>, else 8 KB pages; 0 is off.</param>
public sealed record DatabaseFileGrowth(string Database, string? FileName, bool IsLog, long SizeMb, bool IsPercentGrowth, long Growth,
                                        bool InAvailabilityGroup = false)
{
    /// <summary>From this size a percentage growth warns: 10 % of 1 GB is already 100 MB at once.</summary>
    public const long LargeFileMb = 1024;

    public bool GrowsByPercent => FileName is not null && IsPercentGrowth && Growth > 0;

    /// <summary>A large file that grows by a percentage: what the check and the DB Storage page mark.</summary>
    public bool NeedsFixedGrowth => GrowsByPercent && SizeMb >= LargeFileMb;

    /// <summary>The same for a file as the DB Storage page lists it: the check's files, TempDB left to its own check.</summary>
    public static bool NeedsFixed(Models.DatabaseFile file) =>
        file.FileType is "ROWS" or "LOG" && file.FileSizeMB >= LargeFileMb &&
        file.AutoGrowth.EndsWith('%') && file.AutoGrowth != "0%" &&
        !file.DatabaseName.Equals("tempdb", StringComparison.OrdinalIgnoreCase);

    /// <summary>How much its next growth would add.</summary>
    public long NextGrowthMb => IsPercentGrowth ? (long)Math.Round(SizeMb * Growth / 100.0) : Growth * 8 / 1024;
}

/// <summary>A database's transaction log in virtual log files (#295), from sys.dm_db_log_stats.</summary>
/// <param name="Fragments">Null when it couldn't be read: <paramref name="Problem"/> says why.</param>
/// <param name="MayReadNextTime">It failed for a reason that may pass, so the list isn't cached (#261).</param>
/// <param name="LogFile">The first log file's logical name, for the script; null when the login can't see it.</param>
/// <param name="LogFileMb">That file's own size, when the database has several.</param>
public sealed record LogFragmentation(string Database, long? Fragments, double SizeMb, string RecoveryModel, string? LogFile,
                                      string? Problem = null, bool InAvailabilityGroup = false, bool MayReadNextTime = false,
                                      long LogFileMb = 0, int LogFiles = 1);

/// <summary>A constraint that is disabled or not trusted (#293), with what its script needs.</summary>
/// <param name="IsForeignKey">A foreign key, whether or not the login can see the table it points at.</param>
/// <param name="ReferencedTable">The table a foreign key points at; null for a check constraint, or when the login can't see it.</param>
/// <param name="Columns">A foreign key's columns, each with the one it points at.</param>
/// <param name="Definition">A check constraint's condition, as SQL Server keeps it: "([Qty]>(0))"; null when the login can't see it.</param>
public sealed record ConstraintProblem(
    string Name, string SchemaName, string TableName, bool IsDisabled, bool IsForeignKey,
    string? ReferencedSchema, string? ReferencedTable,
    IReadOnlyList<(string Column, string Referenced)> Columns, string? Definition);

/// <summary>The connected database's foreign keys and check constraints (#293).</summary>
/// <param name="NotForReplication">Enabled and not trusted only because they are marked NOT FOR REPLICATION.</param>
/// <param name="SeesAll">False without VIEW DEFINITION: constraints on tables the login can't see are missing.</param>
/// <param name="Problems">The first ones, not trusted before disabled; the counts are of all.</param>
public sealed record ConstraintState(
    int ForeignKeys, int CheckConstraints,
    int UntrustedForeignKeys, int UntrustedChecks,
    int DisabledForeignKeys, int DisabledChecks,
    int NotForReplication, bool SeesAll,
    IReadOnlyList<ConstraintProblem> Problems)
{
    /// <summary>The most constraints read by name, and so scripted.</summary>
    public const int MaxNamed = 200;

    public int Untrusted => UntrustedForeignKeys + UntrustedChecks;
    public int Disabled  => DisabledForeignKeys + DisabledChecks;
}
