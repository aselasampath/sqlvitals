using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Alerts;

/// <summary>
/// Decides which alert changes are notified (#296), between the trackers that raise them and
/// whatever tells people: the Windows notifications and the chat channels. The app and the
/// collector service each have one.
/// <list type="bullet">
/// <item>An alert <b>starting</b> or <b>turning critical</b> while it's snoozed, or its server is
/// in maintenance, is held back.</item>
/// <item>An alert <b>ending</b> always passes: a channel told that it started is told that it
/// ended, and one that wasn't told ignores it.</item>
/// <item>When the snooze or window is over and the alert is still active, it's notified once, as
/// <see cref="AlertChangeKind.StillActive"/>. When someone ends the quiet early, that is only for
/// an alert that was held back: they know about the others.</item>
/// </list>
/// What is held is in memory only. After a restart a new tracker raises what is still happening
/// again, and the saved snoozes and windows hold it back again.
///
/// Not thread-safe: called on the thread alerts are raised on.
/// </summary>
public sealed class AlertGate(TimeZoneInfo zone)
{
    private readonly Dictionary<Guid, Watched> _alerts = new();
    // Snoozes "until it ends" that are over, until the settings no longer have them.
    private readonly HashSet<Guid> _over = new();
    private readonly List<Guid> _toRemove = new();
    // Normal samples in a row of a snoozed check with no active alert.
    private readonly Dictionary<Guid, int> _normal = new();
    private QuietSettings _settings = QuietSettings.None;

    private sealed class Watched
    {
        public required Alert Alert { get; set; }
        public bool Quiet { get; set; }     // as last looked at
        public bool HeldBack { get; set; }  // something about it wasn't notified since it went quiet
    }

    /// <summary>How often <see cref="Due"/> should be asked, so a quiet's end is noticed.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    /// <summary>The settings as last applied, without the snoozes that are over.</summary>
    public QuietSettings Settings => _over.Count == 0 ? _settings : _settings.WithoutSnoozes(_over);

    /// <summary>"in maintenance until 06:00", after a server's name in a heartbeat or stopped watching message; null when it isn't.</summary>
    public string? MaintenanceNote(Guid connectionId, DateTime nowUtc) =>
        _settings.Maintenance(connectionId, nowUtc, zone) is { } reason ? $"in maintenance {QuietText.Until(reason.UntilUtc, nowUtc, zone)}" : null;

    /// <summary>
    /// Takes the snoozes and windows as saved. Returns what is to be notified now: alerts still
    /// active whose quiet is over.
    /// </summary>
    public IReadOnlyList<AlertChange> Apply(QuietSettings settings, DateTime nowUtc)
    {
        // What ran out by itself first: it isn't someone ending it early.
        var due = Due(nowUtc);
        _settings = settings;
        var ids = settings.Snoozes.Select(s => s.Id).ToHashSet();
        _over.IntersectWith(ids);
        foreach (var gone in _normal.Keys.Where(id => !ids.Contains(id)).ToList())
            _normal.Remove(gone);
        return [..due, ..Look(nowUtc, early: true)];
    }

    /// <summary>Servers were removed: their alerts have nobody to be notified to, though their snoozes and windows went with them.</summary>
    public void Keep(IReadOnlySet<Guid> connections)
    {
        foreach (var gone in _alerts.Values.Where(w => !connections.Contains(w.Alert.ConnectionId)).Select(w => w.Alert.Id).ToList())
            _alerts.Remove(gone);
    }

    /// <summary>What of one sample's changes is notified.</summary>
    public IReadOnlyList<AlertChange> Filter(Guid connectionId, IReadOnlyList<AlertChange> changes, DateTime nowUtc)
    {
        var passed = new List<AlertChange>();
        foreach (var change in changes)
        {
            var alert = change.Alert;
            switch (change.Kind)
            {
                case AlertChangeKind.Ended:
                    _alerts.Remove(alert.Id);
                    if (alert.EndReason != AlertEndReason.MonitoringStopped)
                        foreach (var snooze in _settings.Snoozes.Where(s => s.UntilUtc is null && s.ConnectionId == connectionId && s.Indicator == alert.Indicator))
                            End(snooze.Id);
                    passed.Add(change);
                    break;

                case AlertChangeKind.Started or AlertChangeKind.Escalated:
                    var watched = Watch(alert);
                    watched.Quiet = IsQuiet(alert, nowUtc);
                    watched.HeldBack |= watched.Quiet;
                    if (!watched.Quiet)
                    {
                        watched.HeldBack = false;
                        passed.Add(change);
                    }
                    break;

                default:
                    Watch(alert);
                    passed.Add(change);
                    break;
            }
        }
        return passed;
    }

    /// <summary>The alerts whose snooze or window is over and that are still active: each once.</summary>
    public IReadOnlyList<AlertChange> Due(DateTime nowUtc)
    {
        foreach (var over in _settings.Snoozes.Where(s => s.IsOver(nowUtc)))
            End(over.Id);
        return Look(nowUtc, early: false);
    }

    /// <summary>
    /// A server answered. A snooze "until it ends" is over once its check has been normal for as
    /// long as an alert needs to end, with no alert active: the problem ended while SqlVitals was
    /// closed, so no tracker says so.
    /// </summary>
    public void Sampled(Guid connectionId, HealthScore? score, IReadOnlyList<Alert> active, int samples)
    {
        if (score is null)
            return;
        foreach (var snooze in _settings.Snoozes)
        {
            if (snooze.UntilUtc is not null || snooze.ConnectionId != connectionId || _over.Contains(snooze.Id))
                continue;
            var level = score.Checks.FirstOrDefault(c => c.Indicator == snooze.Indicator)?.Level ?? HealthLevel.Unknown;
            if (level is HealthLevel.Warning or HealthLevel.Critical || active.Any(a => a.Indicator == snooze.Indicator))
                _normal.Remove(snooze.Id);
            else if (level == HealthLevel.Healthy && (_normal[snooze.Id] = _normal.GetValueOrDefault(snooze.Id) + 1) >= samples)
                End(snooze.Id);
        }
    }

    /// <summary>These snoozes are over, as a history read by <see cref="EndedInHistory"/> says.</summary>
    public void End(IEnumerable<Guid> snoozes)
    {
        foreach (var id in snoozes.Where(id => _settings.Snoozes.Any(s => s.Id == id)))
            End(id);
    }

    /// <summary>The snoozes that ended since this was last asked, to take out of the settings.</summary>
    public IReadOnlyList<Guid> TakeEnded()
    {
        var ended = _toRemove.ToList();
        _toRemove.Clear();
        return ended;
    }

    /// <summary>
    /// The snoozes "until it ends" whose alert has ended in a history: one another program keeps
    /// (the collector service's, seen from the app), or this one's before a restart.
    /// </summary>
    /// <param name="alerts">The alerts of a server from a time on: <c>HistoryReader.ReadAlerts</c>'s.</param>
    public static IReadOnlyList<Guid> EndedInHistory(QuietSettings settings, Func<Guid, DateTime, IEnumerable<Alert>> alerts) =>
        settings.Snoozes
            .Where(s => s.UntilUtc is null &&
                        // An alert that was already on its way back to normal ends just before the snooze was set.
                        alerts(s.ConnectionId, s.SetUtc.AddHours(-1)).Any(a =>
                            a.Indicator == s.Indicator &&
                            a.EndReason is AlertEndReason.Recovered or AlertEndReason.NoData &&
                            (a.Id == s.AlertId || a.StartedUtc >= s.SetUtc)))
            .Select(s => s.Id).ToList();

    private void End(Guid snooze)
    {
        if (_over.Add(snooze))
            _toRemove.Add(snooze);
        _normal.Remove(snooze);
    }

    private Watched Watch(Alert alert)
    {
        if (_alerts.TryGetValue(alert.Id, out var watched))
            watched.Alert = alert;
        else
            _alerts[alert.Id] = watched = new Watched { Alert = alert };
        return watched;
    }

    // Every active alert against the quiet now: one that was quiet and isn't any more is notified.
    private List<AlertChange> Look(DateTime nowUtc, bool early)
    {
        var changes = new List<AlertChange>();
        foreach (var watched in _alerts.Values)
        {
            var quiet = IsQuiet(watched.Alert, nowUtc);
            if (watched.Quiet && !quiet)
            {
                if (watched.HeldBack || !early)
                    changes.Add(new AlertChange(watched.Alert, AlertChangeKind.StillActive));
                watched.HeldBack = false;
            }
            watched.Quiet = quiet;
        }
        return changes;
    }

    private bool IsQuiet(Alert alert, DateTime nowUtc) =>
        Settings.For(alert.ConnectionId, alert.Indicator, alert.Severity, nowUtc, zone) is not null;
}
