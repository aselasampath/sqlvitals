using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Tests.ConfigChecks;

/// <summary>
/// The checks each read on its own: damaged pages and the last clean CHECKDB (#289), autogrowth
/// (#294), log fragments (#295) and constraints that aren't trusted (#293).
/// </summary>
public sealed class DatabaseChecksTests
{
    private static readonly DateTime Seen = new(2026, 12, 20, 4, 11, 0);

    private static ServerConfiguration Server(int edition = 3) =>
        new(edition, "16.0.4135.4", null, null, null, null, [new("Sales", 160, false, "CHECKSUM", IsCurrent: true)], null);

    private static ServerConfiguration Azure() => Server(ServerConfiguration.AzureSqlDatabaseEdition);

    private static T InCulture<T>(Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        try { return action(); }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    private static void Parses(string? script)
    {
        Assert.NotNull(script);
        new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(script!), out var errors);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => $"{e.Line}: {e.Message}")) + "\n" + script);
    }

    // The statements left once the comments are gone: what running the script would do.
    private static string Runs(string script) =>
        string.Join("\n", script.Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal) && l.Trim().Length > 0));

    // ── Damaged pages (#289) ──────────────────────────────────────────────────

    private static SuspectPage Page(int type, string database = "Sales", long page = 12_345, int count = 1, DateTime? at = null) =>
        new(database, 1, "Sales_Data", page, type, count, at ?? Seen);

    private static List<ConfigCheck> Pages(params SuspectPage[] rows) => InCulture(() =>
        ConfigurationChecks.DamagedPages(Server() with { SuspectPages = new(rows) }).ToList());

    [Theory]
    [InlineData(1, true)]    // 823 or 824
    [InlineData(2, true)]    // bad checksum
    [InlineData(3, true)]    // torn page
    [InlineData(4, false)]   // restored
    [InlineData(5, false)]   // repaired
    [InlineData(7, false)]   // deallocated by DBCC
    [InlineData(99, true)]   // one SqlVitals doesn't know isn't passed over
    public void EachEventType_IsDamage_OrPutRight(int type, bool damaged)
    {
        var check = Assert.Single(Pages(Page(type)));

        Assert.Equal(damaged ? ConfigCheckStatus.Warn : ConfigCheckStatus.Pass, check.Status);
        Assert.Equal(damaged ? "Sales" : ConfigCheck.ServerScope, check.Scope);
    }

    [Fact]
    public void APagesNewestRow_SaysWhetherItIsStillDamaged()
    {
        // Damaged, then restored; and one restored, then damaged again.
        Assert.False(Assert.Single(Pages(Page(2), Page(4, at: Seen.AddHours(1)))).IsWarning);
        Assert.True(Assert.Single(Pages(Page(4), Page(2, at: Seen.AddHours(1)))).IsWarning);
        // In the same instant, put right wins; another page of the same number elsewhere is its own.
        Assert.False(Assert.Single(Pages(Page(2), Page(5))).IsWarning);
        Assert.Equal("HR", Assert.Single(Pages(Page(4), Page(1, database: "HR"))).Scope);
    }

    [Fact]
    public void DamagedPages_ListTheFilePageErrorCountAndTime_BackupsFirst_NeverRepair()
    {
        var check = Assert.Single(Pages(Page(2, count: 3), Page(1, page: 9)));

        Assert.Equal("2 damaged pages", check.Current);
        Assert.Contains("file 1 (Sales_Data) page 12,345, bad checksum, met 3 times, last on 2026-12-20 04:11", check.Explanation);
        Assert.Contains("page 9, 823 or 824 error, met once", check.Explanation);
        Assert.Contains("Check your backups first", check.Explanation);
        Assert.Contains("Don't start with REPAIR_ALLOW_DATA_LOSS", check.Explanation);
        Assert.DoesNotContain("REPAIR", check.FixScript);
        Assert.Contains("DBCC CHECKDB ([Sales])", check.FixScript);
        Parses(check.FixScript);
    }

    [Fact]
    public void ManyDamagedPages_AreCountedPastTheListed()
    {
        var rows = Enumerable.Range(1, ConfigurationChecks.MaxPagesListed + 5).Select(i => Page(1, page: i)).ToArray();

        Assert.Contains("; and 5 more", Assert.Single(Pages(rows)).Explanation);
    }

    [Fact]
    public void DamagedPages_WithoutMsdb_OrOnAzure_AreNotChecked_NeverPassing()
    {
        var denied = Assert.Single(ConfigurationChecks.DamagedPages(
            Server() with { SuspectPages = new(null, ConfigurationRepository.SuspectPagesPermission) }));
        var azure = Assert.Single(ConfigurationChecks.DamagedPages(Azure()));

        Assert.Equal((ConfigCheckStatus.NotChecked, ConfigCheckStatus.NotChecked), (denied.Status, azure.Status));
        Assert.Contains("suspect_pages", denied.Explanation);
        Assert.Contains("Microsoft", azure.Explanation);
    }

    // ── The last clean CHECKDB (#289) ─────────────────────────────────────────

    private static DatabaseIntegrity Checked(string name, int days, bool readOnly = false, bool replica = false) =>
        new(name, Seen.AddDays(-days), days, readOnly, replica);

    private static DatabaseIntegrity Never(string name) => new(name, new DateTime(1900, 1, 1), 46_000);

    private static List<ConfigCheck> CheckDb(int limit, params DatabaseIntegrity[] databases) =>
        ConfigurationChecks.LastCheckDb(Server() with
        {
            Integrity = new(databases), Limits = ConfigCheckLimits.Default with { CheckDbMaxDays = limit },
        }).ToList();

    [Fact]
    public void NeverChecked_AndTooOld_WarnEach_TheRestInOneRow()
    {
        var checks = CheckDb(14, Never("New"), Checked("Old", 14), Checked("Fresh", 13), Checked("Today", 0));

        Assert.Equal(["New", "Old"], checks.Where(c => c.IsWarning).Select(c => c.Scope));
        Assert.Equal("Never", checks[0].Current);
        Assert.Contains("never passed one", checks[0].Explanation);
        Assert.Equal("2026-12-06 04:11 (14 days ago)", checks[1].Current);
        Assert.Equal("Within 14 days", checks[1].Recommended);
        Assert.Contains("TempDB", checks[1].FixScript);
        Assert.Contains("I/O", checks[1].FixScript);
        Parses(checks[1].FixScript);
        var pass = Assert.Single(checks, c => c.Status == ConfigCheckStatus.Pass);
        Assert.Equal("Oldest: Fresh, 13 days ago", pass.Current);
    }

    [Fact]
    public void TheLimit_IsTheUsers()
    {
        Assert.True(Assert.Single(CheckDb(7, Checked("Sales", 8))).IsWarning);
        Assert.False(Assert.Single(CheckDb(30, Checked("Sales", 8))).IsWarning);
    }

    [Fact]
    public void AReplica_IsToldAnotherReplicasCheckDoesntCount()
    {
        Assert.Contains("doesn't count for this one", Assert.Single(CheckDb(14, Checked("Sales", 20, replica: true))).Explanation);
        Assert.Contains("another replica doesn't count here", Assert.Single(CheckDb(14, Checked("Sales", 2, replica: true))).Explanation);
        Assert.DoesNotContain("replica", Assert.Single(CheckDb(14, Checked("Sales", 20))).Explanation);
    }

    [Fact]
    public void ADateThatCantBeRead_OrRecorded_IsNotChecked()
    {
        var checks = CheckDb(14, new DatabaseIntegrity("Closed", null, 0), Checked("Archive", 400, readOnly: true));

        Assert.All(checks, c => Assert.Equal(ConfigCheckStatus.NotChecked, c.Status));
        Assert.Contains("Read-only", checks.Single(c => c.Scope == "Archive").Explanation);
        Assert.Contains("couldn't be read", checks.Single(c => c.Scope == "Closed").Explanation);
    }

    [Fact]
    public void AVersionWithoutTheProperty_AndAzure_AreNotChecked()
    {
        var old = Assert.Single(ConfigurationChecks.LastCheckDb(Server() with { Integrity = new(null, "It needs SQL Server 2016 Service Pack 2 or later.") }));

        Assert.Equal(ConfigCheckStatus.NotChecked, old.Status);
        Assert.Contains("2016 Service Pack 2", old.Explanation);
        Assert.Contains("Microsoft", Assert.Single(ConfigurationChecks.LastCheckDb(Azure())).Explanation);
    }

    // ── Autogrowth (#294) ─────────────────────────────────────────────────────

    private static DatabaseFileGrowth File(string db, string? name, long sizeMb, long percent = 10, bool log = false) =>
        new(db, name, log, sizeMb, IsPercentGrowth: true, percent);

    private static DatabaseFileGrowth Fixed(string db, string name, long sizeMb, long pages) => new(db, name, false, sizeMb, false, pages);

    private static List<ConfigCheck> Growth(params DatabaseFileGrowth[] files) => InCulture(() =>
        ConfigurationChecks.Autogrowth(Server() with { FileGrowth = new(files) }).ToList());

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    public void AFileOf1GbOrMore_GrowingByAPercentage_Warns(long sizeMb, bool warns)
    {
        var check = Assert.Single(Growth(File("Sales", "Sales_Data", sizeMb)));

        Assert.Equal(warns, check.IsWarning);
        // The small one is mentioned.
        if (!warns)
            Assert.Contains("1 file under 1 GB also grows by a percentage", check.Explanation);
    }

    [Fact]
    public void SeveralFilesOfADatabase_AreOneRow_TheBiggestStepFirst_WithAFixedStepForEach()
    {
        var checks = Growth(File("Sales", "Sales_Data", 1024 * 1024), File("Sales", "Sales_log", 20 * 1024, 25, log: true),
                            File("Sales", "Small", 100), Fixed("HR", "HR", 50_000, 8192), Fixed("Off", "Off", 50_000, 0));

        var warning = Assert.Single(checks, c => c.IsWarning);
        Assert.Equal("Sales", warning.Scope);
        Assert.StartsWith("Sales_Data grows by 10%, next 102.4 GB", warning.Current);
        Assert.EndsWith("(+1 more)", warning.Current);
        Assert.Contains("log file Sales_log", warning.Explanation);
        Assert.Contains("Sales.Small", warning.Explanation);
        var runs = Runs(warning.FixScript!);
        Assert.Contains("ALTER DATABASE [Sales] MODIFY FILE (NAME = N'Sales_Data', FILEGROWTH = 1024MB);", runs);
        Assert.Contains("ALTER DATABASE [Sales] MODIFY FILE (NAME = N'Sales_log', FILEGROWTH = 512MB);", runs);
        Assert.DoesNotContain("Small", runs);
        Assert.DoesNotContain(" SIZE", runs);   // nothing is resized
        Parses(warning.FixScript);
        // The two others, growth off included, in one row.
        Assert.Equal(ConfigCheckStatus.Pass, Assert.Single(checks, c => c != warning).Status);
    }

    [Theory]
    [InlineData(1_024, false, 256)]
    [InlineData(10_240, false, 512)]
    [InlineData(102_400, false, 1024)]
    [InlineData(102_400, true, 512)]
    public void TheStep_IsSizedToTheFile_ALogsAtMost512(long sizeMb, bool log, int expected) =>
        Assert.Equal(expected, ConfigurationChecks.RecommendedGrowthMb(sizeMb, log));

    [Fact]
    public void NamesInTheGrowthScript_AreQuoted()
    {
        var check = Assert.Single(Growth(File("o'x]y", "a'b\n; DROP TABLE t", 5_000)));

        Assert.Contains("ALTER DATABASE [o'x]]y] MODIFY FILE (NAME = N'a''b", check.FixScript);
        Parses(check.FixScript);
        var parsed = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(check.FixScript!), out _);
        Assert.IsType<AlterDatabaseModifyFileStatement>(Assert.Single(parsed.Batches.SelectMany(b => b.Statements)));
    }

    [Fact]
    public void FilesTheLoginCantSee_AreNotChecked_AndNamed()
    {
        var checks = Growth(Fixed("Sales", "Sales", 10, 8192), new DatabaseFileGrowth("Hidden", null, false, 0, false, 0));

        var hidden = Assert.Single(checks, c => c.Status == ConfigCheckStatus.NotChecked);
        Assert.Contains("VIEW ANY DEFINITION", hidden.Explanation);
        Assert.Contains("Hidden", hidden.Explanation);
        Assert.Contains("Azure SQL Database manages", Assert.Single(ConfigurationChecks.Autogrowth(Azure())).Explanation);
    }

    [Theory]
    [InlineData("Sales", "ROWS", 2048, "10%", true)]
    [InlineData("Sales", "LOG", 2048, "10%", true)]
    [InlineData("Sales", "ROWS", 1000, "10%", false)]
    [InlineData("Sales", "ROWS", 2048, "512 MB", false)]
    [InlineData("Sales", "ROWS", 2048, "0%", false)]
    [InlineData("Sales", "FILESTREAM", 2048, "10%", false)]
    [InlineData("tempdb", "ROWS", 2048, "10%", false)]
    public void TheDbStoragePage_MarksTheSameFiles(string db, string type, int sizeMb, string growth, bool marked)
    {
        var file = new DatabaseFile(db, "ONLINE", "FULL", 160, "", false, true, true, true, false, false, type, "f", "f.mdf", sizeMb, 1, 1, -1, growth);

        Assert.Equal(marked, DatabaseFileGrowth.NeedsFixed(file));
    }

    // ── Log fragments (#295) ──────────────────────────────────────────────────

    private static LogFragmentation Log(string db, long? fragments, double mb = 20_000, string recovery = "FULL", string? problem = null) =>
        new(db, fragments, mb, recovery, db + "_log", problem);

    private static List<ConfigCheck> Logs(params LogFragmentation[] logs) => InCulture(() =>
        ConfigurationChecks.LogFragments(Server() with { Logs = new(logs) }).ToList());

    [Theory]
    [InlineData(999, false)]
    [InlineData(1000, true)]
    [InlineData(1001, true)]
    public void FragmentsAtTheLimit_Warn(long fragments, bool warns) => Assert.Equal(warns, Assert.Single(Logs(Log("Sales", fragments))).IsWarning);

    [Fact]
    public void ADatabaseThatCantBeRead_IsNotChecked_AndTheOthersStillAre()
    {
        var checks = Logs(Log("Sales", 5_000), Log("HR", 12), Log("Stock", 40), Log("Off", null, problem: "The database isn't online (offline)."));

        Assert.Equal(("Sales", "5,000 in a 19.5 GB log"), checks.Where(c => c.IsWarning).Select(c => (c.Scope, c.Current)).Single());
        Assert.Equal("Most: Stock, 40", checks.Single(c => c.Status == ConfigCheckStatus.Pass).Current);
        var off = checks.Single(c => c.Status == ConfigCheckStatus.NotChecked);
        Assert.Equal(("Off", "The database isn't online (offline). Off."), (off.Scope, off.Explanation));
    }

    [Fact]
    public void TheLogScript_RunsNothing_AndSaysTheOrder()
    {
        var script = Assert.Single(Logs(Log("Sales", 5_000))).FixScript!;

        Assert.Equal("", Runs(script));
        Assert.Contains("Autogrowth", script);
        Assert.Contains("quiet time", script);
        Assert.Contains("repeat 1 and 2", script);
        Assert.Contains("-- BACKUP LOG [Sales]", script);
        Assert.Contains("SIZE = 8192MB", script);
        Assert.Contains("SIZE = 16384MB", script);
        Assert.Contains("SIZE = 20000MB", script);
        // Uncommented, the statements are valid.
        Parses(string.Join("\n", script.Split('\n').Select(l => l[3..]).Where(l => l.EndsWith(';'))));
        Assert.Contains("-- CHECKPOINT;", Assert.Single(Logs(Log("Sales", 5_000, recovery: "SIMPLE"))).FixScript);
    }

    [Theory]
    [InlineData(0.4, new long[] { 1 })]
    [InlineData(8_192, new long[] { 8_192 })]
    [InlineData(10_000, new long[] { 8_192, 10_000 })]
    public void TheLogGrowsBack_InStepsOf8Gb(double mb, long[] expected) => Assert.Equal(expected, ConfigurationChecks.LogSteps(mb));

    [Fact]
    public void AVeryLargeLog_GrowsBackInAtMost16Steps()
    {
        var steps = ConfigurationChecks.LogSteps(1024 * 1024);

        Assert.True(steps.Count <= 16, $"{steps.Count}");
        Assert.Equal(1024 * 1024, steps[^1]);
    }

    [Fact]
    public void LogFragments_WithoutPermission_OrOnAzure_SayWhy()
    {
        var denied = Assert.Single(ConfigurationChecks.LogFragments(Server() with { Logs = new(null, ConfigurationRepository.LogFragmentsPermission) }));

        Assert.Equal(ConfigCheckStatus.NotChecked, denied.Status);
        Assert.Contains("VIEW SERVER STATE", denied.Explanation);
        Assert.Contains("Azure SQL Database manages", Assert.Single(ConfigurationChecks.LogFragments(Azure())).Explanation);
    }

    // ── Constraints (#293) ────────────────────────────────────────────────────

    private static readonly ConstraintProblem Key = new("FK_Lines_Orders", "dbo", "Lines", false, true, "dbo", "Orders",
                                                        [("OrderId", "Id"), ("Region", "Region")], null);
    private static readonly ConstraintProblem Rule = new("CK_Qty", "dbo", "Lines", true, false, null, null, [], "([Qty]>(0))");

    private static ConstraintState State(int untrustedKeys = 0, int disabledChecks = 0, int replication = 0, bool seesAll = true,
                                         params ConstraintProblem[] problems) =>
        new(12, 5, untrustedKeys, 0, 0, disabledChecks, replication, seesAll, problems);

    private static ConfigCheck Constraints(ConstraintState state, ServerConfiguration? server = null) => InCulture(() =>
        ConfigurationChecks.Constraints((server ?? Server()) with { Constraints = new(state) }));

    [Fact]
    public void AllTrusted_Passes_ForThisDatabaseOnly()
    {
        var check = Constraints(State());

        Assert.Equal((ConfigCheckStatus.Pass, "Sales", "12 foreign keys and 5 check constraints"), (check.Status, check.Scope, check.Current));
        Assert.Contains("covers Sales only", check.Explanation);
    }

    [Fact]
    public void NotTrusted_AndDisabled_AreToldApart_AndTheDisabledOneIsScriptedCommentedOut()
    {
        var check = Constraints(State(untrustedKeys: 1, disabledChecks: 1, problems: [Key, Rule]));

        Assert.True(check.IsWarning);
        Assert.Equal("1 foreign key not trusted, 1 check constraint disabled", check.Current);
        Assert.Contains("Not trusted: FK_Lines_Orders on dbo.Lines.", check.Explanation);
        Assert.Contains("Disabled: CK_Qty on dbo.Lines.", check.Explanation);
        var runs = Runs(check.FixScript!);
        Assert.Contains("ALTER TABLE [dbo].[Lines] WITH CHECK CHECK CONSTRAINT [FK_Lines_Orders];", runs);
        Assert.DoesNotContain("CK_Qty", runs);
        Assert.Contains("-- ALTER TABLE [dbo].[Lines] WITH CHECK CHECK CONSTRAINT [CK_Qty];", check.FixScript);
        Assert.Contains("-- SELECT * FROM [dbo].[Lines] WHERE NOT ([Qty]>(0));", check.FixScript);
        Assert.Contains("error 547", check.FixScript);
        Parses(check.FixScript);
    }

    [Fact]
    public void AMultiColumnKeysRows_MatchOnEveryColumn_AndANullIsIgnored()
    {
        var sql = ConfigurationChecks.BreakingRows(Key, "[dbo].[Lines]");

        Assert.Contains("c.[OrderId] IS NOT NULL AND c.[Region] IS NOT NULL", sql);
        Assert.Contains("p.[Id] = c.[OrderId] AND p.[Region] = c.[Region]", sql);
        Parses(sql);
    }

    [Fact]
    public void NamesInTheConstraintScript_AreQuoted_AndCantEndAComment()
    {
        var odd = new ConstraintProblem("FK]\nDROP TABLE t", "my schema", "T]able", false, true, "s", "P", [("a]b", "c d")], null);
        var script = Constraints(State(untrustedKeys: 1, problems: odd)).FixScript!;

        Parses(script);
        Assert.Contains("[my schema].[T]]able]", script);
        var parsed = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(script), out _);
        Assert.Equal(["UseStatement", "SelectStatement", "AlterTableConstraintModificationStatement"],
                     parsed.Batches.SelectMany(b => b.Statements).Select(s => s.GetType().Name));
    }

    // A query that finds nothing would read as clean data: with the rule or the other table hidden, there is none.
    [Fact]
    public void ARuleTheLoginCantSee_IsSaidToBeUnread_NotFakedWithAnEmptyQuery()
    {
        var script = Constraints(State(untrustedKeys: 2, problems:
        [
            Key with { ReferencedSchema = null, ReferencedTable = null, Columns = [("OrderId", "")] },
            Rule with { IsDisabled = false, Definition = null },
        ])).FixScript!;

        Parses(script);
        Assert.DoesNotContain("SELECT *", script, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT c.*", script, StringComparison.Ordinal);
        Assert.Contains("can't see the table this key points at", script, StringComparison.Ordinal);
        Assert.Contains("can't see the constraint's rule", script, StringComparison.Ordinal);
        Assert.Contains("CHECK CONSTRAINT [FK_Lines_Orders];", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ALogOfTwoFiles_IsGrownBackToItsFirstFilesSize_NotTheWholeLogs()
    {
        var script = ConfigurationChecks.LogScript(Log("Sales", 5000, mb: 40_000) with { LogFile = "Sales_log", LogFiles = 2, LogFileMb = 10_000 });

        Parses(script);
        Assert.Contains("This log has 2 files", script, StringComparison.Ordinal);
        Assert.Contains("SIZE = 10000MB", script, StringComparison.Ordinal);
        Assert.DoesNotContain("40000MB", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, "12.0.6449.1", false)]
    [InlineData(3, "13.0.4001.0", false)]   // 2016 SP1
    [InlineData(3, "13.0.5026.0", true)]
    [InlineData(3, "16.0.1000.6", true)]
    [InlineData(8, "12.0.2000.8", true)]    // Managed Instance
    [InlineData(3, null, true)]
    public void TheLogsAndLastCheck_AreReadFromSql2016Sp2(int edition, string? version, bool has) =>
        Assert.Equal(has, SqlVitals.Engine.Repositories.ConfigurationRepository.HasSql2016Sp2(edition, version));

    [Fact]
    public void NotForReplication_IsExplained_NotWarnedAbout()
    {
        var check = Constraints(State(replication: 2));

        Assert.Equal(ConfigCheckStatus.Pass, check.Status);
        Assert.Contains("2 constraints marked NOT FOR REPLICATION aren't trusted either", check.Explanation);
    }

    [Fact]
    public void ConstraintsTheLoginCantSee_AreSaidToBeMissing_AndTheRestIsNoPass()
    {
        var check = Constraints(State(seesAll: false));

        Assert.Equal(ConfigCheckStatus.NotChecked, check.Status);
        Assert.Contains("can't see every table", check.Explanation);
        Assert.True(Constraints(State(untrustedKeys: 1, seesAll: false, problems: Key)).IsWarning);
    }

    [Fact]
    public void MoreConstraintsThanNamed_AreCounted()
    {
        var check = Constraints(State(untrustedKeys: 300, problems: [.. Enumerable.Range(1, 200).Select(i => Key with { Name = $"FK{i}" })]));

        Assert.Contains("and 290 more", check.Explanation);
        Assert.Contains("100 more aren't in this script", check.FixScript);
    }

    [Fact]
    public void OnAzure_TheConstraintScriptHasNoUse()
    {
        var script = Constraints(State(untrustedKeys: 1, problems: Key), Azure()).FixScript!;

        Assert.DoesNotContain("USE [", script);
        Assert.Contains("USE [Sales];", Constraints(State(untrustedKeys: 1, problems: Key)).FixScript);
    }

    // ── The limits ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("7", "500", 7, 500)]
    [InlineData(" 30 ", "2,000", 30, 2000)]
    [InlineData("0", "500", null, null)]
    [InlineData("401", "500", null, null)]
    [InlineData("7", "49", null, null)]
    [InlineData("a week", "500", null, null)]
    [InlineData("7", "", null, null)]
    public void TheLimits_AreWholeNumbersInRange(string days, string fragments, int? expectedDays, int? expectedFragments)
    {
        var (ok, limits, error) = InCulture(() => (ConfigCheckLimits.TryParse(days, fragments, out var l, out var e), l, e));

        Assert.Equal(expectedDays is not null, ok);
        Assert.Equal((expectedDays, expectedFragments), (limits?.CheckDbMaxDays, limits?.LogFragments));
        Assert.Equal(ok, error.Length == 0);
    }

    [Fact]
    public void SavedLimitsOutOfRange_TakeTheDefaults()
    {
        Assert.Equal(ConfigCheckLimits.Default, ConfigCheckLimits.Normalize(0, 1));
        Assert.Equal(new ConfigCheckLimits(3, 200), ConfigCheckLimits.Normalize(3, 200));
    }

    [Fact]
    public void TheLimits_TheList_AndTheDay_AreInTheCachesValidator()
    {
        var builds = SqlServerBuilds.Known;
        var day    = new DateOnly(2026, 12, 23);
        var state  = ConfigurationRepository.LocalState(ConfigCheckLimits.Default, builds, day);

        Assert.All([ConfigurationRepository.LocalState(new(7, 1000), builds, day),
                    ConfigurationRepository.LocalState(new(14, 500), builds, day),
                    ConfigurationRepository.LocalState(ConfigCheckLimits.Default, builds with { AsOf = day }, day),
                    ConfigurationRepository.LocalState(ConfigCheckLimits.Default, builds, day.AddDays(1))],
                   other => Assert.NotEqual(state, other));
    }
}
