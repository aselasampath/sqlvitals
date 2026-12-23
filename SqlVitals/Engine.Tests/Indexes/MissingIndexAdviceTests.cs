using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Engine.Tests.Indexes;

/// <summary>What a missing-index suggestion is worth, and how it compares with the indexes there are (#285).</summary>
public class MissingIndexAdviceTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);

    private static MissingIndex Wanted(string? equality, string? inequality = null, string? included = null, long uses = 1_000,
                                       double cost = 10, double impact = 80, string table = "Orders") =>
        new("Sales", "dbo", table, equality, inequality, included, 1, uses, 0, Now, null, cost, impact, uses * cost * impact / 100, "", "", Now);

    private static ExistingIndex Index(string name, string[] keys, string[]? included = null, int type = 2, bool unique = false,
                                       bool constraint = false, bool filtered = false, bool disabled = false, bool hypothetical = false, string table = "Orders") =>
        new("dbo", table, name, type, unique, constraint, filtered, disabled, hypothetical, keys, included ?? []);

    // A heap's row: the table was read, and has no index.
    private static readonly ExistingIndex Heap = new("dbo", "Orders", null, 0, false, false, false, false, false, [], []);

    private static MissingIndex Compared(MissingIndex suggestion, params ExistingIndex[] existing) =>
        MissingIndexAdvice.Assess([suggestion], [Heap, .. existing])[0];

    // ── Severity and order ────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 5_000_000, "INFO")]          // one use, however expensive
    [InlineData(9, 5_000_000, "INFO")]
    [InlineData(10, 5_000_000, "WARNING")]
    [InlineData(99, 5_000_000, "WARNING")]
    [InlineData(100, 100_000, "CRITICAL")]
    [InlineData(100, 99_999, "WARNING")]
    [InlineData(1_000_000, 9_999, "INFO")]
    public void TheSeverity_NeedsBothTheScoreAndTheUses(long uses, double score, string expected) =>
        Assert.Equal(expected, MissingIndexAdvice.Severity(uses, score));

    [Fact]
    public void OneUseAt90Percent_IsBelowManyAt45()
    {
        var assessed = MissingIndexAdvice.Assess([Wanted("[A]", uses: 1, cost: 50, impact: 90), Wanted("[B]", uses: 1_000_000, cost: 1, impact: 45)], [Heap]);

        Assert.Equal(["INFO", "CRITICAL"], assessed.Select(m => m.Severity));
        Assert.Equal("[B]", IndexHealthVerdict.Top(assessed)!.EqualityColumns);
    }

    // ── Covered ───────────────────────────────────────────────────────────

    [Fact]
    public void AnIndexWithTheKeyAndTheColumns_CoversIt_WhateverTheEqualityOrder()
    {
        var found = Compared(Wanted("[A], [B]", "[C]", "[D]"), Index("IX_BAC", ["B", "A", "C", "X"], ["E", "D"]));

        Assert.Equal((MissingIndexMatch.Covered, "IX_BAC", null, null), (found.Match, found.ExistingIndex, found.KeyColumnsToAdd, found.IncludeColumnsToAdd));
        Assert.Equal("Covered by IX_BAC", found.Comparison);
    }

    [Fact]
    public void AnInequalityColumnBeforeAnEqualityOne_IsNoMatch() =>
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]", "[C]"), Index("IX_CA", ["C", "A"])).Match);

    [Fact]
    public void AnotherColumnBetween_IsNoMatch() =>
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]", "[C]"), Index("IX_AXC", ["A", "X", "C"])).Match);

    [Fact]
    public void TheClusteredIndex_HoldsEveryColumn_SoItsKeyDecides()
    {
        Assert.Equal("PK", Compared(Wanted("[A]", null, "[Anything]"), Index("PK", ["A", "B"], type: 1, unique: true, constraint: true)).ExistingIndex);
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A], [B]"), Index("PK", ["A"], type: 1, unique: true, constraint: true)).Match);
    }

    [Fact]
    public void ANonclusteredIndex_HoldsTheClusteredKeyToo()
    {
        var clustered = Index("PK", ["Id"], type: 1, unique: true, constraint: true);

        Assert.Equal(MissingIndexMatch.Covered, Compared(Wanted("[A]", null, "[Id]"), clustered, Index("IX_A", ["A"])).Match);
        // As a key column after its own, when it isn't unique.
        Assert.Equal(MissingIndexMatch.Covered, Compared(Wanted("[A]", "[Id]"), clustered, Index("IX_A", ["A"])).Match);
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]", "[Id]"), clustered, Index("UX_A", ["A"], unique: true)).Match);
    }

    [Fact]
    public void FilteredDisabledHypotheticalColumnstoreAndHashIndexes_NeverCount()
    {
        ExistingIndex[] unusable =
        [
            Index("IX_Filtered", ["A"], filtered: true), Index("IX_Disabled", ["A"], disabled: true),
            Index("IX_Hypothetical", ["A"], hypothetical: true), Index("CCI", ["A"], type: 5), Index("NCCI", ["A"], type: 6), Index("IX_Hash", ["A"], type: 7),
        ];

        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]"), unusable).Match);
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A], [B]"), unusable).Match);
    }

    // ── Extend ────────────────────────────────────────────────────────────

    [Fact]
    public void LackingOnlyIncludedColumns_ExtendsIt()
    {
        var found = Compared(Wanted("[A]", null, "[D], [E]]x]"), Index("IX_A", ["A", "Z"], ["D"]));

        Assert.Equal((MissingIndexMatch.Extend, "IX_A", null, "[E]]x]"), (found.Match, found.ExistingIndex, found.KeyColumnsToAdd, found.IncludeColumnsToAdd));
        Assert.Equal("Extend IX_A: include [E]]x]", found.Comparison);
    }

    [Fact]
    public void LackingTheRestOfTheKey_ExtendsIt_WithTheKeyColumnsInOrder()
    {
        var found = Compared(Wanted("[A], [B]", "[C]", "[D]"), Index("IX_B", ["B"]));

        Assert.Equal(("[A], [C]", "[D]"), (found.KeyColumnsToAdd, found.IncludeColumnsToAdd));
        Assert.Equal("Extend IX_B: key [A], [C]; include [D]", found.Comparison);
    }

    [Fact]
    public void TheIndexLackingTheFewestColumns_IsNamed() =>
        Assert.Equal("IX_AB", Compared(Wanted("[A], [B]", null, "[D]"), Index("IX_A", ["A"]), Index("IX_AB", ["A", "B"])).ExistingIndex);

    [Fact]
    public void AUniqueIndex_TakesIncludedColumns_ButNotKeyOnes_AndAConstraintNeither()
    {
        Assert.Equal(MissingIndexMatch.Extend, Compared(Wanted("[A]", null, "[D]"), Index("UX_A", ["A"], unique: true)).Match);
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A], [B]"), Index("UX_A", ["A"], unique: true)).Match);
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]", null, "[D]"), Index("UQ_A", ["A"], unique: true, constraint: true)).Match);
    }

    // Code review: a tuning tool's hypothetical clustered index on a heap was taken for the clustered key.
    [Fact]
    public void AHypotheticalClusteredIndex_IsInNoOther()
    {
        var found = Compared(Wanted("[A], [B]"), Index("IX_A", ["A"]), Index("_dta_index_c_", ["B"], type: 1, hypothetical: true));

        Assert.Equal((MissingIndexMatch.Extend, "IX_A", "[B]"), (found.Match, found.ExistingIndex, found.KeyColumnsToAdd));
        Assert.Equal(MissingIndexMatch.Covered, Compared(Wanted("[A], [B]"), Index("IX_A", ["A"]), Index("CX_B", ["B"], type: 1)).Match);
    }

    // ── New and not compared ──────────────────────────────────────────────

    [Fact]
    public void NothingSimilar_IsNew_AndAnotherTablesIndexDoesntCount() =>
        Assert.Equal(MissingIndexMatch.New, Compared(Wanted("[A]"), Index("IX_A", ["A"], table: "Lines"), Index("IX_a", ["a"])).Match);

    [Fact]
    public void WithoutTheIndexes_NothingIsClaimed()
    {
        // Couldn't be read at all, or the login can't see that table's.
        foreach (var existing in new ExistingIndex[]?[] { null, [Index("IX_A", ["A"], table: "Lines")] })
        {
            var found = MissingIndexAdvice.Assess([Wanted("[A]")], existing)[0];
            Assert.Equal((MissingIndexMatch.NotCompared, "Not compared"), (found.Match, found.Comparison));
            Assert.Equal("WARNING", MissingIndexAdvice.Assess([Wanted("[A]", uses: 2_000)], existing)[0].Severity);
        }
    }

    // ── Suggestions that overlap each other ───────────────────────────────

    [Theory]
    [InlineData("[A]", null, "[A]", null, true)]            // only the INCLUDE differs
    [InlineData("[A], [B]", null, "[B]", null, true)]       // (B, A) serves both
    [InlineData("[A]", "[C]", "[A]", null, true)]
    [InlineData("[A], [C]", null, "[A]", "[C]", true)]
    [InlineData("[A]", "[C]", "[A], [B]", null, false)]     // C or B has to follow A
    [InlineData("[A]", null, "[B]", null, false)]
    public void Suggestions_Overlap_WhenOneKeyCouldServeBoth(string equality1, string? inequality1, string equality2, string? inequality2, bool overlap)
    {
        var assessed = MissingIndexAdvice.Assess([Wanted(equality1, inequality1, "[D]"), Wanted(equality2, inequality2, "[E]"),
                                                  Wanted(equality1, inequality1, table: "Lines")], [Heap]);

        Assert.Equal(overlap ? [1, 1, 0] : new[] { 0, 0, 0 }, assessed.Select(m => m.OverlappingOthers));
        Assert.Equal(overlap ? "New · overlaps 1 other suggestion" : "New", assessed[0].Comparison);
    }
}
