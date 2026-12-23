using System.Globalization;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.ConfigChecks;

// Foreign keys and check constraints SQL Server doesn't trust, or that are switched off (#293).
public static partial class ConfigurationChecks
{
    internal static ConfigCheck Constraints(ServerConfiguration config)
    {
        const string what =
            "A constraint switched back on without checking the rows already there is \"not trusted\": new rows are checked, but rows that " +
            "break the rule may already be in the table, and the optimizer can't rely on it, for example to skip a join it doesn't need. " +
            "A disabled constraint checks nothing, new rows included.";
        const string recommended = "All trusted";

        var database = CurrentDatabase(config);
        if (config.Constraints.Value is not { } state)
            return NotChecked(ConfigCheckKind.Constraints, config.Constraints.Why, database);

        var scope = $" This covers {database} only, the connection's database.";
        var notes = (state.NotForReplication == 0 ? ""
                        : $" {Plural(state.NotForReplication, "constraint")} marked NOT FOR REPLICATION {(state.NotForReplication == 1 ? "isn't" : "aren't")} trusted either: " +
                          "SQL Server never trusts those, whatever is done, so they aren't a warning.")
                  + (state.SeesAll ? ""
                        : " This login can't see every table (it lacks VIEW DEFINITION in the database), so constraints on the others are missing here.");
        var total = $"{Plural(state.ForeignKeys, "foreign key")} and {Plural(state.CheckConstraints, "check constraint")}";

        if (state.Untrusted == 0 && state.Disabled == 0)
        {
            // Nothing wrong in what it sees; with tables it can't see, that isn't a pass.
            return new ConfigCheck(ConfigCheckKind.Constraints, database, state.SeesAll ? ConfigCheckStatus.Pass : ConfigCheckStatus.NotChecked,
                state.ForeignKeys + state.CheckConstraints == 0 ? "No constraints" : total, recommended, what + scope + notes);
        }

        var found = new List<string>();
        if (state.Untrusted > 0)
            found.Add($"{Counts(state.UntrustedForeignKeys, state.UntrustedChecks)} not trusted");
        if (state.Disabled > 0)
            found.Add($"{Counts(state.DisabledForeignKeys, state.DisabledChecks)} disabled");
        return new ConfigCheck(ConfigCheckKind.Constraints, database, ConfigCheckStatus.Warn, string.Join(", ", found), recommended,
            what + scope + $" Of its {total}:" + Named(state, disabled: false) + Named(state, disabled: true) + notes,
            ConstraintScript(config, state));
    }

    // "2 foreign keys and 1 check constraint", leaving out a kind that has none.
    private static string Counts(int foreignKeys, int checks) => string.Join(" and ", new[]
    {
        foreignKeys > 0 ? Plural(foreignKeys, "foreign key") : null,
        checks > 0 ? Plural(checks, "check constraint") : null,
    }.OfType<string>());

    // " Not trusted: FK_Orders_Customers on dbo.Orders, … and 12 more."
    private static string Named(ConstraintState state, bool disabled)
    {
        const int shown = 10;
        var count = disabled ? state.Disabled : state.Untrusted;
        if (count == 0)
            return "";
        var names = state.Problems.Where(p => p.IsDisabled == disabled).Take(shown).Select(p => $"{p.Name} on {p.SchemaName}.{p.TableName}").ToList();
        var more  = count - names.Count;
        return (disabled ? " Disabled: " : " Not trusted: ") + string.Join(", ", names) +
               (more > 0 ? string.Format(CultureInfo.CurrentCulture, "{0}{1:N0} more", names.Count > 0 ? " and " : "", more) : "") + ".";
    }

    internal static string ConstraintScript(ServerConfiguration config, ConstraintState state)
    {
        var lines = new List<string>
        {
            "-- Checking a constraint reads the whole table and holds a schema lock on it meanwhile, so queries wait: run it at a quiet",
            "-- time. It fails (error 547) while a row breaks the rule: run its SELECT first, and correct or remove what it returns.",
        };
        // Azure SQL Database has no USE: the script is run in the database.
        if (!config.IsAzureSqlDatabase)
            lines.Add($"USE {UnusedIndexDropScript.QuoteName(CurrentDatabase(config))};");

        foreach (var c in state.Problems)
        {
            var table = $"{UnusedIndexDropScript.QuoteName(c.SchemaName)}.{UnusedIndexDropScript.QuoteName(c.TableName)}";
            var fix   = $"{BreakingRows(c, table)}\nALTER TABLE {table} WITH CHECK CHECK CONSTRAINT {UnusedIndexDropScript.QuoteName(c.Name)};";
            lines.Add("");
            lines.Add(ScriptText.Comment($"{c.Name} on {c.SchemaName}.{c.TableName}: {(c.IsDisabled ? "disabled" : "not trusted")}"));
            if (c.IsDisabled)
            {
                lines.Add("-- Someone may have switched it off on purpose: find out before switching it on.");
                lines.Add(Commented(fix));
            }
            else
                lines.Add(fix);
        }

        var left = state.Untrusted + state.Disabled - state.Problems.Count;
        if (left > 0)
        {
            lines.Add("");
            lines.Add($"-- {left.ToString("N0", CultureInfo.CurrentCulture)} more aren't in this script: run these, then check again.");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The rows that break a constraint. A foreign key ignores a row with a NULL in any of its
    /// columns; a check constraint is broken only when its condition is false, not when it is unknown.
    /// A rule the login can't see is said to be unread: a query that finds nothing would look like clean data.
    /// </summary>
    internal static string BreakingRows(ConstraintProblem c, string table)
    {
        if (!c.IsForeignKey)
            return c.Definition is { } rule
                ? $"SELECT * FROM {table} WHERE NOT {ScriptText.OneLine(rule)};"
                : "-- This login can't see the constraint's rule, so there is no query here for the rows that break it: look for them first.";
        if (c.ReferencedTable is null || c.Columns.Count == 0 || c.Columns.Any(k => k.Referenced.Length == 0))
            return "-- This login can't see the table this key points at, so there is no query here for the rows that break it: look for them first.";

        var parent  = $"{UnusedIndexDropScript.QuoteName(c.ReferencedSchema ?? "")}.{UnusedIndexDropScript.QuoteName(c.ReferencedTable)}";
        var notNull = c.Columns.Select(k => $"c.{UnusedIndexDropScript.QuoteName(k.Column)} IS NOT NULL");
        var match   = c.Columns.Select(k => $"p.{UnusedIndexDropScript.QuoteName(k.Referenced)} = c.{UnusedIndexDropScript.QuoteName(k.Column)}");
        return $"SELECT c.* FROM {table} AS c WHERE {string.Join(" AND ", notNull)}\n" +
               $"  AND NOT EXISTS (SELECT 1 FROM {parent} AS p WHERE {string.Join(" AND ", match)});";
    }
}
