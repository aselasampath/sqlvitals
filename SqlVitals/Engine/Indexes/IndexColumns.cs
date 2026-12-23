namespace SqlVitals.Engine.Indexes;

/// <summary>
/// What an index really holds, counting the clustered index's key, which every nonclustered index carries as
/// the row's locator. Shared by the comparison of missing-index suggestions with existing indexes (#285) and
/// of existing indexes with each other (#292).
/// </summary>
internal static class IndexColumns
{
    /// <summary>
    /// The key columns as SQL Server orders the rows: in a non-unique nonclustered index the clustered key's
    /// columns follow its own, as key columns. In a unique one they are only held, not ordered by.
    /// </summary>
    public static IReadOnlyList<string> EffectiveKeys(ExistingIndex index, IReadOnlyList<string> clusteredKey) =>
        index is { IsClustered: false, IsUnique: false }
            ? index.KeyColumns.Concat(clusteredKey).Distinct(StringComparer.Ordinal).ToList()
            : index.KeyColumns;

    /// <summary>Every column a nonclustered index holds. A clustered index holds all of the table's.</summary>
    public static HashSet<string> Holds(ExistingIndex index, IReadOnlyList<string> clusteredKey) =>
        index.KeyColumns.Concat(index.OtherColumns).Concat(clusteredKey).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="index"/> holds all of <paramref name="columns"/>.</summary>
    public static bool HoldsAll(ExistingIndex index, IReadOnlyList<string> clusteredKey, IEnumerable<string> columns) =>
        index.IsClustered || columns.All(Holds(index, clusteredKey).Contains);
}
