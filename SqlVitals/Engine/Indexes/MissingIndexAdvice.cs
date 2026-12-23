using SqlVitals.Engine.Models;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Indexes;

/// <summary>How a missing-index suggestion compares with the indexes its table already has (#285).</summary>
public enum MissingIndexMatch
{
    /// <summary>The existing indexes couldn't be read, so nothing is claimed.</summary>
    NotCompared,

    /// <summary>Nothing similar exists.</summary>
    New,

    /// <summary>An existing index has a matching leading key and lacks only some columns.</summary>
    Extend,

    /// <summary>An existing index already has the key and included columns it needs.</summary>
    Covered,
}

/// <summary>An index a table already has, as the catalog says it (#285).</summary>
/// <param name="Name">Null for a heap, which is listed so that a table without an index still counts as read.</param>
/// <param name="Type">sys.indexes.type: 0 heap, 1 clustered, 2 nonclustered; anything else can't serve a suggestion.</param>
/// <param name="BacksConstraint">A primary key or UNIQUE constraint: its columns can't be widened.</param>
/// <param name="KeyColumns">In key order.</param>
/// <param name="OtherColumns">Included columns, and a partitioning column that isn't in the key.</param>
public sealed record ExistingIndex(
    string SchemaName, string TableName, string? Name, int Type,
    bool IsUnique, bool BacksConstraint, bool IsFiltered, bool IsDisabled, bool IsHypothetical,
    IReadOnlyList<string> KeyColumns, IReadOnlyList<string> OtherColumns)
{
    public bool IsClustered => Type == 1;

    /// <summary>
    /// It can serve any query a suggestion is for. A filtered index holds only some rows, a disabled or
    /// hypothetical one none, and a columnstore, XML, spatial or hash index has no key to seek in order.
    /// </summary>
    public bool CanServe => Type is 1 or 2 && !IsFiltered && !IsDisabled && !IsHypothetical && KeyColumns.Count > 0;
}

/// <summary>
/// What SQL Server's missing-index views leave out (#285): how much a suggestion is worth, by how often it
/// was wanted as well as its estimated improvement, and how it compares with the table's existing indexes
/// and with the other suggestions.
/// </summary>
public static class MissingIndexAdvice
{
    /// <summary>From this impact score, a suggestion wanted <see cref="CriticalUses"/> times is CRITICAL.</summary>
    public const double CriticalScore = 100_000;

    /// <summary>From this impact score, a suggestion wanted <see cref="WarningUses"/> times is WARNING.</summary>
    public const double WarningScore = 10_000;

    public const long CriticalUses = 100;
    public const long WarningUses  = 10;

    /// <summary>
    /// The severity: the impact score (uses x cost x estimated improvement), so it agrees with the order,
    /// and at least so many uses, so one very expensive query on its own never makes a suggestion CRITICAL.
    /// </summary>
    public static string Severity(long uses, double impactScore) =>
        impactScore >= CriticalScore && uses >= CriticalUses ? "CRITICAL"
        : impactScore >= WarningScore && uses >= WarningUses ? "WARNING"
        : "INFO";

    /// <summary>
    /// The suggestions, each with its severity, how it compares with <paramref name="existing"/> (null when
    /// those couldn't be read), and how many of the others on its table it overlaps.
    /// </summary>
    public static IReadOnlyList<MissingIndex> Assess(IReadOnlyList<MissingIndex> suggestions, IReadOnlyList<ExistingIndex>? existing)
    {
        var tables = (existing ?? []).ToLookup(i => (i.SchemaName, i.TableName));
        var needs  = suggestions.Select(Need.Of).ToList();

        var result = new List<MissingIndex>(suggestions.Count);
        for (var i = 0; i < suggestions.Count; i++)
        {
            var suggestion = suggestions[i];
            var overlaps   = Enumerable.Range(0, suggestions.Count)
                                       .Count(j => j != i && SameTable(suggestion, suggestions[j]) && Overlap(needs[i], needs[j]));
            var assessed = suggestion with
            {
                Severity          = Severity(suggestion.UserSeeks + suggestion.UserScans, suggestion.ImpactScore),
                OverlappingOthers = overlaps,
            };
            result.Add(Compare(assessed, needs[i], tables[(suggestion.SchemaName, suggestion.TableName)].ToList()));
        }
        return result;
    }

    // Every table has a row, a heap included: none means the login can't see its indexes.
    private static MissingIndex Compare(MissingIndex suggestion, Need need, List<ExistingIndex> indexes)
    {
        if (indexes.Count == 0 || need.Keys.Count == 0)
            return suggestion with { Match = MissingIndexMatch.NotCompared };

        // A nonclustered index holds the clustered key too, as the row's locator. A hypothetical clustered
        // index, which a tuning tool can leave on a heap, is in none.
        var clusteredKey = indexes.FirstOrDefault(i => i is { IsClustered: true, IsHypothetical: false })?.KeyColumns ?? [];
        var usable = indexes.Where(i => i.CanServe).ToList();

        var covering = usable.Where(i => Covers(i, clusteredKey, need))
                             .OrderBy(i => i.IsClustered).ThenBy(i => i.KeyColumns.Count + i.OtherColumns.Count)
                             .ThenBy(i => i.Name, StringComparer.Ordinal).FirstOrDefault();
        if (covering is not null)
            return suggestion with { Match = MissingIndexMatch.Covered, ExistingIndex = covering.Name };

        var extension = usable.Select(i => Extend(i, clusteredKey, need)).OfType<Extension>()
                              .OrderBy(e => e.Keys.Count + e.Included.Count).ThenBy(e => e.Keys.Count)
                              .ThenBy(e => e.Index.Name, StringComparer.Ordinal).FirstOrDefault();
        if (extension is null)
            return suggestion with { Match = MissingIndexMatch.New };

        return suggestion with
        {
            Match              = MissingIndexMatch.Extend,
            ExistingIndex      = extension.Index.Name,
            KeyColumnsToAdd    = List(extension.Keys),
            IncludeColumnsToAdd = List(extension.Included),
        };
    }

    private static bool Covers(ExistingIndex index, IReadOnlyList<string> clusteredKey, Need need)
    {
        // In a non-unique nonclustered index the clustered key's columns follow its own, as key columns.
        var keys = index is { IsClustered: false, IsUnique: false }
            ? index.KeyColumns.Concat(clusteredKey).Distinct(StringComparer.Ordinal).ToList()
            : index.KeyColumns;
        if (keys.Count < need.Keys.Count || !need.Leads(keys))
            return false;
        return index.IsClustered || need.All.All(Holds(index, clusteredKey).Contains);
    }

    private static HashSet<string> Holds(ExistingIndex index, IReadOnlyList<string> clusteredKey) =>
        index.KeyColumns.Concat(index.OtherColumns).Concat(clusteredKey).ToHashSet(StringComparer.Ordinal);

    // The columns that would make the index serve the suggestion, null when its key doesn't lead that way.
    private static Extension? Extend(ExistingIndex index, IReadOnlyList<string> clusteredKey, Need need)
    {
        if (index.IsClustered || index.BacksConstraint || !need.Leads(index.KeyColumns))
            return null;

        var keys = need.Keys.Except(index.KeyColumns, StringComparer.Ordinal).ToList();
        // Another key column would change what a unique index enforces.
        if (keys.Count > 0 && index.IsUnique)
            return null;

        var holds = Holds(index, clusteredKey);
        return new Extension(index, keys, need.All.Except(keys, StringComparer.Ordinal).Where(c => !holds.Contains(c)).ToList());
    }

    private static bool SameTable(MissingIndex a, MissingIndex b) =>
        a.DatabaseName == b.DatabaseName && a.SchemaName == b.SchemaName && a.TableName == b.TableName;

    /// <summary>
    /// One index could have a key that serves both: of the sets each one's key starts with (its equality
    /// columns, then its inequality columns too), one always holds the other. INCLUDE columns don't matter.
    /// </summary>
    private static bool Overlap(Need a, Need b) =>
        a.Keys.Count > 0 && b.Keys.Count > 0
        && a.Prefixes.All(p => b.Prefixes.All(q => p.IsSubsetOf(q) || q.IsSubsetOf(p)));

    private static string? List(IReadOnlyList<string> columns) =>
        columns.Count == 0 ? null : string.Join(", ", columns.Select(UnusedIndexDropScript.QuoteName));

    private sealed record Extension(ExistingIndex Index, IReadOnlyList<string> Keys, IReadOnlyList<string> Included);

    /// <summary>A suggestion's columns, unquoted. Names come from the same catalog as the indexes', so they compare exactly.</summary>
    private sealed record Need(IReadOnlyList<string> Equality, IReadOnlyList<string> Inequality, IReadOnlyList<string> Included)
    {
        public IReadOnlyList<string> Keys { get; } = [.. Equality, .. Inequality];

        public IReadOnlyList<string> All { get; } = [.. Equality, .. Inequality, .. Included];

        public IReadOnlyList<HashSet<string>> Prefixes { get; } =
            new[] { Equality, [.. Equality, .. Inequality] }.Where(p => p.Count > 0)
                .Select(p => p.ToHashSet(StringComparer.Ordinal)).ToList();

        public static Need Of(MissingIndex s) => new(MissingIndexCreateScript.ParseColumns(s.EqualityColumns),
                                                     MissingIndexCreateScript.ParseColumns(s.InequalityColumns),
                                                     MissingIndexCreateScript.ParseColumns(s.IncludedColumns));

        /// <summary>
        /// As far as both go, <paramref name="keys"/> are the equality columns in any order, then the
        /// inequality ones in any order (the views list them in the table's column order, not by use).
        /// </summary>
        public bool Leads(IReadOnlyList<string> keys)
        {
            for (var i = 0; i < Math.Min(keys.Count, Keys.Count); i++)
                if (!(i < Equality.Count ? Equality : Inequality).Contains(keys[i], StringComparer.Ordinal))
                    return false;
            return keys.Count > 0;
        }
    }
}
