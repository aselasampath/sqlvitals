using System.Globalization;
using System.Text;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.ConfigChecks;

// Damaged pages and the last clean DBCC CHECKDB (#289).
public static partial class ConfigurationChecks
{
    /// <summary>The most pages listed in one database's check; the rest are counted.</summary>
    public const int MaxPagesListed = 25;

    private const string AzureIntegrity =
        "Azure SQL Database checks its databases' integrity itself, and Microsoft repairs what it finds.";

    internal static IEnumerable<ConfigCheck> DamagedPages(ServerConfiguration config)
    {
        const string what =
            "SQL Server records a page in msdb.dbo.suspect_pages when it reads it and finds it damaged: an 823 or 824 error, a bad " +
            "checksum or a torn page.";
        const string recommended = "None";

        if (config.IsAzureSqlDatabase)
            return [NotChecked(ConfigCheckKind.DamagedPages, AzureIntegrity, CurrentDatabase(config))];
        if (config.SuspectPages.Value is not { } rows)
            return [NotChecked(ConfigCheckKind.DamagedPages, config.SuspectPages.Why)];

        var damaged = SuspectPage.Damaged(rows);
        if (damaged.Count == 0)
            return [new ConfigCheck(ConfigCheckKind.DamagedPages, ConfigCheck.ServerScope, ConfigCheckStatus.Pass, "None", recommended,
                what + " None is marked damaged now. That covers only pages that were read: DBCC CHECKDB reads them all.")];

        const string advice =
            " Check your backups first: find the newest one that restores clean, on another server, and keep every backup until this is " +
            "settled. Then run DBCC CHECKDB to see how far the damage goes, restore the pages or the database, and have the storage " +
            "checked, as damage usually comes from there. Don't start with REPAIR_ALLOW_DATA_LOSS: it repairs by deleting what it " +
            "can't read. A page stops counting once it is restored, repaired or deallocated, or a DBCC CHECKDB since finds the database clean.";
        return damaged.GroupBy(p => p.Database).Select(db =>
        {
            var pages = db.ToList();
            return new ConfigCheck(ConfigCheckKind.DamagedPages, db.Key, ConfigCheckStatus.Warn, Plural(pages.Count, "damaged page"), recommended,
                what + $" {db.Key} has {Plural(pages.Count, "page")} still marked damaged: {PageList(pages)}." + advice,
                CheckDbScript(db.Key));
        });
    }

    // "file 1 (Sales_Data) page 12,345, bad checksum, met 3 times, last on 2026-12-20 04:11; …"
    private static string PageList(IReadOnlyList<SuspectPage> pages)
    {
        var text = string.Join("; ", pages.Take(MaxPagesListed).Select(p => string.Format(CultureInfo.CurrentCulture,
            "file {0}{1} page {2:N0}, {3}, met {4}, last on {5:yyyy-MM-dd HH:mm}",
            p.FileId, p.FileName is null ? "" : $" ({p.FileName})", p.PageId, p.ErrorType, Times(p.ErrorCount), p.LastSeen)));
        return pages.Count <= MaxPagesListed ? text
            : text + string.Format(CultureInfo.CurrentCulture, "; and {0:N0} more", pages.Count - MaxPagesListed);
    }

    private static string Times(int count) => count == 1 ? "once" : string.Format(CultureInfo.CurrentCulture, "{0:N0} times", count);

    internal static IEnumerable<ConfigCheck> LastCheckDb(ServerConfiguration config)
    {
        const string what =
            "DBCC CHECKDB reads every page of a database and checks that it is intact. Without it, damage goes unnoticed and into " +
            "every backup, until no clean backup is left to restore.";

        if (config.IsAzureSqlDatabase)
            return [NotChecked(ConfigCheckKind.LastCheckDb, AzureIntegrity, CurrentDatabase(config))];
        if (config.Integrity.Value is not { } databases)
            return [NotChecked(ConfigCheckKind.LastCheckDb, config.Integrity.Why)];

        var limit       = config.Limits.CheckDbMaxDays;
        var recommended = $"Within {Plural(limit, "day")}";
        var replica     = " This database is in an availability group: each replica has its own files, so a check run on another replica " +
                          "doesn't count for this one, though SQL Server may show the primary's date here.";

        var known   = databases.Where(d => d.LastGood is not null && !(d.IsReadOnly && (d.NeverChecked || d.AgeDays >= limit))).ToList();
        var failing = known.Where(d => d.NeverChecked || d.AgeDays >= limit)
                           .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var passing = known.Except(failing).ToList();
        var unread  = databases.Where(d => d.LastGood is null).ToList();
        var frozen  = databases.Except(known).Except(unread).ToList();
        var checks  = new List<ConfigCheck>();

        checks.AddRange(failing.Select(d => new ConfigCheck(ConfigCheckKind.LastCheckDb, d.Name, ConfigCheckStatus.Warn,
            d.NeverChecked ? "Never" : $"{d.LastGood:yyyy-MM-dd HH:mm} ({Plural(d.AgeDays, "day")} ago)", recommended,
            what + (d.NeverChecked ? " This database has never passed one." : "") + (d.InAvailabilityGroup ? replica : ""),
            CheckDbScript(d.Name))));

        if (passing.Count > 0)
        {
            var oldest = passing.MaxBy(d => d.AgeDays)!;
            checks.Add(new ConfigCheck(ConfigCheckKind.LastCheckDb, ScopeOf(passing.Select(d => d.Name).ToList(), databases.Count - passing.Count),
                ConfigCheckStatus.Pass,
                passing.Count == 1 ? $"{oldest.LastGood:yyyy-MM-dd HH:mm} ({Age(oldest.AgeDays)})" : $"Oldest: {oldest.Name}, {Age(oldest.AgeDays)}",
                recommended, what + (passing.Any(d => d.InAvailabilityGroup)
                    ? " For a database in an availability group, each replica needs its own check: one on another replica doesn't count here."
                    : "")));
        }
        if (frozen.Count > 0)
            checks.Add(NotChecked(ConfigCheckKind.LastCheckDb,
                "Read-only: SQL Server can't record a check in the database, so its date stays the one from before. Check it with DBCC CHECKDB " +
                $"and keep the result yourself. {Names(frozen.Select(d => d.Name))}.", ScopeOf(frozen.Select(d => d.Name).ToList(), databases.Count - frozen.Count)));
        if (unread.Count > 0)
            checks.Add(NotChecked(ConfigCheckKind.LastCheckDb,
                "The date couldn't be read: the login has no access to the database, or it is a replica that can't be read. " +
                $"{Names(unread.Select(d => d.Name))}.", ScopeOf(unread.Select(d => d.Name).ToList(), databases.Count - unread.Count)));
        return checks;

        static string Age(int days) => days == 0 ? "today" : $"{Plural(days, "day")} ago";
    }

    internal static string CheckDbScript(string database) =>
        "-- Reads the whole database: heavy on I/O, and it can use a lot of TempDB. Run it at a quiet time, or on a restored copy.\n" +
        "-- If it reports errors, don't repair yet: check that you have a clean backup first.\n" +
        $"DBCC CHECKDB ({UnusedIndexDropScript.QuoteName(database)}) WITH NO_INFOMSGS, ALL_ERRORMSGS;";

    // ── Shared by the later checks ────────────────────────────────────────────

    // One database by its name, several as "All 12 databases" or "9 other databases".
    private static string ScopeOf(IReadOnlyList<string> names, int others) =>
        names.Count == 1 ? names[0] : AllDatabases(names.Count, others);

    /// <summary>"Sales, HR, Stock and 4 more": the first ten names.</summary>
    internal static string Names(IEnumerable<string> names, int shown = 10)
    {
        var all  = names.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        var text = new StringBuilder(string.Join(", ", all.Take(shown)));
        if (all.Count > shown)
            text.Append(CultureInfo.CurrentCulture, $" and {all.Count - shown:N0} more");
        return text.ToString();
    }

    // The statement as a comment, each of its lines: something to decide on before it is run.
    private static string Commented(string script) =>
        string.Join("\n", script.Split('\n').Select(line => line.StartsWith("--", StringComparison.Ordinal) ? line : ScriptText.Comment(line)));
}
