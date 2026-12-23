using System.Globalization;
using System.Text;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Scripting;

/// <summary>
/// Builds a reviewable T-SQL script that drops duplicate indexes (#292). Only exact duplicates that enforce
/// nothing are live statements; overlapping ones are commented out. The script is never executed here.
/// </summary>
public static class DuplicateIndexDropScript
{
    public static string Build(IEnumerable<DuplicateIndex> indexes, DateTime generatedAt)
    {
        var list = indexes.ToList();
        var sb = new StringBuilder();

        sb.AppendLine("/*");
        sb.AppendLine("  SqlVitals — DROP script for duplicate indexes");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Generated: {generatedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Indexes:   {list.Count}, {list.Count(i => i.CanDrop)} of them dropped, the others commented out");
        sb.AppendLine();
        sb.AppendLine("  REVIEW BEFORE RUNNING:");
        sb.AppendLine("  - Queries or plan guides that name an index in a hint (WITH (INDEX(...))) fail once");
        sb.AppendLine("    it is dropped, even though the index kept is the same. Search your code for the name.");
        sb.AppendLine("    A plan forced in Query Store that uses it can no longer be forced.");
        sb.AppendLine("  - Only exact duplicates are dropped: same keys, order and direction, same included");
        sb.AppendLine("    columns, same filter, compression and storage. Each is dropped only while the index");
        sb.AppendLine("    to keep still exists.");
        sb.AppendLine("  - OVERLAPPING indexes are commented out. The index to keep has the same columns and more,");
        sb.AppendLine("    so it is wider, and a query may read more pages without the narrow one.");
        sb.AppendLine("  - Primary keys, UNIQUE constraints, unique and clustered indexes are never dropped.");
        sb.AppendLine("  - A DROP loses the index definition: each one's columns are in its comment.");
        sb.AppendLine("*/");

        if (list.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("-- No duplicate indexes to drop.");
            return sb.ToString();
        }

        foreach (var db in list.GroupBy(i => i.DatabaseName))
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"USE {UnusedIndexDropScript.QuoteName(db.Key)};");
            sb.AppendLine("GO");

            foreach (var ix in db)
            {
                var table = $"{UnusedIndexDropScript.QuoteName(ix.SchemaName)}.{UnusedIndexDropScript.QuoteName(ix.TableName)}";
                string[] guardAndDrop =
                [
                    $"IF {Exists(table, ix.IndexName)}",
                    $"   AND {Exists(table, ix.KeepIndex)}",
                    $"    DROP INDEX {UnusedIndexDropScript.QuoteName(ix.IndexName)} ON {table};",
                ];

                sb.AppendLine();
                sb.AppendLine(ScriptText.Comment($"{table}.{UnusedIndexDropScript.QuoteName(ix.IndexName)}: {Columns(ix.KeyColumns, ix.IncludedColumns, ix.Filter)}"));
                sb.AppendLine(ScriptText.Comment($"{(ix.Redundancy == IndexRedundancy.Duplicate ? "Duplicate of" : "Overlaps")} {UnusedIndexDropScript.QuoteName(ix.KeepIndex)}: "
                                               + Columns(ix.KeepKeyColumns, ix.KeepIncludedColumns, ix.Filter)));
                sb.AppendLine(ScriptText.Comment(ix.Why));
                sb.AppendLine(CultureInfo.InvariantCulture, $"-- Size: {ix.SizeKb:N0} KB  Reads: {ix.Reads:N0}  Writes: {ix.Writes:N0}");
                if (!ix.CanDrop)
                    sb.AppendLine(ix.Redundancy == IndexRedundancy.Duplicate
                        ? "-- SKIPPED: it enforces uniqueness."
                        : "-- FOR REVIEW: not an exact duplicate. Uncomment it only after checking the queries that read it.");
                foreach (var line in guardAndDrop)
                    sb.AppendLine(ix.CanDrop ? line : ScriptText.Comment(line));
            }

            sb.AppendLine("GO");
        }

        return sb.ToString();
    }

    private static string Columns(string keys, string? included, string? filter) =>
        $"({keys})" + (included is null ? "" : $" INCLUDE ({included})") + (filter is null ? "" : $" WHERE {filter}");

    private static string Exists(string table, string index) =>
        $"EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({Literal(table)}) AND name = {Literal(index)} AND is_disabled = 0)";

    private static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";
}
