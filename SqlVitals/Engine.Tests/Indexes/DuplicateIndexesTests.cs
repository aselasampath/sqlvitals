using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;

namespace SqlVitals.Engine.Tests.Indexes;

/// <summary>Which indexes duplicate or overlap each other, and which one stays (#292).</summary>
public class DuplicateIndexesTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);

    // Keys as "A, B DESC".
    private static ComparedIndex Index(string name, string keys, string? include = null, bool unique = false, bool pk = false, bool constraint = false,
                                       bool clustered = false, string? filter = null, string storage = "1|0|0", long reads = 0, long sizeKb = 1024,
                                       string table = "Orders")
    {
        var parts = keys.Split(", ");
        return new ComparedIndex(
            new ExistingIndex("dbo", table, name, clustered ? 1 : 2, unique || pk || constraint, pk || constraint, filter is not null, false, false,
                              parts.Select(p => p.Replace(" DESC", "")).ToList(), include?.Split(", ") ?? []),
            parts.Where(p => p.EndsWith(" DESC", StringComparison.Ordinal)).Select(p => p.Replace(" DESC", "")).ToHashSet(),
            pk, filter, storage, sizeKb, reads, 500);
    }

    private static readonly ComparedIndex Pk = Index("PK_Orders", "Id", pk: true, clustered: true);

    private static IReadOnlyList<DuplicateIndex> Find(params ComparedIndex[] indexes) => DuplicateIndexes.Find("Sales", indexes, Now);

    private static (string, IndexRedundancy, string, bool)[] Found(params ComparedIndex[] indexes) =>
        Find(indexes).Select(d => (d.IndexName, d.Redundancy, d.KeepIndex, d.CanDrop)).ToArray();

    [Fact]
    public void ExactDuplicates_KeepTheOneReadMost_AndSayWhy()
    {
        var row = Assert.Single(Find(Pk, Index("IX_A", "Customer, Date DESC", "Total, Notes", reads: 5), Index("IX_B", "Customer, Date DESC", "Notes, Total", reads: 90, sizeKb: 2048)));

        Assert.Equal(("IX_A", IndexRedundancy.Duplicate, "IX_B", true), (row.IndexName, row.Redundancy, row.KeepIndex, row.CanDrop));
        Assert.Equal("Keep IX_B: the same index, read more often (90 reads against 5).", row.Why);
        Assert.Equal(("[Customer], [Date] DESC", "[Total], [Notes]", 1024L, 5L, 500L), (row.KeyColumns, row.IncludedColumns, row.SizeKb, row.Reads, row.Writes));
        Assert.Equal((2048L, 90L), (row.KeepSizeKb, row.KeepReads));
    }

    [Fact]
    public void EqualReads_KeepTheFirstByName() =>
        Assert.Equal([("IX_B", IndexRedundancy.Duplicate, "IX_A", true)], Found(Index("IX_B", "Customer"), Index("IX_A", "Customer")));

    [Fact]
    public void AGroupOfThree_IsTwoRows_WithOneToKeep() =>
        Assert.Equal([("IX_A", IndexRedundancy.Duplicate, "IX_B", true), ("IX_C", IndexRedundancy.Duplicate, "IX_B", true)],
                     Found(Index("IX_A", "Customer"), Index("IX_B", "Customer", reads: 9), Index("IX_C", "Customer")));

    [Theory]
    [InlineData("Customer, Date", "Date, Customer")]            // another order
    [InlineData("Customer, Date", "Customer, Date DESC")]       // another direction
    [InlineData("Customer DESC", "Customer, Date")]
    [InlineData("Date", "Customer, Date")]                      // not the leading column
    public void AnotherOrderOrDirection_IsNeither(string first, string second) =>
        Assert.Empty(Find(Pk, Index("IX_A", first), Index("IX_B", second)));

    [Fact]
    public void AnotherTable_IsNeither() => Assert.Empty(Find(Index("IX_A", "Customer"), Index("IX_B", "Customer", table: "Lines")));

    [Fact]
    public void FewerIncludedColumns_Overlap_AndDifferentOnesDoNot()
    {
        Assert.Equal([("IX_Narrow", IndexRedundancy.Overlapping, "IX_Wide", false)],
                     Found(Pk, Index("IX_Narrow", "Customer", "Total", reads: 900), Index("IX_Wide", "Customer", "Total, Notes", reads: 1)));
        Assert.Empty(Find(Pk, Index("IX_A", "Customer", "Total"), Index("IX_B", "Customer", "Notes")));
    }

    [Fact]
    public void ALeadingKey_Overlaps_WhenTheOtherHoldsItsIncludedColumns()
    {
        var row = Assert.Single(Find(Pk, Index("IX_A", "Customer", "Total"), Index("IX_AB", "Customer, Date", "Total")));
        Assert.Equal(("IX_A", IndexRedundancy.Overlapping, "IX_AB", false), (row.IndexName, row.Redundancy, row.KeepIndex, row.CanDrop));
        Assert.StartsWith("Keep IX_AB: its key starts with this one's and it has every column this one has. ", row.Why);

        // An included column can be in the other's key.
        Assert.Single(Find(Pk, Index("IX_A", "Customer", "Date"), Index("IX_AB", "Customer, Date")));
        Assert.Empty(Find(Pk, Index("IX_A", "Customer", "Total"), Index("IX_AB", "Customer, Date")));
    }

    [Fact]
    public void AWiderIndexNobodyReads_IsNotSimplyTheOneToKeep()
    {
        // It is on Unused Indexes too: following both tabs would leave neither.
        var row = Assert.Single(Find(Pk, Index("IX_A", "Customer", reads: 50_000), Index("IX_AB", "Customer, Date")));
        Assert.StartsWith("Remove one of the two, never both. IX_AB has every column this one has, but it hasn't been read", row.Why);

        // One that is read is preferred, though wider.
        Assert.Equal("IX_ACD", Find(Pk, Index("IX_A", "Customer", reads: 9), Index("IX_AB", "Customer, Date"), Index("IX_ACD", "Customer, City, Day", reads: 1)).Single().KeepIndex);
        Assert.StartsWith("Keep IX_AB", Find(Pk, Index("IX_A", "Customer"), Index("IX_AB", "Customer, Date")).Single().Why);
    }

    [Fact]
    public void Filters_MustBeTheSame()
    {
        Assert.Single(Find(Index("IX_A", "Customer", filter: "([Open]=(1))"), Index("IX_B", "Customer", filter: "([Open]=(1))")));
        Assert.Empty(Find(Pk, Index("IX_A", "Customer", filter: "([Open]=(1))"), Index("IX_B", "Customer", filter: "([Open]=(0))")));
        Assert.Empty(Find(Pk, Index("IX_A", "Customer", filter: "([Open]=(1))"), Index("IX_B", "Customer")));
        Assert.Empty(Find(Pk, Index("IX_A", "Customer", filter: "([Open]=(1))"), Index("IX_B", "Customer, Date")));
    }

    [Fact]
    public void AnotherCompressionOrFilegroup_IsForReview_NotADuplicate()
    {
        var row = Assert.Single(Find(Pk, Index("IX_A", "Customer", reads: 1), Index("IX_B", "Customer", storage: "1|2|2", reads: 7)));

        Assert.Equal(("IX_A", IndexRedundancy.Overlapping, "IX_B", false), (row.IndexName, row.Redundancy, row.KeepIndex, row.CanDrop));
        Assert.Contains("its key is the same", row.Why);
        Assert.Contains("compression, filegroup or partitioning is different", row.Why);
    }

    [Fact]
    public void AUniqueIndex_IsKept_WhateverIsReadMore()
    {
        var row = Assert.Single(Find(Pk, Index("IX_A", "Code", reads: 900), Index("UX_Z", "Code", unique: true)));
        Assert.Equal(("IX_A", "UX_Z", true), (row.IndexName, row.KeepIndex, row.CanDrop));
        Assert.Equal("Keep UX_Z: it enforces uniqueness, on the same columns.", row.Why);

        Assert.Equal("Keep UQ: it backs a UNIQUE constraint, on the same columns.", Find(Index("IX_A", "Code"), Index("UQ", "Code", constraint: true)).Single().Why);
        Assert.Equal("Keep PK: it is the primary key, on the same columns.", Find(Index("IX_A", "Code"), Index("PK", "Code", pk: true)).Single().Why);
    }

    [Fact]
    public void AUniqueIndex_IsNeverSuggestedForRemoval()
    {
        // Two that enforce the same rule are listed; neither is offered.
        var row = Assert.Single(Find(Index("UX_A", "Code", unique: true, reads: 50), Index("UQ_B", "Code", constraint: true)));
        Assert.Equal(("UX_A", "UQ_B", IndexRedundancy.Duplicate, false), (row.IndexName, row.KeepIndex, row.Redundancy, row.CanDrop));
        Assert.StartsWith("Both enforce uniqueness", row.Why);

        // One whose key leads a wider index's still enforces its own, narrower rule.
        Assert.Empty(Find(Index("UX_A", "Code", unique: true), Index("IX_AB", "Code, Date")));
        Assert.Empty(Find(Index("PK", "Code", pk: true), Index("IX_AB", "Code, Date")));
    }

    [Fact]
    public void TheClusteredIndex_IsNeverRemoved_AndAnIndexOnItsKeyIsForReview()
    {
        var row = Assert.Single(Find(Pk, Index("IX_Id", "Id", "Total")));

        Assert.Equal(("IX_Id", IndexRedundancy.Overlapping, "PK_Orders", false), (row.IndexName, row.Redundancy, row.KeepIndex, row.CanDrop));
        Assert.StartsWith("PK_Orders, the clustered index, starts with the same key", row.Why);
        Assert.Empty(Find(Index("CX", "Customer", clustered: true), Index("IX_AB", "Customer, Date")
            with { Index = Index("IX_AB", "Date, Customer").Index }));
    }

    [Fact]
    public void TheClusteredKey_CountsAsPartOfAnotherIndex()
    {
        // (Customer) is ordered by Id after Customer, so it does all (Customer, Id) does, and holds Id.
        Assert.Equal([("IX_AId", IndexRedundancy.Overlapping, "IX_A", false)], Found(Pk, Index("IX_A", "Customer"), Index("IX_AId", "Customer, Id")));
        Assert.Equal([("IX_AId", IndexRedundancy.Overlapping, "IX_A", false)], Found(Pk, Index("IX_A", "Customer"), Index("IX_AId", "Customer", "Id")));

        // Not when the directions differ. Then the wider covers the narrower.
        Assert.Equal([("IX_A", IndexRedundancy.Overlapping, "IX_AId", false)], Found(Pk, Index("IX_A", "Customer"), Index("IX_AId", "Customer, Id DESC")));
    }

    [Fact]
    public void AnIndexOfferedForReview_IsNeverTheOneToKeepForAnother()
    {
        // (A) leads (A, B), which leads (A, B, C): both rest on the last, not one on the other.
        Assert.Equal([("IX_A", IndexRedundancy.Overlapping, "IX_ABC", false), ("IX_AB", IndexRedundancy.Overlapping, "IX_ABC", false)],
                     Found(Pk, Index("IX_A", "A"), Index("IX_AB", "A, B"), Index("IX_ABC", "A, B, C")));

        // (A, Id) could rest only on (A), which rests on (A, B): once (A) goes, nothing is ordered by A, Id.
        Assert.Equal([("IX_A", IndexRedundancy.Overlapping, "IX_AB", false)],
                     Found(Pk, Index("IX_A", "A", reads: 9), Index("IX_AId", "A, Id"), Index("IX_AB", "A, B")).Where(f => f.Item1 != "IX_AId"));
        Assert.DoesNotContain(Found(Pk, Index("IX_A", "A", reads: 9), Index("IX_AId", "A, Id"), Index("IX_AB", "A, B")), f => f.Item1 == "IX_AId");
    }

    [Fact]
    public void DisabledHypotheticalAndOtherTypes_AreLeftOut()
    {
        var other = Index("IX_B", "Customer");
        foreach (var left in new[] { other.Index with { IsDisabled = true }, other.Index with { IsHypothetical = true }, other.Index with { Type = 6 }, other.Index with { Type = 3 } })
            Assert.Empty(Find(Index("IX_A", "Customer"), other with { Index = left }));
    }

    [Fact]
    public void ExactDuplicatesComeFirst_ThenTheLargest() =>
        Assert.Equal(["IX_D2", "IX_L", "IX_S"],
                     Find(Pk, Index("IX_S", "A", sizeKb: 10), Index("IX_AB", "A, B"), Index("IX_L", "X", sizeKb: 9_000), Index("IX_XY", "X, Y"),
                          Index("IX_D1", "Z", sizeKb: 1), Index("IX_D2", "Z", sizeKb: 1)).Select(d => d.IndexName));
}
