using System.Globalization;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Indexes;

/// <summary>How an index is made redundant by another on its table (#292).</summary>
public enum IndexRedundancy
{
    /// <summary>The same key columns in the same order and direction, included columns, filter, compression and storage.</summary>
    Duplicate,

    /// <summary>Its key columns lead the other's, which also holds its included columns.</summary>
    Overlapping,
}

/// <summary>An index as the comparison needs it: its columns, and what decides which of two to keep.</summary>
/// <param name="Index">A clustered or nonclustered rowstore index, neither disabled nor hypothetical.</param>
/// <param name="Descending">Which of its key columns are DESC.</param>
/// <param name="Filter">The filter as SQL Server writes it back; null for none.</param>
/// <param name="Storage">Its compression, filegroup or partition scheme, and partitioning column: the same text when both are the same.</param>
public sealed record ComparedIndex(
    ExistingIndex Index, IReadOnlySet<string> Descending, bool IsPrimaryKey, string? Filter, string Storage,
    long SizeKb, long Reads, long Writes)
{
    /// <summary>It enforces a rule, or is the table: never suggested for removal.</summary>
    public bool IsProtected => Index.IsUnique || Index.BacksConstraint || Index.IsClustered;

    public string Name => Index.Name ?? "";
}

/// <summary>
/// Compares a database's indexes with each other (#292). Each result is one index that another makes
/// redundant, so a group of three equal ones is two results with the same index to keep.
/// </summary>
/// <remarks>
/// An index offered for review because it overlaps is never itself named as the one to keep for another
/// overlap, so following every row leaves an index that serves each of them.
/// </remarks>
public static class DuplicateIndexes
{
    /// <summary>The redundant indexes of one database: exact duplicates first, then the largest.</summary>
    public static IReadOnlyList<DuplicateIndex> Find(string database, IEnumerable<ComparedIndex> indexes, DateTime captured) =>
        indexes.Where(i => i.Index is { Type: 1 or 2, IsDisabled: false, IsHypothetical: false, Name: not null } && i.Index.KeyColumns.Count > 0)
               .GroupBy(i => (i.Index.SchemaName, i.Index.TableName))
               .SelectMany(table => OfTable(table.ToList()).Select(p => Row(database, p, captured)))
               .OrderBy(d => d.Redundancy).ThenByDescending(d => d.SizeKb)
               .ThenBy(d => d.SchemaName, StringComparer.Ordinal).ThenBy(d => d.TableName, StringComparer.Ordinal)
               .ThenBy(d => d.IndexName, StringComparer.Ordinal)
               .ToList();

    private sealed record Pair(ComparedIndex Extra, ComparedIndex Keep, IndexRedundancy Redundancy);

    private static List<Pair> OfTable(List<ComparedIndex> table)
    {
        var result    = new List<Pair>();
        var clustered = table.FirstOrDefault(i => i.Index.IsClustered);

        // The exact duplicates: one of each group stays, the others are listed against it.
        var distinct = new List<ComparedIndex>();
        if (clustered is not null)
            distinct.Add(clustered);
        foreach (var group in table.Where(i => !i.Index.IsClustered).GroupBy(Definition))
        {
            var ordered = group.Order(WorthKeeping).ToList();
            distinct.Add(ordered[0]);
            result.AddRange(ordered.Skip(1).Select(extra => new Pair(extra, ordered[0], IndexRedundancy.Duplicate)));
        }

        // The overlaps, among what is left. Of two that cover each other, only the one less worth keeping.
        var coveredBy = distinct.Where(i => !i.IsProtected)
            .Select(i => (Index: i, By: distinct.Where(k => !ReferenceEquals(k, i) && Covers(k, i, clustered)
                                                           && !(!k.IsProtected && Covers(i, k, clustered) && WorthKeeping.Compare(i, k) < 0)).ToList()))
            .Where(c => c.By.Count > 0)
            .ToList();
        var offered = coveredBy.Select(c => c.Index).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var (index, by) in coveredBy)
        {
            // The narrowest that stays, one that is read if it can be. With none, dropping this one would rest on another that is offered too.
            var keep = by.Where(k => !offered.Contains(k))
                         .OrderBy(k => k.Index.IsClustered).ThenBy(k => NotReadUnlike(k, index)).ThenBy(k => k.Index.KeyColumns.Count + k.Index.OtherColumns.Count)
                         .ThenBy(k => k, WorthKeeping).FirstOrDefault();
            if (keep is not null)
                result.Add(new Pair(index, keep, IndexRedundancy.Overlapping));
        }
        return result;
    }

    // Never read, while the other is: Unused Indexes may offer it, so dropping both is one click away.
    private static bool NotReadUnlike(ComparedIndex keep, ComparedIndex extra) => keep.Reads == 0 && extra.Reads > 0 && !keep.IsProtected;

    // What makes two indexes the same: everything DROP INDEX would lose, apart from the name.
    private static string Definition(ComparedIndex i) => string.Join("\n",
        KeyText(i),
        string.Join(", ", i.Index.OtherColumns.Order(StringComparer.Ordinal).Select(UnusedIndexDropScript.QuoteName)),
        i.Filter ?? "",
        i.Storage);

    // The primary key, then a UNIQUE constraint, a unique index, the one read most, the narrower, the name.
    private static readonly Comparer<ComparedIndex> WorthKeeping = Comparer<ComparedIndex>.Create((a, b) =>
        Rank(a).CompareTo(Rank(b)) is var rank and not 0 ? rank
        : b.Reads.CompareTo(a.Reads) is var reads and not 0 ? reads
        : (a.Index.KeyColumns.Count + a.Index.OtherColumns.Count).CompareTo(b.Index.KeyColumns.Count + b.Index.OtherColumns.Count) is var width and not 0 ? width
        : string.CompareOrdinal(a.Name, b.Name));

    private static int Rank(ComparedIndex i) => i.IsPrimaryKey ? 0 : i.Index.BacksConstraint ? 1 : i.Index.IsUnique ? 2 : 3;

    // `wide` can do all `narrow` does: narrow's keys lead its keys, in the same directions, and it holds the rest.
    private static bool Covers(ComparedIndex wide, ComparedIndex narrow, ComparedIndex? clustered)
    {
        // A filter must be the same: one that holds other rows, or more of them, isn't the same index.
        if (!string.Equals(wide.Filter, narrow.Filter, StringComparison.Ordinal))
            return false;

        var clusteredKey = clustered?.Index.KeyColumns ?? [];
        var keys = IndexColumns.EffectiveKeys(wide.Index, clusteredKey);
        if (keys.Count < narrow.Index.KeyColumns.Count)
            return false;
        for (var i = 0; i < narrow.Index.KeyColumns.Count; i++)
        {
            var column = narrow.Index.KeyColumns[i];
            // A column past the index's own keys comes from the clustered key, with its direction.
            var from = wide.Index.KeyColumns.Contains(keys[i], StringComparer.Ordinal) ? wide : clustered;
            if (keys[i] != column || from!.Descending.Contains(column) != narrow.Descending.Contains(column))
                return false;
        }
        return IndexColumns.HoldsAll(wide.Index, clusteredKey, narrow.Index.OtherColumns);
    }

    private static DuplicateIndex Row(string database, Pair pair, DateTime captured)
    {
        var (extra, keep, redundancy) = pair;
        return new DuplicateIndex(
            database, extra.Index.SchemaName, extra.Index.TableName, extra.Name, redundancy, keep.Name,
            Why(pair), KeyText(extra), IncludedText(extra), extra.Filter, extra.SizeKb, extra.Reads, extra.Writes,
            KeyText(keep), IncludedText(keep), keep.SizeKb, keep.Reads, keep.Writes,
            redundancy == IndexRedundancy.Duplicate && !extra.IsProtected, captured);
    }

    private static string Why(Pair pair)
    {
        var (extra, keep, redundancy) = pair;
        var enforces = keep.IsPrimaryKey ? "it is the primary key" : keep.Index.BacksConstraint ? "it backs a UNIQUE constraint" : "it enforces uniqueness";

        if (redundancy == IndexRedundancy.Duplicate)
            return extra.IsProtected
                    ? $"Both enforce uniqueness on the same columns, so neither is offered for removal. One is enough: check which one foreign keys and code rely on."
                : keep.IsProtected
                    ? $"Keep {keep.Name}: {enforces}, on the same columns."
                : keep.Reads > extra.Reads
                    ? string.Format(CultureInfo.CurrentCulture, "Keep {0}: the same index, read more often ({1:N0} reads against {2:N0}).", keep.Name, keep.Reads, extra.Reads)
                    : $"Keep either: they are the same index and read as often. {keep.Name} is first by name.";

        if (keep.Index.IsClustered)
            return $"{keep.Name}, the clustered index, starts with the same key and holds every column. This one is narrower, so a query that reads much of it may still be cheaper with it.";

        if (NotReadUnlike(keep, extra))
            return $"Remove one of the two, never both. {keep.Name} has every column this one has, but it hasn't been read since SQL Server started, so it may be on Unused Indexes too. "
                 + "Dropping that one instead keeps the index queries use now.";

        var same = extra.Index.KeyColumns.Count == keep.Index.KeyColumns.Count;
        return $"Keep {keep.Name}: its key {(same ? "is the same" : "starts with this one's")} and it has every column this one has"
             + (keep.Storage != extra.Storage ? ", but its compression, filegroup or partitioning is different" : "")
             + ". It may be wider, so check the queries that read this one.";
    }

    private static string KeyText(ComparedIndex i) =>
        string.Join(", ", i.Index.KeyColumns.Select(c => UnusedIndexDropScript.QuoteName(c) + (i.Descending.Contains(c) ? " DESC" : "")));

    private static string? IncludedText(ComparedIndex i) =>
        i.Index.OtherColumns.Count == 0 ? null : string.Join(", ", i.Index.OtherColumns.Select(UnusedIndexDropScript.QuoteName));
}
