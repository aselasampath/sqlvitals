using System.Globalization;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Alerts;

/// <summary>
/// One check of one server that isn't notified for a while (#296), because someone already knows
/// about its alert. The alert is still recorded, and still counts in the score.
/// </summary>
/// <param name="AlertId">The alert it was set on: when that ends, a snooze "until it ends" does too.</param>
/// <param name="UntilUtc">When it ends; null for until the alert ends.</param>
/// <param name="IncludeCritical">Critical isn't notified either. Off, a warning that turns critical still is.</param>
/// <param name="From">Which app gave it to the collector service; null for one set where it's used.</param>
public sealed record AlertSnooze(
    Guid            Id,
    Guid            ConnectionId,
    HealthIndicator Indicator,
    Guid?           AlertId,
    DateTime?       UntilUtc,
    bool            IncludeCritical,
    DateTime        SetUtc,
    string?         From = null)
{
    public bool IsOver(DateTime nowUtc) => UntilUtc is { } until && until <= nowUtc;

    public bool Covers(Guid connectionId, HealthIndicator indicator, HealthLevel severity) =>
        ConnectionId == connectionId && Indicator == indicator && (IncludeCritical || severity != HealthLevel.Critical);
}

/// <summary>How long an alert can be snoozed for.</summary>
public enum SnoozeLength
{
    OneHour,
    FourHours,
    /// <summary>08:00 tomorrow; before 05:00, 08:00 today: the night isn't over.</summary>
    TomorrowMorning,
    UntilItEnds,
}

/// <summary>The snooze lengths' names and end times.</summary>
public static class SnoozeLengths
{
    private static readonly TimeSpan Morning  = TimeSpan.FromHours(8);
    private static readonly TimeSpan NightEnds = TimeSpan.FromHours(5);

    public static IReadOnlyList<SnoozeLength> All { get; } = Enum.GetValues<SnoozeLength>();

    public static string Name(SnoozeLength length) => length switch
    {
        SnoozeLength.OneHour         => "1 hour",
        SnoozeLength.FourHours       => "4 hours",
        SnoozeLength.TomorrowMorning => "Until tomorrow morning (08:00)",
        _                            => "Until it ends",
    };

    /// <summary>When a snooze set now ends; null for until the alert ends.</summary>
    public static DateTime? Until(SnoozeLength length, DateTime nowUtc, TimeZoneInfo zone)
    {
        switch (length)
        {
            case SnoozeLength.OneHour:   return nowUtc.AddHours(1);
            case SnoozeLength.FourHours: return nowUtc.AddHours(4);
            case SnoozeLength.TomorrowMorning:
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
                var wall  = local.Date.AddDays(local.TimeOfDay < NightEnds ? 0 : 1) + Morning;
                return DateTime.SpecifyKind(wall - zone.GetUtcOffset(wall), DateTimeKind.Utc);
            default: return null;
        }
    }
}

/// <summary>Why an alert isn't notified: snoozed, or its server in maintenance.</summary>
/// <param name="Window">The maintenance window's name; null for a snooze.</param>
/// <param name="UntilUtc">When it ends; null for a snooze until the alert ends.</param>
public sealed record QuietReason(string? Window, DateTime? UntilUtc)
{
    public bool IsMaintenance => Window is not null;
}

/// <summary>The checks an app gave the collector service to notify during maintenance all the same.</summary>
public sealed record GivenChecks(string From, IReadOnlySet<HealthIndicator> Checks);

/// <summary>
/// What isn't notified (#296): snoozed alerts and maintenance windows. Quiet means not notified:
/// monitoring carries on, and the alerts are still recorded. Never changed once made, so any
/// thread may read it. <see cref="AlertGate"/> holds the notifications back by it.
/// </summary>
/// <param name="NotifyAnyway">Checks that are notified during maintenance all the same, such as disk space. A snooze still quiets them.</param>
public sealed record QuietSettings(
    IReadOnlyList<AlertSnooze>       Snoozes,
    IReadOnlyList<MaintenanceWindow> Windows,
    IReadOnlySet<HealthIndicator>    NotifyAnyway)
{
    public static readonly QuietSettings None = new([], [], new HashSet<HealthIndicator>());

    /// <summary>In a collector service's settings, the checks each app gave it, beside its own <see cref="NotifyAnyway"/>.</summary>
    public IReadOnlyList<GivenChecks> GivenAnyway { get; init; } = [];

    /// <summary>Every check notified during maintenance, whoever chose it.</summary>
    public IReadOnlySet<HealthIndicator> AllNotifiedAnyway =>
        GivenAnyway.Count == 0 ? NotifyAnyway : NotifyAnyway.Concat(GivenAnyway.SelectMany(g => g.Checks)).ToHashSet();

    public bool IsEmpty => Snoozes.Count == 0 && Windows.Count == 0 && AllNotifiedAnyway.Count == 0;

    /// <summary>The maintenance window a server is in, the one that ends last; null when it's in none.</summary>
    public QuietReason? Maintenance(Guid connectionId, DateTime nowUtc, TimeZoneInfo zone) =>
        Windows.Where(w => w.Covers(connectionId))
               .Select(w => (w.Name, Until: w.RunningUntil(nowUtc, zone)))
               .Where(w => w.Until is not null)
               .OrderByDescending(w => w.Until)
               .Select(w => new QuietReason(w.Name, w.Until))
               .FirstOrDefault();

    /// <summary>The snooze on a server's check; null when there's none, or it's over.</summary>
    public AlertSnooze? Snooze(Guid connectionId, HealthIndicator indicator, DateTime nowUtc) =>
        Snoozes.FirstOrDefault(s => s.ConnectionId == connectionId && s.Indicator == indicator && !s.IsOver(nowUtc));

    /// <summary>Why an alert isn't notified now; null when it is. A snooze first: it's what the user set on it.</summary>
    public QuietReason? For(Guid connectionId, HealthIndicator indicator, HealthLevel severity, DateTime nowUtc, TimeZoneInfo zone) =>
        Snooze(connectionId, indicator, nowUtc) is { } snooze && snooze.Covers(connectionId, indicator, severity)
            ? new QuietReason(null, snooze.UntilUtc)
            : AllNotifiedAnyway.Contains(indicator) ? null : Maintenance(connectionId, nowUtc, zone);

    /// <summary>With a snooze set, in place of any already on that check of that server.</summary>
    public QuietSettings With(AlertSnooze snooze) => this with
    {
        Snoozes = Snoozes.Where(s => s.ConnectionId != snooze.ConnectionId || s.Indicator != snooze.Indicator).Append(snooze).ToList(),
    };

    public QuietSettings WithoutSnoozes(IReadOnlyCollection<Guid> ids) =>
        Snoozes.Any(s => ids.Contains(s.Id)) ? this with { Snoozes = Snoozes.Where(s => !ids.Contains(s.Id)).ToList() } : this;

    /// <summary>With a window added, or saved in place of the one with its id.</summary>
    public QuietSettings With(MaintenanceWindow window) => this with
    {
        Windows = Windows.Any(w => w.Id == window.Id)
            ? Windows.Select(w => w.Id == window.Id ? window : w).ToList()
            : [..Windows, window],
    };

    public QuietSettings WithoutWindow(Guid id) => this with { Windows = Windows.Where(w => w.Id != id).ToList() };

    /// <summary>
    /// A collector service's settings with this app's snoozes and windows for the servers it
    /// watches, in place of those the same app gave it before: none, once it watches none of them.
    /// The service's own windows and checks, and another app's, stay. The app's "all servers" are the app's, not the service's.
    /// </summary>
    /// <param name="ids">The app's servers the service watches, by the app's id, with the service's.</param>
    /// <param name="from">Which app this is: a Windows user.</param>
    public QuietSettings GivenTo(QuietSettings service, IReadOnlyDictionary<Guid, Guid> ids, string from)
    {
        var snoozes = Snoozes.Where(s => ids.ContainsKey(s.ConnectionId)).Select(s => s with { ConnectionId = ids[s.ConnectionId], From = from }).ToList();
        var windows = Windows
            .Select(w => w with { ConnectionIds = (w.ConnectionIds ?? ids.Keys).Where(ids.ContainsKey).Select(id => ids[id]).Order().ToList(), From = from })
            .Where(w => w.ConnectionIds is { Count: > 0 }).ToList();
        return new QuietSettings(
            [..service.Snoozes.Where(s => s.From != from && !snoozes.Any(n => n.ConnectionId == s.ConnectionId && n.Indicator == s.Indicator)), ..snoozes],
            [..service.Windows.Where(w => w.From != from), ..windows],
            service.NotifyAnyway)
        {
            GivenAnyway = [..service.GivenAnyway.Where(g => g.From != from),
                           ..ids.Count > 0 && NotifyAnyway.Count > 0 ? [new GivenChecks(from, NotifyAnyway)] : Array.Empty<GivenChecks>()],
        };
    }

    /// <summary>
    /// Only what is about these servers. A window for servers that are all gone goes with them,
    /// rather than turn into one for every server.
    /// </summary>
    public QuietSettings For(IReadOnlySet<Guid> known) => this with
    {
        Snoozes = Snoozes.Where(s => known.Contains(s.ConnectionId)).ToList(),
        Windows = Windows.Select(w => w.ConnectionIds is null ? w : w with { ConnectionIds = w.ConnectionIds.Where(known.Contains).Distinct().ToList() })
                         .Where(w => w.ConnectionIds is not { Count: 0 }).ToList(),
    };
}

/// <summary>How a snooze or a maintenance window is said, the same everywhere.</summary>
public static class QuietText
{
    /// <summary>"14:00" today, "Thu 08:00" within the week, "3 Jan 08:00" after that.</summary>
    public static string Time(DateTime utc, DateTime nowUtc, TimeZoneInfo zone)
    {
        var time = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        var now  = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
        var days = (time.Date - now.Date).Days;
        return time.ToString(days == 0 ? "HH:mm" : days is > 0 and < 7 ? "ddd HH:mm" : "d MMM HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>"until 14:00", "until it ends".</summary>
    public static string Until(DateTime? untilUtc, DateTime nowUtc, TimeZoneInfo zone) =>
        untilUtc is { } until ? $"until {Time(until, nowUtc, zone)}" : "until it ends";

    /// <summary>"In maintenance until 06:00 (Patching): alerts are recorded, not notified."; null when the server isn't.</summary>
    public static string? MaintenanceLine(QuietSettings settings, Guid connectionId, DateTime nowUtc, TimeZoneInfo zone) =>
        settings.Maintenance(connectionId, nowUtc, zone) is { } reason
            ? $"{Reason(reason, nowUtc, zone)}{(reason.Window is { Length: > 0 } name ? $" ({name})" : "")}: alerts are recorded, not notified" +
              (settings.AllNotifiedAnyway.Count == 0 ? "." : $", except {string.Join(", ", settings.AllNotifiedAnyway.Order().Select(i => HealthThresholds.Info(i).Name))}.")
            : null;

    /// <summary>
    /// What marks a server as quiet, so a silent one isn't taken for a healthy one: "MAINTENANCE",
    /// "SNOOZED", "2 SNOOZED", and what that means; null when everything about it is notified.
    /// </summary>
    public static (string Label, string ToolTip)? Mark(QuietSettings settings, Guid connectionId, DateTime nowUtc, TimeZoneInfo zone)
    {
        var maintenance = MaintenanceLine(settings, connectionId, nowUtc, zone);
        var snoozes     = settings.Snoozes.Where(s => s.ConnectionId == connectionId && !s.IsOver(nowUtc)).OrderBy(s => s.Indicator).ToList();
        if (maintenance is null && snoozes.Count == 0)
            return null;

        var snoozed = snoozes.Count == 0 ? null
            : "Snoozed: " + string.Join("; ", snoozes.Select(s => $"{HealthThresholds.Info(s.Indicator).Name} {Until(s.UntilUtc, nowUtc, zone)}" +
                                                                  (s.IncludeCritical ? "" : ", unless critical"))) + ".";
        return (maintenance is not null ? "MAINTENANCE" : snoozes.Count == 1 ? "SNOOZED" : $"{snoozes.Count} SNOOZED",
                string.Join(" ", new[] { maintenance, snoozed }.Where(t => t is not null)));
    }

    /// <summary>"Snoozed until 14:00", "In maintenance until 06:00".</summary>
    public static string Reason(QuietReason reason, DateTime nowUtc, TimeZoneInfo zone) =>
        $"{(reason.IsMaintenance ? "In maintenance" : "Snoozed")} {Until(reason.UntilUtc, nowUtc, zone)}";
}
