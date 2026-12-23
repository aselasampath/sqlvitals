using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlVitals.Engine.ConfigChecks;

/// <summary>One line of updates a version has (#290): a server stays on the one it is on.</summary>
/// <param name="From">The first build that is on this branch: the branch with the highest one not above the server's build is the server's.</param>
/// <param name="Newest">The newest build Microsoft had published on the list's date.</param>
/// <param name="Label">What that build is: "CU28 + GDR".</param>
public sealed record SqlServerBranch(string Name, Version From, Version Newest, string Label, DateOnly Released, string? Kb = null);

/// <summary>A version of SQL Server: its branches and when its support ends (#290).</summary>
public sealed record SqlServerVersionInfo(
    int Major, string Name, DateOnly MainstreamEnd, DateOnly ExtendedEnd, string BuildsUrl, string SupportUrl,
    IReadOnlyList<SqlServerBranch> Branches)
{
    /// <summary>The branch a build is on: cumulative updates, or security updates only (GDR).</summary>
    public SqlServerBranch BranchOf(Version build) =>
        Branches.Where(b => b.From <= build).MaxBy(b => b.From) ?? Branches.MinBy(b => b.From)!;
}

/// <summary>
/// The builds and support dates SqlVitals knows (#290), from Data/SqlServerBuilds.json, which ships
/// with the app: it makes no calls to the internet, so the list is as old as <see cref="AsOf"/> says.
/// </summary>
public sealed record SqlServerBuilds(DateOnly AsOf, IReadOnlyList<SqlServerVersionInfo> Versions)
{
    /// <summary>A list older than this can't say a server is up to date.</summary>
    public const int StaleAfterDays = 90;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling      = JsonUnmappedMemberHandling.Skip,
    };

    private static readonly Lazy<SqlServerBuilds> Shipped = new(() =>
    {
        const string name = "SqlVitals.Engine.Data.SqlServerBuilds.json";
        using var stream = typeof(SqlServerBuilds).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"{name} isn't embedded.");
        return JsonSerializer.Deserialize<SqlServerBuilds>(stream, Options)
               ?? throw new InvalidOperationException($"{name} is empty.");
    });

    /// <summary>The list this version of SqlVitals ships with.</summary>
    public static SqlServerBuilds Known => Shipped.Value;

    public SqlServerVersionInfo? Find(int major) => Versions.FirstOrDefault(v => v.Major == major);

    public bool IsStale(DateOnly today) => today.DayNumber - AsOf.DayNumber > StaleAfterDays;
}
