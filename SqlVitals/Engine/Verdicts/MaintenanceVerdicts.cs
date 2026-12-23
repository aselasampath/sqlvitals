using System.Globalization;
using SqlVitals.Engine.AgentJobs;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Verdicts;

/// <summary>
/// Index Health's verdict (#150): the missing indexes SQL Server asks for, the most valuable
/// first, and the unused ones that only cost writes.
/// </summary>
public static class IndexHealthVerdict
{
    /// <summary>Opens the Missing Indexes tab with the most valuable selected.</summary>
    public const string ShowMissing = "show-missing";

    /// <summary>Opens the Unused Indexes tab.</summary>
    public const string ShowUnused = "show-unused";

    /// <summary>Opens the Duplicate Indexes tab.</summary>
    public const string ShowDuplicates = "show-duplicates";

    /// <summary>The suggestion the verdict names: the highest impact score, as the grid is ordered (#285).</summary>
    public static MissingIndex? Top(IEnumerable<MissingIndex> missing) => missing
        .OrderByDescending(m => m.ImpactScore).FirstOrDefault();

    private static string Compared(MissingIndex top) => top.Match switch
    {
        MissingIndexMatch.Covered => $"{top.ExistingIndex} already has the columns it needs, so don't create it: look at why the queries don't use that index.",
        MissingIndexMatch.Extend  => $"Widening {top.ExistingIndex} would do instead: add {top.ColumnsToAdd}.",
        MissingIndexMatch.New     => "No existing index is similar; every index slows writes.",
        _                         => "It couldn't be compared with the table's existing indexes: check them before creating it.",
    };

    // "2 duplicate indexes take 1.2 GB; 3 more overlap another." Empty when there are none.
    private static string Duplicated(IReadOnlyList<DuplicateIndex> duplicates)
    {
        var exact    = duplicates.Where(d => d.Redundancy == IndexRedundancy.Duplicate).ToList();
        var overlaps = duplicates.Count - exact.Count;
        return (exact.Count, overlaps) switch
        {
            (0, 0) => "",
            (0, _) => string.Format(CultureInfo.CurrentCulture, "{0} another", Sizes.Plural(overlaps, "index overlaps", "indexes overlap")),
            _      => string.Format(CultureInfo.CurrentCulture, "{0} {1}{2}", Sizes.Plural(exact.Count, "duplicate index takes", "duplicate indexes take"),
                                    Sizes.Kb(exact.Sum(d => d.SizeKb)), overlaps == 0 ? "" : string.Format(CultureInfo.CurrentCulture, "; {0:N0} more {1} another", overlaps, overlaps == 1 ? "overlaps" : "overlap")),
        };
    }

    /// <param name="duplicates">The duplicate and overlapping indexes (#292); null when they couldn't be read.</param>
    public static PageVerdict From(IReadOnlyList<MissingIndex> missing, IReadOnlyList<UnusedIndex> unused, IReadOnlyList<DuplicateIndex>? duplicates)
    {
        var duplicated = Duplicated(duplicates ?? []);
        var culture = CultureInfo.CurrentCulture;
        var unusedText = unused.Count == 0 ? "No index is maintained without being read."
            : string.Format(culture, "{0} only cost writes: not read since the server started, updated {1:N0} times.",
                            Sizes.Plural(unused.Count, "unused index", "unused indexes"), unused.Sum(u => u.UserUpdates));
        if (duplicates is null)
            unusedText += " Duplicate indexes couldn't be checked.";
        else if (duplicated.Length > 0)
            unusedText += $" {duplicated}.";
        List<VerdictAction> moreActions = unused.Count == 0 ? [] : [new(ShowUnused, "Unused indexes")];
        if (duplicated.Length > 0)
            moreActions.Add(new(ShowDuplicates, "Duplicate indexes"));

        if (Top(missing) is not { } top)
            return new PageVerdict(moreActions.Count == 0 ? VerdictLevel.Ok : VerdictLevel.Info, "SQL Server suggests no missing index",
                unusedText + " Both lists start again when SQL Server restarts.", moreActions);

        var critical = missing.Count(m => m.Severity.Equals("CRITICAL", StringComparison.OrdinalIgnoreCase));
        var headline = string.Format(culture, "{0} suggested{1}; the most valuable on {2}.{3}.{4}",
                                     Sizes.Plural(missing.Count, "missing index", "missing indexes"),
                                     critical > 0 ? string.Format(culture, ", {0:N0} critical", critical) : "",
                                     top.DatabaseName, top.SchemaName, top.TableName);
        var keys = string.Join(", ", new[] { top.EqualityColumns, top.InequalityColumns }.Where(c => !string.IsNullOrWhiteSpace(c)));
        var why = string.Format(culture, "It would serve {0:N0} seeks and {1:N0} scans (impact {2:N0}), on {3}. {4} ",
                                top.UserSeeks, top.UserScans, top.ImpactScore, keys.Length == 0 ? "the columns listed" : keys, Compared(top))
                + unusedText;
        return new PageVerdict(critical > 0 ? VerdictLevel.Warning : VerdictLevel.Info, headline, why,
                               [new(ShowMissing, "Show it"), .. moreActions]);
    }
}

/// <summary>
/// Stale Stats' verdict (#150): the statistics past the changes that start an automatic update (#286), by the
/// rule Table Statistics uses, the furthest past it named, and whether SQL Server will update it by itself.
/// </summary>
public static class StaleStatsVerdict
{
    /// <summary>Selects the statistic the verdict names.</summary>
    public const string ShowWorst = "show-worst";

    /// <summary>
    /// The statistic the verdict names: the furthest past its threshold, or the nearest to it (changes divided
    /// by the threshold), then the most changes. One whose row count is unknown comes last.
    /// </summary>
    public static StaleStatistic? Worst(IEnumerable<StaleStatistic> stats) => stats
        .Where(s => s.ModificationsSinceLastUpdate > 0)
        .OrderByDescending(s => s.TimesThreshold ?? 0).ThenByDescending(s => s.ModificationsSinceLastUpdate).FirstOrDefault();

    public static PageVerdict From(IReadOnlyList<StaleStatistic> stats)
    {
        var culture = CultureInfo.CurrentCulture;
        if (Worst(stats) is not { } worst)
            return new PageVerdict(VerdictLevel.Ok, "No statistic has changes pending",
                stats.Count == 0 ? "The connected database has no statistics with rows changed since their last update."
                    : string.Format(culture, "{0} listed, none with a row changed since its last update.", Sizes.Plural(stats.Count, "statistic", "statistics")));

        var stale = stats.Count(s => s.IsPastThreshold);
        var name  = $"{worst.DatabaseName}.{worst.SchemaName}.{worst.TableName} ({worst.StatisticsName})";
        var rows  = worst.RowsInTable is > 0 ? string.Format(culture, " of its {0:N0} rows", worst.RowsInTable) : "";
        var changed = worst.Threshold is { } threshold
            ? string.Format(culture, "{0:N0} changes{1}, {2} the {3:N0} that start an automatic update", worst.ModificationsSinceLastUpdate, rows,
                            worst.IsPastThreshold ? string.Format(culture, "{0:0.0} times", worst.TimesThreshold) : "under", threshold)
            : string.Format(culture, "{0:N0} changes on a table whose row count isn't known", worst.ModificationsSinceLastUpdate);
        var age = worst.LastUpdated is { } updated
            ? string.Format(culture, "last updated {0:yyyy-MM-dd}{1}", updated, worst.DaysOld is { } days ? $", {days:N0} days ago" : "")
            : "never updated";
        var rule = worst.CompatibilityLevel is null
            ? " The database's compatibility level couldn't be read, so the threshold is the one for level 130 and later." : "";

        if (stale == 0)
            return new PageVerdict(VerdictLevel.Info, "No statistic is past its automatic update threshold",
                $"The nearest is {name}: {changed}, {age}. {AutoUpdate(worst)}{rule}",
                [new(ShowWorst, "Show it")]);

        return new PageVerdict(VerdictLevel.Warning,
            string.Format(culture, "{0} past {1} automatic update threshold; the furthest, {2}",
                          Sizes.Plural(stale, "statistic is", "statistics are"), stale == 1 ? "its" : "their", name),
            $"{changed}, {age}. The optimizer plans with row counts that are out of date, which can pick a scan or a small memory grant. " +
            $"{AutoUpdate(worst)} Select rows and generate the UPDATE STATISTICS script to update them now.{rule}",
            [new(ShowWorst, "Show it")]);
    }

    // Whether SQL Server will update it by itself: only with the database's option on and no NORECOMPUTE.
    private static string AutoUpdate(StaleStatistic s) => s switch
    {
        { NoRecompute: true }   => "SQL Server won't update it by itself: NORECOMPUTE is set on it.",
        { AutoUpdateOn: false } => "SQL Server won't update it by itself: AUTO_UPDATE_STATISTICS is off for the database.",
        { AutoUpdateOn: null }  => "Whether SQL Server updates it by itself isn't known: the database's AUTO_UPDATE_STATISTICS couldn't be read.",
        { IsPastThreshold: true } => "SQL Server updates it by itself the next time a query that uses it is compiled.",
        _                       => "SQL Server updates it by itself once it is past that and a query uses it.",
    };
}

/// <summary>Agent Jobs' verdict (#150): failed and long-running jobs, or Agent not running.</summary>
public static class AgentJobsVerdict
{
    /// <summary>Shows only the jobs that failed or run long.</summary>
    public const string NeedsAttention = "needs-attention";

    /// <summary>Selects the job the verdict names.</summary>
    public const string ShowJob = "show-job";

    /// <summary>The job the verdict names: the first failed, as the headline and its colour lead with them, else one running long.</summary>
    public static AgentJob? Subject(AgentJobList list) =>
        list.Jobs.FirstOrDefault(j => j.LastRunFailed) ?? list.Jobs.FirstOrDefault(j => j.IsRunningLong);

    public static PageVerdict From(AgentJobList list)
    {
        var culture = CultureInfo.CurrentCulture;
        if (!list.Available)
            return new PageVerdict(VerdictLevel.Unknown, "Couldn't read the SQL Agent jobs", list.Problem);

        var problem = string.IsNullOrWhiteSpace(list.Problem) ? "" : " " + list.Problem.Trim();
        if (list.Jobs.Count == 0)
            return new PageVerdict(VerdictLevel.Ok, "There are no SQL Agent jobs on this server", problem.Trim());

        var enabled = list.Jobs.Count(j => j.Enabled);
        if (list.Agent == AgentServiceState.Stopped && enabled > 0)
            return new PageVerdict(VerdictLevel.Critical, "SQL Server Agent is stopped: no job runs",
                string.Format(culture, "{0} enabled, none will start until Agent is started again; their next runs show as due.",
                              Sizes.Plural(enabled, "job is", "jobs are")) + problem);

        var failed = list.Jobs.Where(j => j.LastRunFailed).ToList();
        var longOnes = list.Jobs.Where(j => j.IsRunningLong).ToList();
        if (Subject(list) is not { } subject)
        {
            var next = list.Jobs.Where(j => j.Enabled && j.NextRun is not null).MinBy(j => j.NextRun);
            return new PageVerdict(VerdictLevel.Ok, "No job failed its last run, and none is running long",
                string.Format(culture, "{0}, {1} running now{2}.", Sizes.Plural(list.Jobs.Count, "job", "jobs"), list.RunningCount,
                              next is null ? "" : $"; next: {next.Name} at {next.NextRun:yyyy-MM-dd HH:mm} (server time)") + problem);
        }

        string Names(IReadOnlyList<AgentJob> jobs) =>
            string.Join(", ", jobs.Take(2).Select(j => j.Name)) + (jobs.Count > 2 ? string.Format(culture, " and {0:N0} more", jobs.Count - 2) : "");
        var parts = new List<string>();
        if (failed.Count > 0)
            parts.Add(string.Format(culture, "{0} {1} last run: {2}", Sizes.Plural(failed.Count, "job failed", "jobs failed"),
                                    failed.Count == 1 ? "its" : "their", Names(failed)));
        if (longOnes.Count > 0)
            parts.Add(string.Format(culture, "{0} running longer than usual: {1}",
                                    failed.Count > 0 ? Sizes.Plural(longOnes.Count, "is", "are") : Sizes.Plural(longOnes.Count, "job is", "jobs are"),
                                    Names(longOnes)));
        var headline = string.Join("; ", parts);

        var why = subject.IsRunningLong
            ? $"{subject.Name}: {subject.StatusDetail}"
            : $"{subject.Name}: {subject.StatusDetail}" + (string.IsNullOrWhiteSpace(subject.LastMessage) ? "" : " " + subject.LastMessage.Trim());
        return new PageVerdict(failed.Count > 0 ? VerdictLevel.Critical : VerdictLevel.Warning, headline, why + problem,
                               [new(ShowJob, "Show its runs"), new(NeedsAttention, "Only these")]);
    }
}
