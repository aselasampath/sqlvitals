using System.Globalization;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Alerts;

/// <summary>
/// <see cref="QuietSettings"/> as the app's settings file and the collector service's
/// collector.json have it (#296): times and names as text, so someone can write a window by hand,
/// and one that can't be read is left out rather than losing the whole file.
/// </summary>
public sealed class QuietData
{
    public List<SnoozeData>? Snoozes      { get; set; }
    public List<WindowData>? Windows      { get; set; }
    /// <summary>Checks notified during maintenance all the same: "DiskFree".</summary>
    public List<string>?     NotifyAnyway { get; set; }
    /// <summary>In the collector service's settings: the same, from each app that gave it some.</summary>
    public List<ChecksData>? GivenAnyway  { get; set; }

    public sealed class ChecksData
    {
        public string?       From   { get; set; }
        public List<string>? Checks { get; set; }
    }

    public sealed class SnoozeData
    {
        public Guid      Id              { get; set; }
        public Guid      Server          { get; set; }
        public string?   Check           { get; set; }
        public Guid?     Alert           { get; set; }
        /// <summary>Missing: until the alert ends.</summary>
        public DateTime? UntilUtc        { get; set; }
        public bool      IncludeCritical { get; set; }
        public DateTime  SetUtc          { get; set; }
        public string?   From            { get; set; }
    }

    public sealed class WindowData
    {
        public Guid          Id      { get; set; }
        public string?       Name    { get; set; }
        /// <summary>The servers' ids; missing for every server.</summary>
        public List<Guid>?   Servers { get; set; }
        /// <summary>"2026-12-24", for a window that happens once.</summary>
        public string?       Date    { get; set; }
        /// <summary>"Monday"…, for a weekly one.</summary>
        public List<string>? Days    { get; set; }
        /// <summary>"22:00", local time.</summary>
        public string?       Start   { get; set; }
        public int           Minutes { get; set; }
        public string?       From    { get; set; }
    }

    /// <summary>Null when there's nothing to save.</summary>
    /// <param name="unread">Windows that couldn't be read, saved back as they were.</param>
    public static QuietData? From(QuietSettings settings, IReadOnlyList<WindowData>? unread = null) =>
        settings.IsEmpty && unread is not { Count: > 0 } ? null : new QuietData
    {
        Snoozes = settings.Snoozes.Count == 0 ? null : settings.Snoozes.Select(s => new SnoozeData
        {
            Id = s.Id, Server = s.ConnectionId, Check = s.Indicator.ToString(), Alert = s.AlertId, UntilUtc = s.UntilUtc,
            IncludeCritical = s.IncludeCritical, SetUtc = s.SetUtc, From = s.From,
        }).ToList(),
        Windows = settings.Windows.Count + (unread?.Count ?? 0) == 0 ? null : settings.Windows.Select(w => new WindowData
        {
            Id      = w.Id,
            Name    = w.Name,
            Servers = w.ConnectionIds?.ToList(),
            Date    = w.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Days    = w.Date is null ? w.Days.Select(d => d.ToString()).ToList() : null,
            Start   = MaintenanceWindow.Clock(w.Start),
            Minutes = (int)w.Length.TotalMinutes,
            From    = w.From,
        }).Concat(unread ?? []).ToList(),
        NotifyAnyway = settings.NotifyAnyway.Count == 0 ? null : Names(settings.NotifyAnyway),
        GivenAnyway  = settings.GivenAnyway.Count == 0 ? null
            : settings.GivenAnyway.Select(g => new ChecksData { From = g.From, Checks = Names(g.Checks) }).ToList(),
    };

    private static List<string> Names(IEnumerable<HealthIndicator> checks) => checks.Order().Select(i => i.ToString()).ToList();

    /// <summary>The settings it holds, for the servers that are saved.</summary>
    /// <param name="problems">What was left out, and why, in words.</param>
    /// <param name="unread">The windows left out, to save back as they were.</param>
    public static QuietSettings Read(QuietData? data, IReadOnlySet<Guid> known, ICollection<string>? problems = null,
                                     ICollection<WindowData>? unread = null)
    {
        if (data is null)
            return QuietSettings.None;

        var snoozes = new List<AlertSnooze>();
        foreach (var s in data.Snoozes ?? [])
            if (s is not null && TryName<HealthIndicator>(s.Check, out var check))
                snoozes.Add(new AlertSnooze(s.Id == Guid.Empty ? Guid.NewGuid() : s.Id, s.Server, check, s.Alert, Utc(s.UntilUtc),
                                            s.IncludeCritical, Utc(s.SetUtc)!.Value, s.From));

        var windows = new List<MaintenanceWindow>();
        foreach (var w in data.Windows ?? [])
        {
            if (w is null)
                continue;
            var name = string.IsNullOrWhiteSpace(w.Name) ? "Maintenance" : w.Name.Trim();
            if (Window(w, name, out var why) is { } window)
                // Copied by hand, id and all: one of its own, so removing one doesn't remove both.
                windows.Add(windows.Any(other => other.Id == window.Id) ? window with { Id = StableId($"{windows.Count}|{name}", w) } : window);
            else
            {
                problems?.Add($"The maintenance window \"{name}\" isn't used: {why}");
                unread?.Add(w);
            }
        }

        var anyway = new HashSet<HealthIndicator>();
        foreach (var text in data.NotifyAnyway ?? [])
            if (TryName<HealthIndicator>(text, out var check))
                anyway.Add(check);
            else
                problems?.Add($"There's no check called \"{text}\" to notify during maintenance.");

        return new QuietSettings(snoozes, windows, anyway)
        {
            GivenAnyway = (data.GivenAnyway ?? []).Where(g => g?.From is not null)
                .Select(g => new GivenChecks(g.From!, (g.Checks ?? []).Where(c => TryName<HealthIndicator>(c, out _))
                                                                      .Select(c => Enum.Parse<HealthIndicator>(c, ignoreCase: true)).ToHashSet()))
                .Where(g => g.Checks.Count > 0).ToList(),
        }.For(known);
    }

    private static MaintenanceWindow? Window(WindowData data, string name, out string why)
    {
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(data.Date))
        {
            if (!DateOnly.TryParseExact(data.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                why = $"its date must be like 2026-12-24, not \"{data.Date}\".";
                return null;
            }
            date = day;
        }

        var days = new List<DayOfWeek>();
        foreach (var text in date is null ? data.Days ?? [] : [])
        {
            if (!TryName<DayOfWeek>(text, out var day))
            {
                why = $"there's no day called \"{text}\".";
                return null;
            }
            if (!days.Contains(day))
                days.Add(day);
        }

        if (!TryTime(data.Start, out var start))
        {
            why = $"its start must be a time like 22:00, not \"{data.Start}\".";
            return null;
        }

        var window = new MaintenanceWindow(data.Id == Guid.Empty ? StableId(name, data) : data.Id, name, data.Servers?.ToList(),
                                           date, days, start, TimeSpan.FromMinutes(data.Minutes), data.From);
        // A window for no server: said as such, not as one for all of them.
        why = window.Problem ?? string.Empty;
        return window.Problem is null ? window : null;
    }

    /// <summary>"22:00" or "9:30".</summary>
    public static bool TryTime(string? text, out TimeSpan time)
    {
        var isTime = TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed);
        time = parsed.ToTimeSpan();
        return isTime;
    }

    // By name only: "3" isn't a check.
    private static bool TryName<T>(string? text, out T value) where T : struct, Enum =>
        Enum.TryParse(text?.Trim(), ignoreCase: true, out value) && Enum.IsDefined(value) && !char.IsDigit(text!.Trim()[0]);

    private static DateTime? Utc(DateTime? time) => time switch
    {
        null                            => null,
        { Kind: DateTimeKind.Local } t  => t.ToUniversalTime(),
        { } t                           => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };

    // Written by hand without an id: the same one at every read.
    private static Guid StableId(string name, WindowData w) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"window|{name}|{w.Date}|{string.Join(",", w.Days ?? [])}|{w.Start}|{w.Minutes}|{string.Join(",", w.Servers ?? [])}")).AsSpan(0, 16));
}
