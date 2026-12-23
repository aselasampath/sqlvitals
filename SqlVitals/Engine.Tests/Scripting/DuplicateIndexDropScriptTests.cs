using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Tests.Scripting;

public class DuplicateIndexDropScriptTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);

    private static DuplicateIndex Row(string name, IndexRedundancy redundancy = IndexRedundancy.Duplicate, bool canDrop = true, string keep = "IX_Keep", string db = "Sales") =>
        new(db, "dbo", "Orders", name, redundancy, keep, "Keep it.", "[Customer], [Date] DESC", "[Total]", "([Open]=(1))", 2048, 5, 1234,
            "[Customer], [Date] DESC", null, 1024, 9, 1234, canDrop, Now);

    // The lines that would run: neither comments nor the header.
    private static string[] Live(string script) => script[(script.IndexOf("*/", StringComparison.Ordinal) + 2)..]
        .Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)).ToArray();

    [Fact]
    public void AnExactDuplicate_IsDropped_WhileTheOneToKeepExists() =>
        Assert.Equal(
            ["USE [Sales];", "GO",
             "IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[Orders]') AND name = N'IX_A' AND is_disabled = 0)",
             "   AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[Orders]') AND name = N'IX_Keep' AND is_disabled = 0)",
             "    DROP INDEX [IX_A] ON [dbo].[Orders];", "GO"],
            Live(DuplicateIndexDropScript.Build([Row("IX_A")], Now)));

    [Fact]
    public void OverlappingAndUniqueOnes_AreCommentedOut_WithTheirColumns()
    {
        var script = DuplicateIndexDropScript.Build([Row("IX_A", IndexRedundancy.Overlapping, canDrop: false), Row("UX_B", canDrop: false)], Now);

        Assert.Equal(["USE [Sales];", "GO", "GO"], Live(script));
        Assert.Contains("-- [dbo].[Orders].[IX_A]: ([Customer], [Date] DESC) INCLUDE ([Total]) WHERE ([Open]=(1))", script);
        Assert.Contains("-- Overlaps [IX_Keep]: ([Customer], [Date] DESC) WHERE ([Open]=(1))", script);
        Assert.Contains("-- FOR REVIEW: not an exact duplicate.", script);
        Assert.Contains("-- SKIPPED: it enforces uniqueness.", script);
        Assert.Contains("--     DROP INDEX [IX_A] ON [dbo].[Orders];", script);
        Assert.Contains("2, 0 of them dropped, the others commented out", script);
    }

    [Fact]
    public void ItWarnsAboutIndexHints() =>
        Assert.Contains("name an index in a hint (WITH (INDEX(...))) fail once", DuplicateIndexDropScript.Build([Row("IX_A")], Now));

    [Fact]
    public void ANameCantEndItsCommentOrItsString()
    {
        var script = DuplicateIndexDropScript.Build([Row("IX_a]b'c\r\nDROP TABLE dbo.Orders", keep: "K\nGO")], Now);

        Assert.Contains("DROP INDEX [IX_a]]b'c", script);
        Assert.Contains("name = N'IX_a]b''c", script);
        Assert.DoesNotContain("\nDROP TABLE dbo.Orders:", script);
        Assert.Contains("-- Duplicate of [K GO]", script);
    }

    [Fact]
    public void NothingToDrop_SaysSo() => Assert.Contains("-- No duplicate indexes to drop.", DuplicateIndexDropScript.Build([], Now));
}
