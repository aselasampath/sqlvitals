using System.Globalization;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.Services;

/// <summary>
/// The settings file as the activity log names it (#115): every setting and connection field,
/// as text, under the name Settings shows it by. <see cref="SettingsDiff"/> compares two of these;
/// a secret is listed under a name in <see cref="SettingsDiff.SecretNames"/>, so its value is never
/// logged. A setting added to <see cref="ConnectionStore"/> must be added here to be logged.
/// </summary>
internal static class SettingsActivity
{
    /// <summary>The query text setting's name (#175): a change of it applies to the collector service too.</summary>
    public const string QueryTextSetting = "Store query text in history";

    /// <summary>The pages that always show live data (#257): set on each page's chip, listed in Settings → Cache.</summary>
    public const string AlwaysLiveSetting = "Always show live data";

    public static SettingsSnapshot Snapshot(ConnectionStore store)
    {
        var culture = CultureInfo.InvariantCulture;
        var settings = new List<SettingValue>
        {
            new("Start monitoring automatically", OnOff(store.StartMonitoringAutomatically)),
            new("Command timeout", $"{store.CommandTimeoutSeconds} s"),
            new("History snapshot interval", $"{store.HistoryIntervalMinutes} min"),
            new("History retention", $"{store.HistoryRetentionDays} days"),
            new(QueryTextSetting, QueryTextStorages.Describe(store.QueryTextStorage)),
            new("Alert samples", store.AlertSamples.ToString(culture)),
            new("Keep running in the notification area", OnOff(store.KeepRunningInTray)),
            new("Query regression threshold", string.Format(culture, "{0:0.##}%", store.RegressionThresholdPct)),
            new("Query regression minimum executions", store.RegressionMinExecutions.ToString(culture)),
            new("Backup RPO (full)", Minutes(store.BackupRpo.FullMaxAge)),
            new("Backup RPO (log)", Minutes(store.BackupRpo.LogMaxAge)),
            new("Last clean CHECKDB limit", $"{store.ConfigCheckLimits.CheckDbMaxDays} days"),
            new("Log fragments limit", store.ConfigCheckLimits.LogFragments.ToString(culture)),
            new("File latency threshold (data)", string.Format(culture, "{0:0.##} ms", store.FileLatencyThresholds.DataMs)),
            new("File latency threshold (log)", string.Format(culture, "{0:0.##} ms", store.FileLatencyThresholds.LogMs)),
            new("File I/O refresh", $"{store.FileIoIntervalSeconds} s"),
            new("Processes refresh", $"{store.ProcessesRefreshSeconds} s"),
            new("Processes auto-refresh", OnOff(store.ProcessesAutoRefresh)),
            new("Processes view", store.ProcessesView.ToString()),
            new("Processes group by login", OnOff(store.ProcessesGroupByLogin)),
            new("Query Store charts", string.Join(", ", store.QueryStoreChartMetrics)),
            new("Grid density", store.GridDensity.ToString()),
            new("When monitoring starts", store.WatchChoice switch
            {
                WatchChoice.App     => "Watch in SqlVitals",
                WatchChoice.Service => "Hand to the collector service",
                _                   => "Ask",
            }),
            new("Collector history from another PC", store.CollectorHistoryPath.Length == 0 ? "None" : store.CollectorHistoryPath),
            // Settings → Cache (#257).
            new("Cache slow results", OnOff(store.CacheEnabled)),
            new("Keep cached results", CacheKeepText(store.CacheKeep)),
            new("Cache freshness", store.CacheFreshness.ToString()),
            new("Cache query text, plans and statistics values", OnOff(store.CacheSensitive)),
            new("Cache size limit", $"{store.CacheSizeLimitMb} MB"),
            new(AlwaysLiveSetting, store.AlwaysLivePages.Count == 0
                ? "No page"
                : string.Join(", ", store.AlwaysLivePages.Select(PageName).Order(StringComparer.OrdinalIgnoreCase))),
            // Not the page last open (#141), or the sidebar pinned, collapsed or hidden (#142): layout
            // preferences, which would flood the log.
        };
        settings.AddRange(Thresholds("Health threshold", store.HealthThresholds));
        settings.AddRange(QuietActivity.Values(store.Quiet, store.Connections.ToDictionary(c => c.Id, c => c.DisplayName), TimeZoneInfo.Local));

        var connections = store.Connections.Select(c =>
        {
            var fields = new List<SettingValue>
            {
                new("Name", c.DisplayName),
                new("Server", c.Server.Trim()),
                new("Authentication", c.AuthenticationLabel),
                new("User name", c.UserName.Trim()),
                // Secret: compared, never logged (see SettingsDiff.SecretNames).
                new("Password", c.Password),
                new("Remember password", OnOff(c.SavePassword)),
                new("Database", c.DatabaseLabel),
                new("Encrypt", c.Encrypt.ToString()),
                new("Trust server certificate", OnOff(c.TrustServerCertificate)),
                new("Connection timeout", $"{c.ConnectTimeoutSeconds} s"),
                // Secret: a piece of connection string, which may carry anything.
                new("Additional parameters", c.AdditionalParameters.Trim()),
                new("Monitor in background", OnOff(c.MonitorInBackground)),
                new("Windows notifications", store.NotifiesFor(c.Id) ? "On" : "Muted"),
                new("Own health thresholds", OnOff(c.HealthThresholds is not null)),
            };
            if (c.HealthThresholds is { } own)
                fields.AddRange(Thresholds("Own health threshold", own));
            return new ConnectionSnapshot(c.Id, c.DisplayName, fields);
        }).ToList();

        // Chat channels (#120), by name. "Webhook URL" and "Heartbeat ping URL" (#170) are in
        // SettingsDiff.SecretNames: compared, never logged.
        var names = store.Connections.ToDictionary(c => c.Id, c => c.DisplayName);
        var channels = store.ChatChannels.Select(c => new ConnectionSnapshot(c.Id, c.Name,
        [
            new("Name", c.Name),
            new("Service", ChatServices.Name(c.Service)),
            new("Webhook URL", c.WebhookUrl),
            // Email (#297). "Password" is in SettingsDiff.SecretNames too.
            new("Email server", c.Email is { } server ? $"{server.Host}:{server.Port}" : "None"),
            new("Email encryption", c.Email?.Encryption.ToString() ?? "None"),
            new("Email from", c.Email?.From ?? "None"),
            new("Email to", c.Email is { } email ? string.Join(", ", email.To) : "None"),
            new("User name", c.Email?.UserName ?? string.Empty),
            new("Password", c.Email?.Password ?? string.Empty),
            new("On", OnOff(c.Enabled)),
            new("Connections", c.AllConnections
                ? "All monitored connections"
                : string.Join(", ", c.ConnectionIds.Select(id => names.GetValueOrDefault(id, "a removed connection"))
                                                   .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))),
            new("Post", c.CriticalOnly ? "Critical only" : "Warnings and critical"),
            new("Also post when an alert ends", OnOff(c.PostEnds)),
            new("Heartbeat", c.Heartbeat.Describe()),
            new("Heartbeat ping URL", c.HeartbeatPingUrl),
        ])).ToList();

        return new SettingsSnapshot(settings, connections, channels);
    }

    /// <summary>A connection's one-line description for Connection added, without credentials.</summary>
    public static Func<ConnectionSnapshot, string?> Describe(ConnectionStore store) =>
        snapshot => store.Connections.FirstOrDefault(c => c.Id == snapshot.Id)?.Summary;

    // Each check's thresholds, disk free's GB ones (#174), then how page life expectancy is judged and each check's weight
    // (#173): "Health threshold: Page life expectancy scaling" → "Per 4 GB of buffer pool",
    // "Health weight: CPU" → "20".
    private static IEnumerable<SettingValue> Thresholds(string prefix, HealthThresholds thresholds) =>
        HealthThresholds.Indicators.Select(info =>
        {
            var t = thresholds.Get(info.Indicator);
            return new SettingValue($"{prefix}: {info.Name}",
                                    $"warning {Level(t.Warning, info.Unit)}, critical {Level(t.Critical, info.Unit)}");
        })
        .Append(new SettingValue($"{prefix}: {HealthThresholds.DiskFreeGbInfo.Name}",
                                 $"warning {Level(thresholds.DiskFreeGbOrDefault.Warning, " GB")}, " +
                                 $"critical {Level(thresholds.DiskFreeGbOrDefault.Critical, " GB")}"))
        .Append(new SettingValue($"{prefix}: Page life expectancy scaling",
                                 thresholds.ScalesPageLifeExpectancy ? "Per 4 GB of buffer pool" : "Fixed"))
        .Concat(HealthThresholds.Indicators.Select(info => new SettingValue(
            $"{prefix.Replace("threshold", "weight", StringComparison.Ordinal)}: {info.Name}",
            thresholds.Weight(info.Indicator).ToString(CultureInfo.InvariantCulture))));

    private static string Level(double? value, string unit) =>
        value is { } v ? string.Format(CultureInfo.InvariantCulture, "{0:0.##}{1}", v, unit) : "off";

    private static string Minutes(TimeSpan span) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0} min", span.TotalMinutes);

    private static string OnOff(bool value) => value ? "On" : "Off";

    /// <summary>"Between sessions, until they expire", as Settings → Cache says it.</summary>
    public static string CacheKeepText(CacheKeep keep) => keep == CacheKeep.WhileOpen
        ? "Only while SqlVitals is open"
        : "Between sessions, until they expire";

    /// <summary>A page's name in the sidebar, by its tag: "Index Health"; the tag for one no longer there.</summary>
    public static string PageName(string tag) => NavMenu.AllPages.FirstOrDefault(p => p.Tag == tag)?.Label ?? tag;}
