using System.Globalization;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Alerts;

/// <summary>Snoozes and maintenance windows as the activity log names them (#296), in the app and the collector service.</summary>
public static class QuietActivity
{
    public const string SnoozePrefix     = "Snooze: ";
    public const string WindowPrefix     = "Maintenance window: ";
    public const string NotifyAnywayName = "Notify during maintenance";

    /// <summary>Whether a setting's change is one of these, so it goes to the collector service too.</summary>
    public static bool Is(string? setting) =>
        setting is not null && (setting == NotifyAnywayName || setting.StartsWith(SnoozePrefix, StringComparison.Ordinal) ||
                                setting.StartsWith(WindowPrefix, StringComparison.Ordinal));

    public static IEnumerable<SettingValue> Values(QuietSettings quiet, IReadOnlyDictionary<Guid, string> names, TimeZoneInfo zone)
    {
        // Two with one name (servers called the same, windows written by hand) are told apart:
        // the changes are found by name, and one that isn't found isn't applied either.
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var value in Named(quiet, names, zone))
        {
            var count = seen[value.Name] = seen.GetValueOrDefault(value.Name) + 1;
            yield return count == 1 ? value : value with { Name = $"{value.Name} ({count})" };
        }
    }

    private static IEnumerable<SettingValue> Named(QuietSettings quiet, IReadOnlyDictionary<Guid, string> names, TimeZoneInfo zone)
    {
        string Name(Guid id) => names.TryGetValue(id, out var name) ? name : "a removed server";

        foreach (var s in quiet.Snoozes)
            yield return new SettingValue(
                $"{SnoozePrefix}{HealthThresholds.Info(s.Indicator).Name} on {Name(s.ConnectionId)}",
                (s.UntilUtc is { } until
                    ? "until " + TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(until, DateTimeKind.Utc), zone)
                                             .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "until it ends") +
                (s.IncludeCritical ? ", critical too" : ""));

        foreach (var w in quiet.Windows)
            yield return new SettingValue(
                $"{WindowPrefix}{w.Name}",
                $"{w.Schedule()}, {(w.ConnectionIds is null ? "all servers" : string.Join(", ", w.ConnectionIds.Select(Name)))}");

        yield return new SettingValue(NotifyAnywayName, quiet.AllNotifiedAnyway.Count == 0
            ? "No check"
            : string.Join(", ", quiet.AllNotifiedAnyway.Order().Select(i => HealthThresholds.Info(i).Name)));
    }
}
