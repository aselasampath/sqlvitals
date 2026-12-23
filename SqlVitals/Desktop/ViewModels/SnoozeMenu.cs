using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// Snoozing an alert (#296), the same on the Alerts page and a server's Overview: what its link or
/// button says, and the menu it opens. A snooze is on one check of one server.
/// </summary>
/// <param name="source">The page it's on, for the activity log.</param>
/// <param name="failed">Says that a snooze couldn't be saved.</param>
public sealed class SnoozeMenu(IAlertFeed monitoring, ConnectionSettingsService settings, TimeProvider time, string source, Action<Exception> failed)
{
    /// <summary>What an alert says when nothing keeps it quiet.</summary>
    public const string Offer = "Snooze…";

    private DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    /// <summary>"Snooze…", "Snoozed until 14:00", "In maintenance until 06:00"; for a past alert, "During maintenance" or nothing.</summary>
    public string Text(Alert alert, QuietSettings quiet) =>
        !alert.IsActive ? alert.DuringMaintenance ? "During maintenance" : string.Empty
        : Reason(alert, quiet) is { } reason ? QuietText.Reason(reason, NowUtc, time.LocalTimeZone)
        : Offer;

    /// <summary>What that means, for its tooltip.</summary>
    public string? ToolTip(Alert alert, QuietSettings quiet)
    {
        if (!alert.IsActive)
            return alert.DuringMaintenance ? "It started while its server was in maintenance, so it wasn't notified then." : null;
        var check = HealthThresholds.Info(alert.Indicator).Name;
        return monitoring.WhyNoSnooze(alert.ConnectionId) ?? Reason(alert, quiet) switch
        {
            null                          => $"Stop notifying {check} on this server for a while. The alert is still recorded.",
            { IsMaintenance: true } r     => $"{r.Window}: alerts are recorded, not notified. One still active at the end is notified then.",
            { UntilUtc: null }            => "Not notified until it ends. Click to change it or wake it now.",
            _                             => "Not notified until then; still active, it's notified again. Click to change it or wake it now.",
        };
    }

    /// <summary>How long to snooze it for; for a warning, with critical or without; and Wake now when it's snoozed.</summary>
    public IReadOnlyList<SnoozeChoice?> For(Alert alert)
    {
        if (monitoring.WhyNoSnooze(alert.ConnectionId) is { } why)
            return [new("Can't be snoozed here", why, null)];

        var choices = new List<SnoozeChoice?>();
        if (settings.Load().Quiet.Snooze(alert.ConnectionId, alert.Indicator, NowUtc) is { } snoozed)
        {
            choices.Add(new("Wake now", "Notify this check on this server again from now on.", () => Try(() => settings.RemoveSnoozes([snoozed.Id], source))));
            choices.Add(null);
        }

        // Critical already: a snooze that leaves critical out would do nothing.
        if (alert.Severity == HealthLevel.Critical)
        {
            choices.AddRange(Lengths(alert, includeCritical: true));
            return choices;
        }
        choices.AddRange(Lengths(alert, includeCritical: false));
        choices.Add(null);
        choices.Add(new("Even if it turns critical", "Otherwise, it is notified when it turns critical.", null, Lengths(alert, includeCritical: true)));
        return choices;
    }

    // Read as it's chosen: the menu may have been open for a while.
    private List<SnoozeChoice> Lengths(Alert alert, bool includeCritical) =>
        SnoozeLengths.All.Select(length => new SnoozeChoice(
            SnoozeLengths.Name(length),
            includeCritical ? "Not notified, critical included. Still active at the end, it's notified again."
                            : "Not notified, unless it turns critical. Still active at the end, it's notified again.",
            () => Try(() => settings.Snooze(new AlertSnooze(
                Guid.NewGuid(), alert.ConnectionId, alert.Indicator, alert.Id,
                SnoozeLengths.Until(length, NowUtc, time.LocalTimeZone), includeCritical, NowUtc), source)))).ToList();

    // Why it isn't notified. Not known for one a collector on another PC notifies.
    private QuietReason? Reason(Alert alert, QuietSettings quiet) =>
        monitoring.WhyNoSnooze(alert.ConnectionId) is null
            ? quiet.For(alert.ConnectionId, alert.Indicator, alert.Severity, NowUtc, time.LocalTimeZone)
            : null;

    private void Try(Action change)
    {
        try { change(); }
        catch (Exception ex) { failed(ex); }
    }
}
