using System.Globalization;

namespace SqlVitals.Engine.ConfigChecks;

/// <summary>
/// When two of the configuration checks warn, saved for every server and changed on the page: how
/// old a database's last clean DBCC CHECKDB may get (#289), and how many fragments (VLFs) its
/// transaction log may have (#295).
/// </summary>
public sealed record ConfigCheckLimits(int CheckDbMaxDays, int LogFragments)
{
    /// <summary>Two weeks: a weekly check may be missed once.</summary>
    public const int DefaultCheckDbMaxDays = 14;

    /// <summary>Past about a thousand, recovery at startup and failover gets noticeably slower.</summary>
    public const int DefaultLogFragments = 1_000;

    public const int MaxCheckDbMaxDays = 400;
    public const int MinLogFragments   = 50;
    public const int MaxLogFragments   = 100_000;

    public static ConfigCheckLimits Default { get; } = new(DefaultCheckDbMaxDays, DefaultLogFragments);

    /// <summary>Saved limits, each back to its default when missing or out of range.</summary>
    public static ConfigCheckLimits Normalize(int checkDbMaxDays, int logFragments) => new(
        checkDbMaxDays is >= 1 and <= MaxCheckDbMaxDays ? checkDbMaxDays : DefaultCheckDbMaxDays,
        logFragments is >= MinLogFragments and <= MaxLogFragments ? logFragments : DefaultLogFragments);

    /// <summary>Reads the page's two boxes. False, with a message to show, when either can't be used.</summary>
    public static bool TryParse(string daysText, string fragmentsText, out ConfigCheckLimits? limits, out string error)
    {
        limits = null;
        if (!TryNumber(daysText, out var days) || days is < 1 or > MaxCheckDbMaxDays)
        {
            error = string.Format(CultureInfo.CurrentCulture, "Enter the age of the last clean CHECKDB as a whole number of days from 1 to {0:N0}.", MaxCheckDbMaxDays);
            return false;
        }
        if (!TryNumber(fragmentsText, out var fragments) || fragments is < MinLogFragments or > MaxLogFragments)
        {
            error = string.Format(CultureInfo.CurrentCulture, "Enter the number of log fragments (VLFs) as a whole number from {0:N0} to {1:N0}.", MinLogFragments, MaxLogFragments);
            return false;
        }
        limits = new ConfigCheckLimits(days, fragments);
        error  = string.Empty;
        return true;
    }

    private static bool TryNumber(string? text, out int value) =>
        int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value);
}
