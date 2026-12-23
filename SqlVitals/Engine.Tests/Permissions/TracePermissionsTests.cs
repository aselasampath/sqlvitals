using SqlVitals.Engine.Permissions;

namespace SqlVitals.Engine.Tests.Permissions;

/// <summary>What a login needs to capture calls (#308), and the GRANT for what it lacks.</summary>
public class TracePermissionsTests
{
    private const int Enterprise = 3, AzureSqlDatabase = 5, ManagedInstance = 8;

    // SQL Server 2022, nothing held.
    private static readonly TracePermissionProbe Bare2022 = new(Enterprise, "app", "app_user", "SalesDb", true, false, false, false, false, false, false, false);

    // SQL Server 2017 and 2019 have none of the narrow names.
    private static readonly TracePermissionProbe Bare2019 = Bare2022 with { CreateAny = null, EnableAny = null, DisableAny = null, DropAny = null, ViewPerformanceState = null };

    private static readonly TracePermissionProbe Narrow = Bare2022 with { CreateAny = true, EnableAny = true, DisableAny = true, DropAny = true, ViewPerformanceState = true };

    private static string[] Grants(TracePermissionProbe probe) =>
        (TracePermissions.Evaluate(probe).GrantScript ?? "").Split(Environment.NewLine).Where(l => l.StartsWith("GRANT", StringComparison.Ordinal)).ToArray();

    [Fact]
    public void ABareLogin_IsAskedForTheNarrowestTheVersionHas()
    {
        Assert.Equal(["GRANT CREATE ANY EVENT SESSION TO [app];", "GRANT ALTER ANY EVENT SESSION ENABLE TO [app];", "GRANT ALTER ANY EVENT SESSION DISABLE TO [app];",
                      "GRANT DROP ANY EVENT SESSION TO [app];", "GRANT VIEW SERVER PERFORMANCE STATE TO [app];"], Grants(Bare2022));
        Assert.Equal(["GRANT ALTER ANY EVENT SESSION TO [app];", "GRANT VIEW SERVER STATE TO [app];"], Grants(Bare2019));
    }

    // Untested there, so the ones known to be enough are asked for, and the narrow ones accepted.
    [Fact]
    public void Azure_IsAskedForTheBroadOnes_AndTheNarrowOnesCount()
    {
        Assert.Equal(["GRANT ALTER ANY EVENT SESSION TO [app];", "GRANT VIEW SERVER STATE TO [app];"], Grants(Bare2022 with { EngineEdition = ManagedInstance }));
        Assert.Equal(["GRANT ALTER ANY DATABASE EVENT SESSION TO [app_user];", "GRANT VIEW DATABASE STATE TO [app_user];"], Grants(Bare2022 with { EngineEdition = AzureSqlDatabase }));
        Assert.DoesNotContain("USE [", TracePermissions.Evaluate(Bare2022 with { EngineEdition = AzureSqlDatabase }).GrantScript);
        Assert.True(TracePermissions.Evaluate(Narrow with { EngineEdition = AzureSqlDatabase }).CanCapture);
        Assert.True(TracePermissions.Evaluate(Narrow with { EngineEdition = ManagedInstance }).CanCapture);
    }

    [Fact]
    public void NarrowOrBroad_EachIsEnough()
    {
        foreach (var probe in new[] { Narrow, Narrow with { ViewPerformanceState = false, ViewState = true }, Narrow with { AlterAny = true, ViewState = true },
                                      Bare2019 with { AlterAny = true, ViewState = true } })
        {
            var report = TracePermissions.Evaluate(probe);
            Assert.True(report.CanCapture, probe.ToString());
            Assert.Null(report.GrantScript);
            Assert.Null(report.Warning);
        }
    }

    public static TheoryData<TracePermissionProbe, string> OneMissing => new()
    {
        { Narrow with { CreateAny = false },            "CREATE ANY EVENT SESSION" },
        { Narrow with { EnableAny = false },            "ALTER ANY EVENT SESSION ENABLE" },
        { Narrow with { DisableAny = false },           "ALTER ANY EVENT SESSION DISABLE" },
        { Narrow with { DropAny = false },              "DROP ANY EVENT SESSION" },
        { Narrow with { ViewPerformanceState = false }, "VIEW SERVER PERFORMANCE STATE" },
    };

    [Theory]
    [MemberData(nameof(OneMissing))]
    public void OneMissing_IsTheOnlyOneNamedAndGranted(TracePermissionProbe probe, string missing)
    {
        var report = TracePermissions.Evaluate(probe);

        Assert.False(report.CanCapture);
        Assert.Equal(missing, Assert.Single(report.Missing).Permission);
        Assert.Equal([$"GRANT {missing} TO [app];"], Grants(probe));
    }

    [Fact]
    public void TheWarning_SaysWhatElseTheScriptAllows()
    {
        var narrow = TracePermissions.Evaluate(Bare2022).Warning;
        Assert.Contains("every event session on the server, not only SqlVitals's", narrow);
        Assert.DoesNotContain("change them", narrow);
        Assert.Contains("or change them", TracePermissions.Evaluate(Bare2019).Warning);
        Assert.Contains("in the database", TracePermissions.Evaluate(Bare2022 with { EngineEdition = AzureSqlDatabase }).Warning);

        var read = TracePermissions.Evaluate(Narrow with { ViewPerformanceState = false }).Warning;
        Assert.DoesNotContain("event session", read);
        Assert.Contains("parameter values", read);
    }

    [Fact]
    public void AName_CantEndItsBrackets_AndAGroupMemberIsToldToGrantToTheGroup()
    {
        var script = TracePermissions.Evaluate(Bare2022 with { Login = "we]ird", LoginIsOwn = false }).GrantScript;

        Assert.Contains("TO [we]]ird];", script);
        Assert.Contains("-- CREATE LOGIN [we]]ird] FROM WINDOWS;", script);
    }

    // The broad one, with one of what it includes denied: a session that couldn't be dropped.
    [Fact]
    public void ADeniedPermission_CountsAsMissing_ThoughTheBroadOneIsHeld()
    {
        foreach (var edition in new[] { Enterprise, AzureSqlDatabase })
        {
            var report = TracePermissions.Evaluate(Narrow with { EngineEdition = edition, AlterAny = true, DropAny = false });
            Assert.StartsWith("DROP ANY", Assert.Single(report.Missing).Permission, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnEntraGroupsMember_OnAzureSqlDatabase_IsToldToGrantToTheGroup() =>
        Assert.Contains("-- CREATE USER [app_user] FROM EXTERNAL PROVIDER;", TracePermissions.Evaluate(Bare2022 with { EngineEdition = AzureSqlDatabase, LoginIsOwn = false }).GrantScript);
}
