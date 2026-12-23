using System.Globalization;
using System.Numerics;

namespace SqlVitals.Engine.TableStatistics;

/// <summary>
/// A table's identity column (#291). Its numbers are text, as the server wrote them: a decimal(38,0)
/// doesn't fit a .NET decimal, and the cache keeps them as they are.
/// </summary>
/// <param name="TypeName">The system type: "int", also for a column of an alias type.</param>
/// <param name="Precision">Digits, for decimal and numeric.</param>
/// <param name="Seed">Null when its values couldn't be read: the table is under a schema change.</param>
/// <param name="LastValue">The last number given out; null when none has been, since it was created or truncated.</param>
public sealed record IdentityColumn(string Name, string TypeName, int Precision, string? Seed, string? Increment, string? LastValue)
{
    /// <summary>Its values were read.</summary>
    public bool IsRead => Seed is not null && Increment is not null;

    /// <summary>"int", "decimal(18,0)".</summary>
    public string TypeText => TypeName is "decimal" or "numeric"
        ? string.Create(CultureInfo.InvariantCulture, $"{TypeName}({Precision},0)")
        : TypeName;
}

public enum IdentityLevel
{
    Fine,
    Warning,
    Critical,
}

/// <summary>How much of its numbers an identity column has given out (#291).</summary>
/// <param name="UsedPct">From the seed to the type's limit, the way the increment goes; 0 when none was given out.</param>
/// <param name="Left">How many it can still give out before inserts fail.</param>
/// <param name="IsUnused">No number given out yet.</param>
/// <param name="IsBeforeSeed">Reseeded to before its seed, so none of the range from the seed on is used.</param>
/// <param name="Room">How many numbers lie the other side of the seed, which a reseed could use; 0 when there are none.</param>
/// <param name="RoomStart">Where a reseed to them starts: the type's limit there.</param>
public sealed record IdentityUse(double UsedPct, BigInteger Left, bool IsUnused, bool IsBeforeSeed, BigInteger Room, BigInteger RoomStart)
{
    public IdentityLevel Level => UsedPct >= IdentityRange.CriticalPct ? IdentityLevel.Critical
        : UsedPct >= IdentityRange.WarningPct ? IdentityLevel.Warning
        : IdentityLevel.Fine;
}

/// <summary>What Table Statistics works out about identity columns, and says of them (#291).</summary>
public static class IdentityRange
{
    public const double WarningPct = 80;

    public const double CriticalPct = 95;

    /// <summary>The smallest and largest number a type holds; null for a type that can't be an identity.</summary>
    internal static (BigInteger Min, BigInteger Max)? Limits(string typeName, int precision) => typeName switch
    {
        "tinyint"  => (byte.MinValue, byte.MaxValue),
        "smallint" => (short.MinValue, short.MaxValue),
        "int"      => (int.MinValue, int.MaxValue),
        "bigint"   => (long.MinValue, long.MaxValue),
        "decimal" or "numeric" when precision is > 0 and <= 38 => (1 - BigInteger.Pow(10, precision), BigInteger.Pow(10, precision) - 1),
        _ => null,
    };

    /// <summary>How much of the column's range is used; null when its values couldn't be read.</summary>
    public static IdentityUse? Use(IdentityColumn? column)
    {
        if (column is null || Number(column.Seed) is not { } seed || Number(column.Increment) is not { IsZero: false } increment
            || Limits(column.TypeName, column.Precision) is not { } limits)
            return null;

        // Counted in steps of the increment, so a column going down is the same sum as one going up.
        var up    = increment.Sign > 0;
        var total = (up ? limits.Max - seed : limits.Min - seed) / increment + 1;
        var start = up ? limits.Min : limits.Max;
        var room  = (seed - start) / increment;

        if (Number(column.LastValue) is not { } last)
            return new IdentityUse(0, total, IsUnused: true, IsBeforeSeed: false, room, start);

        var left = BigInteger.Max(0, (up ? limits.Max - last : limits.Min - last) / increment);
        if (up ? last < seed : last > seed)
            return new IdentityUse(0, left, IsUnused: false, IsBeforeSeed: true, room, start);

        var used = (last - seed) / increment + 1;
        // At the last number it can give, all of it is used, whatever the rounding of large numbers says.
        var pct = left.IsZero ? 100 : Math.Min(100, (double)(used * 100) / (double)total);
        return new IdentityUse(pct, left, IsUnused: false, IsBeforeSeed: false, room, start);
    }

    /// <summary>The table nearest to running out, when it is near enough to act on; null when none is.</summary>
    public static (TableSize Table, IdentityUse Use)? Fullest(IEnumerable<TableSize> tables) =>
        tables.Select(t => (Table: t, Use: Use(t.Identity)))
              .Where(t => t.Use is { Level: not IdentityLevel.Fine })
              .OrderByDescending(t => t.Use!.UsedPct)
              .ThenBy(t => t.Use!.Left)
              .Select(t => ((TableSize, IdentityUse)?)(t.Table, t.Use!))
              .FirstOrDefault();

    /// <summary>"96.3 %", rounded down so a column still under a limit never shows as at it; "Unused".</summary>
    public static string UsedText(IdentityUse use) =>
        use.IsUnused ? "Unused"
        : use.UsedPct is > 0 and < 0.1 ? string.Format(CultureInfo.CurrentCulture, "< {0:0.#} %", 0.1)
        : string.Format(CultureInfo.CurrentCulture, "{0:0.#} %", Math.Floor(use.UsedPct * 10) / 10);

    /// <summary>"2,050,000,000"; null when there is none.</summary>
    public static string? NumberText(string? number) =>
        Number(number) is { } value ? value.ToString("N0", CultureInfo.CurrentCulture) : null;

    /// <summary>The column in a sentence or two: its type, last value, share used and what's left.</summary>
    public static string Describe(IdentityColumn column)
    {
        var name = $"Identity column {column.Name} ({column.TypeText})";
        if (Use(column) is not { } use)
            return $"{name}: its values couldn't be read, since a schema change holds the table now. Refresh reads them again.";
        var culture = CultureInfo.CurrentCulture;
        if (use.IsUnused)
            return string.Format(culture, "{0}: unused. It starts at {1} and has {2:N0} numbers to give.", name, NumberText(column.Seed), use.Left);
        if (use.IsBeforeSeed)
            return string.Format(culture, "{0}: last value {1}, before its seed of {2}, so it was reseeded. The share used counts from the seed, " +
                                          "so it stays 0 % until then: check that the numbers from the seed on aren't taken by older rows.",
                                 name, NumberText(column.LastValue), NumberText(column.Seed));
        return string.Format(culture, "{0}: last value {1}, {2} of its range used, {3:N0} left.",
                             name, NumberText(column.LastValue), UsedText(use), use.Left);
    }

    /// <summary>What to do about a column running out: the lasting fix, then the stopgap when there is one.</summary>
    public static string Advice(IdentityColumn column, IdentityUse use)
    {
        var wider = column.TypeName switch
        {
            "tinyint" or "smallint" or "int" => "bigint",
            "bigint" => "decimal(38,0)",
            _ => column.Precision < 19 ? "bigint" : "decimal(38,0)",
        };
        var failure = use.Left.IsZero
            ? "It has no numbers left, so every insert fails with error 8115."
            : "When they run out, every insert fails with error 8115.";
        var fix = column.TypeName is "decimal" or "numeric" && column.Precision >= 38
            ? "No wider type exists."
            : $"The lasting fix is to change the column to {wider}, together with every foreign key column that refers to it. " +
              "On a large table that can take hours and block it meanwhile, so plan the downtime.";
        // The other side of the seed is worth a reseed only when it holds a fair part of what the column has used up.
        var stopgap = use.Room.IsZero ? " There are no numbers the other side of its seed to reseed to."
            : string.Format(CultureInfo.CurrentCulture, use.Room * 10 >= Used(column)
                ? " As a stopgap, DBCC CHECKIDENT with RESEED can restart it at {0:N0}, to use the {1:N0} numbers the other side of its seed, if nothing " +
                  "uses them yet and your applications accept them."
                : " The other side of its seed has only {1:N0} to reseed to, too few to win much time.", use.RoomStart, use.Room);
        return $"{failure} {fix}{stopgap}";
    }

    private static BigInteger Used(IdentityColumn column) =>
        Number(column.LastValue) is { } last && Number(column.Seed) is { } seed && Number(column.Increment) is { IsZero: false } increment
            ? BigInteger.Abs((last - seed) / increment) : 0;

    private static BigInteger? Number(string? text) =>
        BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}
