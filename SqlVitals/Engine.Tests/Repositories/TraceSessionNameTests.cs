using SqlVitals.Engine.Repositories;
using static SqlVitals.Engine.Repositories.TraceSessionName;

namespace SqlVitals.Engine.Tests.Repositories;

/// <summary>
/// Which event sessions SqlVitals may drop as left behind (#288): its own, from this PC, that no
/// trace uses; never another running copy's, another PC's, or one it didn't name.
/// </summary>
public class TraceSessionNameTests
{
    private const string Base = "SqlVitals_SpTrace";

    private static readonly Owner Mine = new("1a2b3c4d", 18484, 0x6949a1c0);
    private static readonly Owner Other = Mine with { ProcessId = 4120 };

    private static bool Leftover(string name, bool inUse = false, bool running = false) =>
        IsLeftover(name, Base, Mine, _ => inUse, _ => running);

    [Fact]
    public void AName_SaysWhoMadeIt()
    {
        var name = Format(Base, Mine, 3);

        Assert.Equal("SqlVitals_SpTrace_1a2b3c4d_18484_6949a1c0_3", name);
        Assert.Equal(Mine, Parse(name, Base));
    }

    [Fact]
    public void EachTrace_HasItsOwnName_WhateverIsConfigured()
    {
        Assert.NotEqual(New(Base), New(Base));

        var name = New(new string('x', 300));
        Assert.True(name.Length <= 128, name);
        Assert.Equal(Me, Parse(name, new string('x', 300)));
    }

    [Fact]
    public void AnotherCopysSession_IsALeftoverOnlyOnceItsProcessHasGone()
    {
        Assert.True(Leftover(Format(Base, Other, 1), running: false));
        Assert.False(Leftover(Format(Base, Other, 1), running: true));
    }

    [Fact]
    public void ThisCopysSession_IsALeftoverOnlyOnceItsTraceIsOver()
    {
        Assert.False(Leftover(Format(Base, Mine, 1), inUse: true, running: true));
        Assert.True(Leftover(Format(Base, Mine, 1), inUse: false, running: true));

        var name = New(Base);
        Use(name);
        Assert.False(IsLeftover(name, Base));
        Release(name);
        Assert.True(IsLeftover(name, Base));
    }

    [Theory]
    [InlineData("SqlVitals_SpTrace")]                              // before 0.96.1: whose, it doesn't say
    [InlineData("SqlVitals_SpTrace_Mine")]
    [InlineData("SqlVitals_SpTrace_ffffffff_4120_6949a1c0_1")]     // another PC's
    [InlineData("SqlVitals_SpTrace_1a2b3c4d_4120_6949a1c0_1x")]
    [InlineData("SqlVitals_SpTrace_1a2b3c4d_4120_6949a1c0_1] ON SERVER; --")]
    [InlineData("SqlVitals_SpTrace_1a2b3c4d_99999999999_6949a1c0_1")]
    [InlineData("OurTrace_1a2b3c4d_4120_6949a1c0_1")]
    [InlineData("system_health")]
    public void AnyOtherSession_IsLeftAlone(string name) => Assert.False(Leftover(name));

    [Fact]
    public void ARunningProcess_IsKnownByItsIdAndItsStart()
    {
        Assert.True(IsRunning(Me));
        Assert.False(IsRunning(Me with { Started = Me.Started - 86_400 }));   // the id was given to a later process
        Assert.False(IsRunning(Me with { ProcessId = int.MaxValue }));
    }
}
