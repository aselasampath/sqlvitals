using System.Globalization;

namespace SqlVitals.Engine.ConfigChecks;

// The server's build and its version's support (#290), against the list SqlVitals ships with.
public static partial class ConfigurationChecks
{
    /// <summary>Extended support ending within this many months warns: an upgrade takes that long to plan.</summary>
    public const int SupportWarningMonths = 12;

    private const string AzureUpdates = "Microsoft applies the updates here, and keeps the version supported.";

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static ConfigCheck Build(ServerConfiguration config)
    {
        const string what =
            "Updates fix security holes, wrong results and crashes. SqlVitals never goes online to look: it holds the server to the " +
            "builds it shipped with.";
        const ConfigCheckKind kind = ConfigCheckKind.SqlServerBuild;

        if (config.IsVersionless)
            return NotChecked(kind, AzureUpdates, config.IsAzureSqlDatabase ? CurrentDatabase(config) : ConfigCheck.ServerScope);
        if (!Version.TryParse(config.ProductVersion, out var build))
            return NotChecked(kind, "The server's version couldn't be read.");

        var builds = config.Builds;
        var asOf   = $"newest known to SqlVitals as of {Day(builds.AsOf)}";
        if (builds.Find(build.Major) is not { } version)
            return new ConfigCheck(kind, ConfigCheck.ServerScope, ConfigCheckStatus.NotChecked, config.ProductVersion, "",
                $"SqlVitals's list of builds, from {Day(builds.AsOf)}, doesn't have this version of SQL Server.");

        var branch      = version.BranchOf(build);
        var current     = $"{version.Name}{(string.IsNullOrWhiteSpace(config.UpdateLevel) ? "" : $" {config.UpdateLevel.Trim()}")} ({config.ProductVersion})";
        var recommended = $"{branch.Label} ({branch.Newest})";
        var basis       = $" This server takes {branch.Name}. The {asOf} on that branch is {branch.Label}, build {branch.Newest}" +
                          $"{(branch.Kb is null ? "" : $" ({branch.Kb})")}, released {Day(branch.Released)}.";
        ConfigCheck Result(ConfigCheckStatus status, string why) =>
            new(kind, ConfigCheck.ServerScope, status, current, recommended, what + basis + why, LinkUrl: version.BuildsUrl);

        if (build < branch.Newest)
            return Result(ConfigCheckStatus.Warn, " This server is behind it. Test the update, then install it at a planned time: the service restarts.");
        if (build > branch.Newest)
            return Result(ConfigCheckStatus.Pass, " This server's build is newer than any in the list, so it isn't out of date by it; a newer one still may be out.");
        return builds.IsStale(config.Today)
            ? Result(ConfigCheckStatus.NotChecked, $" This server has it, but the list is {config.Today.DayNumber - builds.AsOf.DayNumber:N0} days old: " +
                                                   "a newer build has probably come out since. See Microsoft's page, or update SqlVitals.")
            : Result(ConfigCheckStatus.Pass, " This server has it.");
    }

    internal static ConfigCheck Support(ServerConfiguration config)
    {
        const string what =
            "In mainstream support Microsoft fixes bugs and security holes; in extended support, security holes only; after it, nothing, " +
            "unless you pay for Extended Security Updates.";
        const ConfigCheckKind kind = ConfigCheckKind.Support;

        if (config.IsVersionless)
            return NotChecked(kind, AzureUpdates, config.IsAzureSqlDatabase ? CurrentDatabase(config) : ConfigCheck.ServerScope);
        if (config.ProductMajorVersion is not { } major)
            return NotChecked(kind, "The server's version couldn't be read.");

        var builds = config.Builds;
        if (builds.Find(major) is not { } version)
            return major < builds.Versions.Min(v => v.Major)
                ? new ConfigCheck(kind, ConfigCheck.ServerScope, ConfigCheckStatus.Warn, "Support has ended", "A supported version",
                    what + $" This version is older than any in SqlVitals's list of {Day(builds.AsOf)}: plan an upgrade.")
                : NotChecked(kind, $"SqlVitals's list of support dates, from {Day(builds.AsOf)}, doesn't have this version of SQL Server.");

        var dates = $" {version.Name}: mainstream support to {Day(version.MainstreamEnd)}, extended support to {Day(version.ExtendedEnd)} " +
                    $"(as SqlVitals knew them on {Day(builds.AsOf)}).";
        var today = config.Today;
        ConfigCheck Result(ConfigCheckStatus status, string current, string why) =>
            new(kind, ConfigCheck.ServerScope, status, current, $"Extended support for at least {SupportWarningMonths} more months", what + dates + why,
                LinkUrl: version.SupportUrl);

        if (today > version.ExtendedEnd)
            return Result(ConfigCheckStatus.Warn, $"Ended on {Day(version.ExtendedEnd)}", " It has ended: a security hole found now stays open. Plan an upgrade.");
        if (today.AddMonths(SupportWarningMonths) >= version.ExtendedEnd)
            return Result(ConfigCheckStatus.Warn, $"Ends on {Day(version.ExtendedEnd)}", " It ends within a year: plan the upgrade now.");
        return Result(ConfigCheckStatus.Pass,
            today <= version.MainstreamEnd ? $"Mainstream to {Day(version.MainstreamEnd)}" : $"Extended to {Day(version.ExtendedEnd)}", "");
    }
}
