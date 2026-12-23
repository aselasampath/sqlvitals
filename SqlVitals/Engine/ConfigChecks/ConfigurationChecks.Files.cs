using System.Globalization;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.ConfigChecks;

// How files grow (#294), and transaction logs in too many pieces (#295).
public static partial class ConfigurationChecks
{
    private const string AzureFiles = "Azure SQL Database manages the database's files and its log.";

    // ── Autogrowth ────────────────────────────────────────────────────────────

    internal static IEnumerable<ConfigCheck> Autogrowth(ServerConfiguration config)
    {
        const string what =
            "A file that grows by a percentage takes a bigger step each time: 10 % of a 1 TB file is 100 GB at once. Queries that need " +
            "the space wait for it, a transaction log's new space is written with zeros first, and one step can fill the disk. " +
            "A fixed size in MB keeps each step short.";
        const string recommended = "A fixed size in MB";

        if (config.IsAzureSqlDatabase)
            return [NotChecked(ConfigCheckKind.Autogrowth, AzureFiles, CurrentDatabase(config))];
        if (config.FileGrowth.Value is not { } files)
            return [NotChecked(ConfigCheckKind.Autogrowth, config.FileGrowth.Why)];

        var databases = files.GroupBy(f => f.Database).ToList();
        var unseen    = databases.Where(db => db.All(f => f.FileName is null)).Select(db => db.Key).ToList();
        var failing   = databases.Where(db => db.Any(f => f.NeedsFixedGrowth))
                                 .OrderBy(db => db.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        var passing   = databases.Where(db => !unseen.Contains(db.Key) && !db.Any(f => f.NeedsFixedGrowth)).ToList();
        var checks    = new List<ConfigCheck>();

        foreach (var db in failing)
        {
            var large = db.Where(f => f.NeedsFixedGrowth).OrderByDescending(f => f.NextGrowthMb).ToList();
            var small = db.Where(f => f.GrowsByPercent && !f.NeedsFixedGrowth).ToList();
            checks.Add(new ConfigCheck(ConfigCheckKind.Autogrowth, db.Key, ConfigCheckStatus.Warn,
                $"{large[0].FileName} grows by {large[0].Growth}%, next {FormatGb(large[0].NextGrowthMb)}" + (large.Count > 1 ? $" (+{large.Count - 1} more)" : ""),
                recommended,
                what + " Here: " + string.Join("; ", large.Select(f =>
                    $"{(f.IsLog ? "log" : "data")} file {f.FileName}, {FormatGb(f.SizeMb)}, would grow by {f.Growth}%: {FormatGb(f.NextGrowthMb)} at once")) +
                "." + SmallFiles(small),
                GrowthScript(db.Key, large)));
        }

        if (passing.Count > 0)
            checks.Add(new ConfigCheck(ConfigCheckKind.Autogrowth, ScopeOf(passing.Select(db => db.Key).ToList(), databases.Count - passing.Count),
                ConfigCheckStatus.Pass, "No file of 1 GB or more grows by a percentage", recommended,
                what + SmallFiles(passing.SelectMany(db => db).Where(f => f.GrowsByPercent).ToList())));

        if (unseen.Count > 0)
            checks.Add(NotChecked(ConfigCheckKind.Autogrowth,
                $"This login can't see the databases' files: it needs VIEW ANY DEFINITION. {Names(unseen)}.", ScopeOf(unseen, databases.Count - unseen.Count)));
        return checks;
    }

    private static string SmallFiles(IReadOnlyList<DatabaseFileGrowth> files) => files.Count == 0 ? ""
        : $" {Plural(files.Count, "file")} under 1 GB also {(files.Count == 1 ? "grows" : "grow")} by a percentage, which matters once " +
          $"{(files.Count == 1 ? "it is" : "they are")} larger: {Names(files.Select(f => $"{f.Database}.{f.FileName}"))}.";

    /// <summary>
    /// A step to grow by, for a file's size: big enough that growths are rare, small enough that one is
    /// quick. A log's is at most 512 MB, as its new space is written with zeros.
    /// </summary>
    public static int RecommendedGrowthMb(long sizeMb, bool isLog) => sizeMb switch
    {
        < 10 * 1024          => 256,
        < 100 * 1024         => 512,
        _ when isLog         => 512,
        _                    => 1024,
    };

    internal static string GrowthScript(string database, IReadOnlyList<DatabaseFileGrowth> files)
    {
        var lines = new List<string>
        {
            "-- Changes only the size of the next growth; no file is resized. Bigger files get a bigger step, so growths stay rare;",
            "-- a log's step is at most 512 MB, because its new space is written with zeros while the database's writes wait.",
        };
        if (files.Any(f => f.InAvailabilityGroup))
            lines.Add("-- The database is in an availability group: run it on the primary replica.");
        foreach (var f in files)
        {
            var step = RecommendedGrowthMb(f.SizeMb, f.IsLog).ToString(CultureInfo.InvariantCulture);
            lines.Add(ScriptText.Comment($"{f.FileName}: {FormatGb(f.SizeMb)}, now {f.Growth}% ({FormatGb(f.NextGrowthMb)} next)."));
            lines.Add($"ALTER DATABASE {UnusedIndexDropScript.QuoteName(database)} MODIFY FILE (NAME = N'{Escape(f.FileName!)}', FILEGROWTH = {step}MB);");
        }
        return string.Join("\n", lines);
    }

    // ── Log fragments ─────────────────────────────────────────────────────────

    internal static IEnumerable<ConfigCheck> LogFragments(ServerConfiguration config)
    {
        const string what =
            "SQL Server divides a transaction log into pieces, virtual log files (VLFs), and adds some each time the log grows. A log that " +
            "grew many times in small steps has thousands, which slows down recovery when the server starts, failovers, restores and log backups.";

        if (config.IsAzureSqlDatabase)
            return [NotChecked(ConfigCheckKind.LogFragments, AzureFiles, CurrentDatabase(config))];
        if (config.Logs.Value is not { } logs)
            return [NotChecked(ConfigCheckKind.LogFragments, config.Logs.Why)];

        var limit       = config.Limits.LogFragments;
        var recommended = $"Under {limit:N0}";
        var read        = logs.Where(l => l.Fragments is not null).ToList();
        var failing     = read.Where(l => l.Fragments >= limit).OrderByDescending(l => l.Fragments).ToList();
        var passing     = read.Where(l => l.Fragments < limit).ToList();
        var checks      = failing.Select(l => new ConfigCheck(ConfigCheckKind.LogFragments, l.Database, ConfigCheckStatus.Warn,
            $"{l.Fragments:N0} in a {FormatGb((long)l.SizeMb)} log", recommended,
            what + " To fix it, set the log's growth to a fixed size first (see Autogrowth), then shrink the log and grow it back in a few big steps.",
            LogScript(l))).ToList();

        if (passing.Count > 0)
        {
            var most = passing.MaxBy(l => l.Fragments)!;
            checks.Add(new ConfigCheck(ConfigCheckKind.LogFragments, ScopeOf(passing.Select(l => l.Database).ToList(), logs.Count - passing.Count),
                ConfigCheckStatus.Pass,
                passing.Count == 1 ? $"{most.Fragments:N0} in a {FormatGb((long)most.SizeMb)} log" : $"Most: {most.Database}, {most.Fragments:N0}",
                recommended, what));
        }

        // The databases that couldn't be read, together when the reason is the same.
        foreach (var why in logs.Where(l => l.Fragments is null).GroupBy(l => l.Problem ?? "The server didn't report it."))
            checks.Add(NotChecked(ConfigCheckKind.LogFragments, $"{why.Key} {Names(why.Select(l => l.Database))}.",
                ScopeOf(why.Select(l => l.Database).ToList(), logs.Count - why.Count())));
        return checks;
    }

    /// <summary>
    /// The steps to grow a log back by, as the size after each: 8 GB at a time, or bigger for a very
    /// large log so there are never more than 16.
    /// </summary>
    internal static IReadOnlyList<long> LogSteps(double sizeMb)
    {
        const long gb8 = 8 * 1024;
        var size = Math.Max(1, (long)Math.Ceiling(sizeMb));
        var step = Math.Max(gb8, (long)Math.Ceiling(size / 16.0 / gb8) * gb8);
        var steps = new List<long>();
        for (var at = step; at < size; at += step)
            steps.Add(at);
        steps.Add(size);
        return steps;
    }

    internal static string LogScript(LogFragmentation log)
    {
        var name  = UnusedIndexDropScript.QuoteName(log.Database);
        var file  = log.LogFile ?? "<the log's logical name>";
        var lines = new List<string>
        {
            "-- Read it through, then uncomment what you decide to run, at a quiet time.",
            "-- First set the log's growth to a fixed size (the Autogrowth check), or it will fragment again.",
        };
        if (log.InAvailabilityGroup)
            lines.Add("-- The database is in an availability group: run it on the primary replica.");
        // Several log files: the script is for the first, by its own size, not the whole log's.
        var sizeMb = log.LogFiles > 1 ? log.LogFileMb : log.SizeMb;
        if (log.LogFiles > 1)
            lines.Add($"-- This log has {log.LogFiles} files, and this is for the first: do steps 2 and 3 for each. One is enough, so consider removing the others.");
        lines.Add(ScriptText.Comment($"USE {name};"));
        lines.Add("-- 1. Free the log's space, so it can shrink.");
        lines.Add(log.RecoveryModel.Equals("SIMPLE", StringComparison.OrdinalIgnoreCase)
            ? "-- CHECKPOINT;"
            : ScriptText.Comment($"BACKUP LOG {name} TO DISK = N'<your backup folder>\\{Escape(log.Database)}_log.trn';") +
              "\n-- Keep this backup with the others: it is part of the log chain.");
        lines.Add("-- 2. Shrink it. If it stays large, the end of the log is still in use: repeat 1 and 2.");
        lines.Add(ScriptText.Comment($"DBCC SHRINKFILE (N'{Escape(file)}', 1);"));
        lines.Add(ScriptText.Comment($"3. Grow it back to its {FormatGb((long)Math.Ceiling(sizeMb))} in fixed steps."));
        lines.AddRange(LogSteps(sizeMb).Select(size => ScriptText.Comment(
            $"ALTER DATABASE {name} MODIFY FILE (NAME = N'{Escape(file)}', SIZE = {size.ToString(CultureInfo.InvariantCulture)}MB);")));
        return string.Join("\n", lines);
    }
}
