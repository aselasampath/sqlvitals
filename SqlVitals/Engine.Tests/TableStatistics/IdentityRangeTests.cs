using System.Globalization;
using System.Numerics;
using SqlVitals.Engine.TableStatistics;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Engine.Tests.TableStatistics;

/// <summary>
/// How much of its numbers an identity column has given out (#291): each type at its edges, columns
/// that start below zero or count down, one never used or reseeded, the thresholds, and the verdict.
/// </summary>
public sealed class IdentityRangeTests
{
    private const string Decimal38Max = "99999999999999999999999999999999999999";

    private static IdentityColumn Column(string type, string seed, string increment, string? last, int precision = 0) =>
        new("OrderID", type, precision, seed, increment, last);

    private static IdentityUse Use(string type, string seed, string increment, string? last, int precision = 0) =>
        IdentityRange.Use(Column(type, seed, increment, last, precision))!;

    private static TableSize Table(string name, IdentityColumn? identity, long pages = 100) => new(name.GetHashCode(StringComparison.Ordinal), "dbo", name, 10, pages, 0, false, identity);

    private static string Pct(double value) => string.Format(CultureInfo.CurrentCulture, "{0:0.#} %", value);

    [Theory]
    [InlineData("tinyint", 0, "255")]
    [InlineData("smallint", 0, "32767")]
    [InlineData("int", 0, "2147483647")]
    [InlineData("bigint", 0, "9223372036854775807")]
    [InlineData("decimal", 5, "99999")]
    [InlineData("numeric", 18, "999999999999999999")]
    [InlineData("decimal", 38, Decimal38Max)]
    public void AtItsTypesLimit_AllOfItIsUsed_AndOneBeforeItOneIsLeft(string type, int precision, string max)
    {
        var full = Use(type, "1", "1", max, precision);
        Assert.Equal((100.0, BigInteger.Zero, IdentityLevel.Critical), (full.UsedPct, full.Left, full.Level));

        var before = BigInteger.Parse(max, CultureInfo.InvariantCulture) - 1;
        Assert.Equal(BigInteger.One, Use(type, "1", "1", before.ToString(CultureInfo.InvariantCulture), precision).Left);

        // The first number of its range is nearly nothing of it, and never nothing.
        var first = Use(type, "1", "1", "1", precision);
        Assert.InRange(first.UsedPct, double.Epsilon, 0.5);
        Assert.Equal(IdentityLevel.Fine, first.Level);
    }

    [Theory]
    [InlineData("smallint", 0, "-32768")]
    [InlineData("int", 0, "-2147483648")]
    [InlineData("bigint", 0, "-9223372036854775808")]
    [InlineData("decimal", 38, "-" + Decimal38Max)]
    public void CountingDown_ItsLimitIsTheSmallestNumber(string type, int precision, string min)
    {
        Assert.Equal((100.0, BigInteger.Zero), (Use(type, "-1", "-1", min, precision).UsedPct, Use(type, "-1", "-1", min, precision).Left));
        Assert.InRange(Use(type, "-1", "-1", "-1", precision).UsedPct, double.Epsilon, 0.01);
    }

    [Fact]
    public void CountingDown_ToZero_OnATinyint()
    {
        var use = Use("tinyint", "255", "-1", "51");
        Assert.Equal((IdentityLevel.Warning, new BigInteger(51)), (use.Level, use.Left));
    }

    [Fact]
    public void FromTheSmallestNumber_TheRangeIsBothSidesOfZero()
    {
        var half = Use("int", "-2147483648", "1", "-1");
        Assert.Equal(50.0, half.UsedPct, 6);
        Assert.True(half.Room.IsZero);   // nothing below its seed to reseed to
    }

    [Fact]
    public void ALargerIncrement_RunsOutBeforeTheLimitItself()
    {
        // 1, 11, …, 251: 26 numbers, and 261 doesn't fit.
        var use = Use("tinyint", "1", "10", "251");
        Assert.Equal((100.0, BigInteger.Zero), (use.UsedPct, use.Left));
        Assert.Equal(50.0, Use("tinyint", "1", "10", "121").UsedPct, 6);
    }

    [Fact]
    public void NeverInsertedInto_IsUnused_NotAnError()
    {
        var use = Use("int", "1", "1", null);
        Assert.True(use.IsUnused);
        Assert.Equal((0.0, IdentityLevel.Fine, "Unused"), (use.UsedPct, use.Level, IdentityRange.UsedText(use)));
        Assert.Contains("unused", IdentityRange.Describe(Column("int", "1", "1", null)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1", "1", "-2000000000")]
    [InlineData("-1", "-1", "2000000000")]
    public void ReseededToTheOtherSideOfItsSeed_ItSaysSo_AndDoesntWarn(string seed, string increment, string last)
    {
        var use = Use("int", seed, increment, last);
        Assert.True(use.IsBeforeSeed);
        Assert.Equal((0.0, IdentityLevel.Fine), (use.UsedPct, use.Level));
        Assert.Contains("reseeded", IdentityRange.Describe(Column("int", seed, increment, last)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("203", IdentityLevel.Fine)]
    [InlineData("204", IdentityLevel.Warning)]     // 204 of 255 is 80 % exactly
    [InlineData("242", IdentityLevel.Warning)]     // 94.9 %
    [InlineData("243", IdentityLevel.Critical)]
    public void TheThresholds(string last, IdentityLevel level) => Assert.Equal(level, Use("tinyint", "1", "1", last).Level);

    [Fact]
    public void AtExactly95Percent_ItIsCritical() => Assert.Equal(IdentityLevel.Critical, Use("decimal", "0", "1", "94", 2).Level);

    [Fact]
    public void TheShareShown_IsRoundedDown_SoOneUnderALimitNeverReadsAsAtIt()
    {
        // 94.99 %: a warning, which mustn't read "95 %".
        var use = Use("decimal", "0", "1", "9498", 4);
        Assert.Equal(IdentityLevel.Warning, use.Level);
        Assert.Equal(Pct(94.9), IdentityRange.UsedText(use));
        Assert.Equal("< " + Pct(0.1), IdentityRange.UsedText(Use("bigint", "1", "1", "5000")));
    }

    [Fact]
    public void ATableUnderASchemaChange_HasItsColumn_WithoutAShare()
    {
        var column = new IdentityColumn("OrderID", "int", 10, null, null, null);
        Assert.False(column.IsRead);
        Assert.Null(IdentityRange.Use(column));
        Assert.Contains("couldn't be read", IdentityRange.Describe(column), StringComparison.Ordinal);

        // Also when its row was read: it can be half changed.
        var merged = Assert.Single(TableSpace.Merge([(1, "dbo", "Orders")], null, new HashSet<int> { 1 },
                                                    new Dictionary<int, IdentityColumn> { [1] = Column("int", "1", "1", "2147483647") }));
        Assert.Equal(column with { Precision = 0 }, merged.Identity);
    }

    [Fact]
    public void Advice_OffersTheNegativeNumbers_OnlyWhereThereAreSome_AndNeverAScript()
    {
        var column = Column("int", "1", "1", "2140000000");
        var advice = IdentityRange.Advice(column, IdentityRange.Use(column)!);
        Assert.Contains("change the column to bigint", advice, StringComparison.Ordinal);
        Assert.Contains("foreign key", advice, StringComparison.Ordinal);
        Assert.Contains("downtime", advice, StringComparison.Ordinal);
        Assert.Contains(int.MinValue.ToString("N0", CultureInfo.CurrentCulture), advice, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", advice, StringComparison.OrdinalIgnoreCase);

        var tiny = Column("tinyint", "1", "1", "250");
        Assert.Contains("has only 1 to reseed to, too few", IdentityRange.Advice(tiny, IdentityRange.Use(tiny)!), StringComparison.Ordinal);

        var whole = Column("int", "-2147483648", "1", "2140000000");
        Assert.Contains("no numbers the other side", IdentityRange.Advice(whole, IdentityRange.Use(whole)!), StringComparison.Ordinal);

        // Over a billion numbers below the seed, though fewer than it has used.
        var low = Column("int", "-1000000000", "1", "2100000000");
        Assert.Contains(string.Format(CultureInfo.CurrentCulture, "to use the {0:N0} numbers", 1_147_483_648), IdentityRange.Advice(low, IdentityRange.Use(low)!), StringComparison.Ordinal);

        var gone = Column("bigint", "1", "1", "9223372036854775807");
        var last = IdentityRange.Advice(gone, IdentityRange.Use(gone)!);
        Assert.Contains("every insert fails", last, StringComparison.Ordinal);
        Assert.Contains("decimal(38,0)", last, StringComparison.Ordinal);
    }

    // ── The verdict ─────────────────────────────────────────────────────────

    [Fact]
    public void Verdict_NamesTheFullest_ThenSaysTheRest()
    {
        var verdict = TableStatisticsVerdict.From("SalesDb",
        [
            Table("Large", Column("int", "1", "1", "1000"), 5000), Table("Codes", Column("tinyint", "1", "1", "210")),
            Table("Orders", Column("int", "1", "1", "2100000000")), Table("Plain", null),
        ], []);

        Assert.Equal(VerdictLevel.Critical, verdict.Level);
        Assert.Equal($"dbo.Orders in SalesDb has used {Pct(97.7)} of its identity numbers", verdict.Headline);
        Assert.Contains("1 other table is at 80 % or more too", verdict.Why, StringComparison.Ordinal);
        Assert.Contains("dbo.Large is the largest of 4 tables", verdict.Why, StringComparison.Ordinal);
        Assert.Equal([TableStatisticsVerdict.ShowFullest, TableStatisticsVerdict.ShowLargest], verdict.Actions.Select(a => a.Key));
    }

    [Fact]
    public void Verdict_AWarning_At80Percent_AndTheSpaceAlone_Below()
    {
        Assert.Equal(VerdictLevel.Warning, TableStatisticsVerdict.From("SalesDb", [Table("Codes", Column("tinyint", "1", "1", "204"))], []).Level);
        Assert.Equal(VerdictLevel.Info, TableStatisticsVerdict.From("SalesDb", [Table("Codes", Column("tinyint", "1", "1", "203"))], []).Level);
    }

    [Fact]
    public void Verdict_WithoutTheSizes_StillNamesTheFullest_AndTheirFailure()
    {
        var verdict = TableStatisticsVerdict.From("SalesDb", [new TableSize(1, "dbo", "Orders", null, null, null, false, Column("int", "1", "1", "2147483647"))],
                                                  [new TableReadFailure(TableReadFailure.Sizes, "The login lacks VIEW DATABASE STATE.", null)]);

        Assert.Equal(VerdictLevel.Critical, verdict.Level);
        Assert.StartsWith("dbo.Orders", verdict.Headline, StringComparison.Ordinal);
        Assert.Contains("VIEW DATABASE STATE", verdict.Why, StringComparison.Ordinal);
    }
}
