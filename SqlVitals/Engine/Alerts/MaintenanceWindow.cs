using System.Globalization;

namespace SqlVitals.Engine.Alerts;

/// <summary>
/// Planned work on one server or on all of them (#296): while it runs, alerts are recorded, marked
/// as during maintenance, and not notified. Once on a date, or weekly on chosen days, from a time
/// of day on this PC's clock, for a length of elapsed time.
/// </summary>
/// <param name="ConnectionIds">The servers it's for; null for every server.</param>
/// <param name="Date">The day it starts, for a window that happens once; null for a weekly one.</param>
/// <param name="Days">The days it starts on, for a weekly one.</param>
/// <param name="Start">The time of day it starts, in local time.</param>
/// <param name="Length">How long it lasts: it may cross midnight.</param>
/// <param name="From">Which app gave it to the collector service; null for one set where it's used.</param>
public sealed record MaintenanceWindow(
    Guid                     Id,
    string                   Name,
    IReadOnlyList<Guid>?     ConnectionIds,
    DateOnly?                Date,
    IReadOnlyList<DayOfWeek> Days,
    TimeSpan                 Start,
    TimeSpan                 Length,
    string?                  From = null)
{
    public static readonly TimeSpan MinLength = TimeSpan.FromMinutes(5);

    /// <summary>A week. A weekly window has to be shorter, or it would never end.</summary>
    public static readonly TimeSpan MaxLength = TimeSpan.FromDays(7);

    /// <summary>The week as it's shown and saved, from Monday.</summary>
    public static readonly IReadOnlyList<DayOfWeek> Week =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    public bool Covers(Guid connectionId) => ConnectionIds is null || ConnectionIds.Contains(connectionId);

    /// <summary>Why it can't be saved; null when it can.</summary>
    public string? Problem => this switch
    {
        { Date: null, Days.Count: 0 }                                 => "Choose at least one day.",
        { ConnectionIds.Count: 0 }                                    => "Choose a server, or all servers.",
        _ when Start < TimeSpan.Zero || Start >= TimeSpan.FromDays(1) => "The start must be a time of day, such as 22:00.",
        _ when Length < MinLength || Length > MaxLength               => "The length must be from 5 minutes to 7 days.",
        { NeverEnds: true }                                           => "It would never end: the next one starts before it's over. Make it shorter, or choose fewer days.",
        _                                                             => null,
    };

    // Weekly, and each run lasts until the next one starts, all the way round the week.
    private bool NeverEnds
    {
        get
        {
            if (Date is not null || Days.Count == 0)
                return false;
            var starts = Days.Select(d => (int)d).Distinct().Order().ToList();
            return starts.Select((d, i) => i + 1 < starts.Count ? starts[i + 1] - d : starts[0] + 7 - d)
                         .All(gap => Length >= TimeSpan.FromDays(gap));
        }
    }

    /// <summary>When the window running at <paramref name="nowUtc"/> ends; null when it isn't running.</summary>
    public DateTime? RunningUntil(DateTime nowUtc, TimeZoneInfo zone)
    {
        DateTime? end = null;
        foreach (var (start, until) in Around(nowUtc, zone))
            // The runs are in time order: one that starts before the last has ended carries it on.
            if (start <= (end ?? nowUtc) && until > nowUtc && (end is null || until > end))
                end = until;
        return end;
    }

    /// <summary>When it next starts after <paramref name="nowUtc"/>; null for one that has already happened.</summary>
    public DateTime? NextStart(DateTime nowUtc, TimeZoneInfo zone)
    {
        foreach (var (start, _) in Around(nowUtc, zone))
            if (start > nowUtc)
                return start;
        return null;
    }

    // Its runs from a length ago to a week ahead, in time order.
    private IEnumerable<(DateTime StartUtc, DateTime EndUtc)> Around(DateTime nowUtc, TimeZoneInfo zone)
    {
        if (Problem is not null)
            yield break;
        if (Date is { } date)
        {
            yield return Run(date, zone);
            yield break;
        }
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone));
        // A day more each way: a clock change can move a start over midnight.
        for (var day = -(int)Math.Ceiling(Length.TotalDays) - 1; day <= 8; day++)
            if (Days.Contains(today.AddDays(day).DayOfWeek))
                yield return Run(today.AddDays(day), zone);
    }

    private (DateTime StartUtc, DateTime EndUtc) Run(DateOnly day, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(TimeOnly.MinValue) + Start;
        // A time the clocks skip in spring: the same moment by the clock before the change, so an
        // hour later on the new one. A time that happens twice in autumn: the first of them.
        var offset = zone.IsInvalidTime(wall)   ? zone.GetUtcOffset(wall.AddDays(-1))
                   : zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max()
                   : zone.GetUtcOffset(wall);
        var start = DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc);
        return (start, start + Length);
    }

    /// <summary>"Sat, Sun 22:00 for 4 h", "24 Dec 2026 22:00 for 90 min".</summary>
    public string Schedule()
    {
        var when = Date is { } date
            ? date.ToString("d MMM yyyy", CultureInfo.CurrentCulture)
            : Days.Distinct().Count() == 7 ? "Every day"
            : string.Join(", ", Week.Where(Days.Contains).Select(ShortDay));
        return $"{when} {Clock(Start)} for {LengthText(Length)}";
    }

    /// <summary>"Mon", in the user's language.</summary>
    public static string ShortDay(DayOfWeek day) => CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day);

    /// <summary>"22:00".</summary>
    public static string Clock(TimeSpan time) => time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    /// <summary>"4 h", "90 min", "2 days".</summary>
    public static string LengthText(TimeSpan length) =>
        length.TotalDays >= 2 && length.Ticks % TimeSpan.TicksPerDay == 0 ? $"{length.TotalDays:0} days"
        : length.Ticks % TimeSpan.TicksPerHour == 0                       ? $"{length.TotalHours:0} h"
        : $"{length.TotalMinutes:0} min";
}
