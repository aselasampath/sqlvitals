using SqlVitals.Engine.ConfigChecks;

namespace SqlVitals.Engine.Tests.ConfigChecks;

/// <summary>The build and support checks (#290), and the list of builds SqlVitals ships with.</summary>
public sealed class SqlServerBuildsTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 1);

    private static readonly SqlServerBuilds List = new(AsOf,
    [
        new(16, "SQL Server 2022", new(2028, 1, 11), new(2033, 1, 11), "https://builds", "https://support",
        [
            new("security updates only (GDR)", new(16, 0, 0, 0), new(16, 0, 1200, 1), "RTM GDR", new(2026, 11, 10)),
            new("cumulative updates", new(16, 0, 4000, 0), new(16, 0, 4300, 1), "CU25", new(2026, 11, 20), "KB1"),
        ]),
        new(13, "SQL Server 2016", new(2021, 7, 13), new(2026, 7, 14), "https://b13", "https://s13",
            [new("Service Pack 3", new(13, 0, 0, 0), new(13, 0, 6500, 1), "SP3 GDR", new(2026, 7, 14))]),
    ]);

    private static ServerConfiguration Server(string version, DateOnly? today = null, int edition = 3, SqlServerBuilds? list = null, string? level = null) =>
        new(edition, version, null, null, null, null, [new("Sales", 160, false, "CHECKSUM", IsCurrent: true)], null)
        {
            Builds = list ?? List, Today = today ?? AsOf.AddDays(10), UpdateLevel = level,
        };

    private static ConfigCheck Build(string version, DateOnly? today = null, int edition = 3, string? level = null) =>
        ConfigurationChecks.Build(Server(version, today, edition, level: level));

    [Fact]
    public void TheNewestKnownBuild_Passes_WithTheListsDateAndLink()
    {
        var check = Build("16.0.4300.1", level: "CU25");

        Assert.Equal(ConfigCheckStatus.Pass, check.Status);
        Assert.Equal("SQL Server 2022 CU25 (16.0.4300.1)", check.Current);
        Assert.Contains("newest known to SqlVitals as of 2026-12-01", check.Explanation);
        Assert.Equal("https://builds", check.LinkUrl);
        Assert.Null(check.FixScript);
    }

    [Fact]
    public void ABuildBehind_Warns_WithNoScript()
    {
        var check = Build("16.0.4299.9");

        Assert.Equal((ConfigCheckStatus.Warn, "CU25 (16.0.4300.1)"), (check.Status, check.Recommended));
        Assert.Contains("(KB1)", check.Explanation);
        Assert.Null(check.FixScript);
    }

    [Fact]
    public void ABuildNewerThanTheList_IsNewer_NeverOutOfDate()
    {
        // Even when the list is old.
        foreach (var today in new[] { AsOf, AsOf.AddDays(400) })
        {
            var check = Build("16.0.4400.1", today);
            Assert.Equal(ConfigCheckStatus.Pass, check.Status);
            Assert.Contains("newer than any in the list", check.Explanation);
        }
    }

    [Theory]
    [InlineData("16.0.1200.1", ConfigCheckStatus.Pass)]
    [InlineData("16.0.1100.1", ConfigCheckStatus.Warn)]
    public void AServerOnTheGdrBranch_IsHeldToThatBranch(string version, ConfigCheckStatus expected)
    {
        var check = Build(version);

        Assert.Equal((expected, "RTM GDR (16.0.1200.1)"), (check.Status, check.Recommended));
        Assert.DoesNotContain("CU25", check.Explanation);
    }

    [Theory]
    [InlineData(90, ConfigCheckStatus.Pass)]
    [InlineData(91, ConfigCheckStatus.NotChecked)]
    public void OnAListOver90DaysOld_TheNewestKnownBuild_IsNoPlainPass(int age, ConfigCheckStatus expected) =>
        Assert.Equal(expected, Build("16.0.4300.1", AsOf.AddDays(age)).Status);

    [Fact]
    public void AVersionNotInTheList_SaysSo()
    {
        Assert.Equal(ConfigCheckStatus.NotChecked, Build("18.0.100.1").Status);
        Assert.Equal(ConfigCheckStatus.NotChecked, ConfigurationChecks.Support(Server("18.0.100.1")).Status);
        Assert.Equal(ConfigCheckStatus.NotChecked, Build("").Status);
        // Older than every version in it: its support has ended.
        Assert.True(ConfigurationChecks.Support(Server("11.0.7000.1")).IsWarning);
    }

    [Theory]
    [InlineData("2026-07-14", ConfigCheckStatus.Warn, "Ends on 2026-07-14")]     // its last day
    [InlineData("2026-07-15", ConfigCheckStatus.Warn, "Ended on 2026-07-14")]
    [InlineData("2025-07-14", ConfigCheckStatus.Warn, "Ends on 2026-07-14")]     // 12 months before
    [InlineData("2025-07-13", ConfigCheckStatus.Pass, "Extended to 2026-07-14")]
    [InlineData("2021-07-13", ConfigCheckStatus.Pass, "Mainstream to 2021-07-13")]
    public void Support_WarnsFromAYearBeforeItEnds(string today, ConfigCheckStatus status, string current)
    {
        var check = ConfigurationChecks.Support(Server("13.0.6500.1", DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal((status, current), (check.Status, check.Current));
        Assert.Contains("mainstream support to 2021-07-13, extended support to 2026-07-14", check.Explanation);
        Assert.Contains("as SqlVitals knew them on 2026-12-01", check.Explanation);
        Assert.Equal("https://s13", check.LinkUrl);
    }

    [Theory]
    [InlineData(ServerConfiguration.AzureSqlDatabaseEdition)]
    [InlineData(ServerConfiguration.ManagedInstanceEdition)]
    public void OnAzure_MicrosoftAppliesTheUpdates(int edition)
    {
        foreach (var check in new[] { Build("12.0.2000.8", edition: edition), ConfigurationChecks.Support(Server("12.0.2000.8", edition: edition)) })
        {
            Assert.Equal(ConfigCheckStatus.NotChecked, check.Status);
            Assert.Contains("Microsoft applies the updates", check.Explanation);
        }
    }

    // ── The list shipped ──────────────────────────────────────────────────────

    [Fact]
    public void EveryVersionShipped_HasItsSupportDates_LinksAndBranches()
    {
        var known = SqlServerBuilds.Known;

        Assert.True(known.AsOf > new DateOnly(2026, 1, 1));
        Assert.Equal([17, 16, 15, 14, 13, 12], known.Versions.Select(v => v.Major));
        Assert.All(known.Versions, v =>
        {
            Assert.True(v.MainstreamEnd > new DateOnly(2010, 1, 1) && v.ExtendedEnd > v.MainstreamEnd, $"{v.Name}: support dates");
            Assert.All([v.BuildsUrl, v.SupportUrl], url => Assert.Matches(@"^https://(learn|support)\.microsoft\.com/.+", url));
            Assert.NotEmpty(v.Branches);
            // In order, each on its own version, and a branch's newest build before the next branch starts.
            for (int i = 0; i < v.Branches.Count; i++)
            {
                var b = v.Branches[i];
                Assert.False(string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Label), $"{v.Name}: a branch without a name");
                Assert.Equal(v.Major, b.Newest.Major);
                Assert.True(b.From < b.Newest && b.Released <= known.AsOf && b.Released.Year > 2000, $"{v.Name}: {b.Name}");
                Assert.Same(b, v.BranchOf(b.Newest));
                Assert.True(i == 0 || v.Branches[i - 1].Newest < b.From, $"{v.Name}: branches overlap");
            }
        });
    }
}
