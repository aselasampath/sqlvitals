using System.Globalization;

namespace SqlVitals.Engine.TableStatistics;

/// <summary>
/// What says a cached Table Statistics result still holds (#260), read cheaply before it is shown:
/// the database (a restore gives it a new create date), its user tables (how many, and the newest
/// modify_date, which an index created, altered or rebuilt moves on too), the tables locked now,
/// and for one table its own modify_date, its indexes, and when the server started (index usage
/// counts from then). None of it waits on a schema change.
/// </summary>
/// <param name="DatabaseId">DB_ID() of the database read.</param>
/// <param name="CreatedAt">sys.databases.create_date: changes when the database is restored.</param>
/// <param name="UserTables">How many user tables it has: one dropped changes it.</param>
/// <param name="TablesChangedAt">The newest user table's modify_date; null without user tables.</param>
/// <param name="LockedTables">The tables under a schema change now: never served from the cache as if they weren't.</param>
/// <param name="TableChangedAt">The table's modify_date; null when no table was asked for, or it has gone.</param>
/// <param name="IndexCount">The table's rows in sys.indexes, its heap or clustered index included.</param>
/// <param name="IndexesChecksum">A checksum of the table's indexes' ids, names, types, and whether disabled or filtered.</param>
/// <param name="ServerStarted">When the server started, for a table's index usage; null when no table was asked for.</param>
public sealed record TableCacheState(int DatabaseId, DateTime CreatedAt, int UserTables, DateTime? TablesChangedAt,
                                     IReadOnlySet<int> LockedTables, DateTime? TableChangedAt = null, int? IndexCount = null,
                                     int? IndexesChecksum = null, DateTime? ServerStarted = null)
{
    /// <summary>For the table list: the database and its tables. The cache keeps only its hash.</summary>
    public string ListValidator =>
        string.Create(CultureInfo.InvariantCulture, $"{DatabaseId}|{Iso(CreatedAt)}|{UserTables}|{Iso(TablesChangedAt)}");

    /// <summary>
    /// For one table's indexes: the database, the table and its indexes, and the server's start. Null
    /// while the table is locked, or when it has gone: then it is read live, and says so.
    /// </summary>
    public string? IndexValidator(int objectId) =>
        LockedTables.Contains(objectId) || TableChangedAt is null
            ? null
            : string.Create(CultureInfo.InvariantCulture,
                            $"{DatabaseId}|{Iso(CreatedAt)}|{objectId}|{Iso(TableChangedAt)}|{IndexCount}|{IndexesChecksum}|{Iso(ServerStarted)}");

    /// <summary>
    /// <paramref name="list"/> with the tables locked now marked locked, their sizes unknown, and
    /// last in the list, as a live read shows them: a cached list is never kept with a locked table,
    /// so only new locks need marking.
    /// </summary>
    public TableSizeList WithLocks(TableSizeList list) =>
        LockedTables.Count == 0 || !list.Tables.Any(t => !t.IsLocked && LockedTables.Contains(t.ObjectId))
            ? list
            : list with
            {
                Tables = TableSpace.Sorted(list.Tables.Select(t =>
                    LockedTables.Contains(t.ObjectId) ? t with { IsLocked = true, RowsInTable = null, DataPages = null, IndexPages = null, Identity = TableSpace.Unread(t.Identity) } : t)),
            };

    private static string Iso(DateTime? at) => at?.ToString("O", CultureInfo.InvariantCulture) ?? "-";
}
