using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.ViewModels.Settings;

/// <summary>
/// Maintenance windows in Settings → Alerts &amp; chat (#296): the windows with a form to add or edit
/// one, the checks notified during maintenance all the same, and the alerts snoozed now.
/// </summary>
public sealed partial class MaintenanceSectionViewModel : ObservableObject
{
    private readonly SettingsContext _context;

    internal MaintenanceSectionViewModel(SettingsContext context, ConnectionStore store)
    {
        _context     = context;
        NotifyAnyway = Enum.GetValues<HealthIndicator>().Select(i => new NotifyAnywayItem(i, SaveNotifyAnyway)).ToList();
        Show(store);
    }

    private DateTime NowUtc => _context.Time.GetUtcNow().UtcDateTime;
    private TimeZoneInfo Zone => _context.Time.LocalTimeZone;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWindows))]
    private IReadOnlyList<MaintenanceWindowRow> _windows = [];

    public bool HasWindows => Windows.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSnoozes))]
    private IReadOnlyList<SnoozeRow> _snoozes = [];

    public bool HasSnoozes => Snoozes.Count > 0;

    /// <summary>Every check: ticked, it's notified during maintenance too.</summary>
    public IReadOnlyList<NotifyAnywayItem> NotifyAnyway { get; }

    /// <summary>The form to add or edit a window; null while it's closed.</summary>
    [ObservableProperty]
    private MaintenanceWindowForm? _form;

    /// <summary>What a save, a removal or a wake said.</summary>
    public StatusLine Status { get; } = new();

    /// <summary>Lists what is saved.</summary>
    internal void Show(ConnectionStore store)
    {
        var (now, zone) = (NowUtc, Zone);
        var names = store.Connections.ToDictionary(c => c.Id, c => c.DisplayName);

        Windows = store.Quiet.Windows
            .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(w =>
            {
                var running = w.RunningUntil(now, zone);
                var servers = w.ConnectionIds is not { } ids ? "all servers"
                    : string.Join(", ", ids.Select(id => names.GetValueOrDefault(id, "a removed connection")).Order(StringComparer.CurrentCultureIgnoreCase));
                return new MaintenanceWindowRow(
                    w.Id, w.Name, $"{w.Schedule()} · {servers}",
                    running is { } until                    ? $"Running until {QuietText.Time(until, now, zone)}"
                    : w.NextStart(now, zone) is { } next ? $"Next: {QuietText.Time(next, now, zone)}"
                    : "Over",
                    running is not null,
                    new RelayCommand(() => EditWindow(w.Id)),
                    new RelayCommand(() => RemoveWindow(w)));
            })
            .ToList();

        Snoozes = store.Quiet.Snoozes
            .Where(s => !s.IsOver(now) && names.ContainsKey(s.ConnectionId))
            .OrderBy(s => names[s.ConnectionId], StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Indicator)
            .Select(s =>
            {
                var name = $"{HealthThresholds.Info(s.Indicator).Name} on {names[s.ConnectionId]}";
                return new SnoozeRow(name, QuietText.Until(s.UntilUtc, now, zone) + (s.IncludeCritical ? ", critical too" : ", unless it turns critical"),
                                     new RelayCommand(() => Try("wake it", () =>
                                     {
                                         _context.Service.RemoveSnoozes([s.Id], ActivitySources.Settings);
                                         return $"Woken: {name} is notified again.";
                                     })));
            })
            .ToList();

        foreach (var item in NotifyAnyway)
            item.Show(store.Quiet.NotifyAnyway.Contains(item.Indicator));
    }

    [RelayCommand]
    private void AddWindow() => OpenForm(null, _context.Service.Load());

    private void EditWindow(Guid id)
    {
        var store = _context.Service.Load();
        if (store.Quiet.Windows.FirstOrDefault(w => w.Id == id) is { } window)
            OpenForm(window, store);
    }

    private void OpenForm(MaintenanceWindow? window, ConnectionStore store)
    {
        Form = new MaintenanceWindowForm(window, store.Connections, _context.Time.GetLocalNow().DateTime);
        Status.Clear();
    }

    [RelayCommand]
    private void CloseWindow() => Form = null;

    [RelayCommand]
    private void SaveWindow()
    {
        if (Form is not { } form)
            return;
        var (window, problem) = form.Read(NowUtc, Zone);
        // Its name is what the activity log and the messages call it.
        if (window is { Id: var id, Name: var name } &&
            _context.Service.Load().Quiet.Windows.Any(w => w.Id != id && string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase)))
            (window, problem) = (null, $"There's already a window called {name}. Choose another name.");
        if (window is null)
        {
            form.Message.Show(problem ?? string.Empty, success: false);
            return;
        }
        try
        {
            _context.Service.SaveMaintenanceWindow(window);
        }
        catch (Exception ex)
        {
            form.Message.Show($"Could not save the maintenance window: {ex.Message}", success: false);
            return;
        }
        Form = null;
        Show(_context.Service.Load());
        Status.Show($"Saved \"{window.Name}\": {window.Schedule()}.", success: true);
    }

    private void RemoveWindow(MaintenanceWindow window)
    {
        if (!_context.Dialogs.Confirm(
                $"Remove the maintenance window \"{window.Name}\"?\n\nIf it's running now, it ends, and alerts still active are notified.",
                "Remove Maintenance Window"))
            return;
        Try("remove the window", () =>
        {
            _context.Service.RemoveMaintenanceWindow(window.Id);
            if (Form?.WindowId == window.Id)
                Form = null;
            return $"Removed \"{window.Name}\".";
        });
    }

    private void SaveNotifyAnyway() => Try("save the checks", () =>
    {
        var chosen = NotifyAnyway.Where(i => i.Chosen).Select(i => i.Indicator).ToHashSet();
        _context.Service.SetNotifyAnyway(chosen);
        return chosen.Count == 0 ? "Saved: no check is notified during maintenance." : "Saved: the ticked checks are notified during maintenance too.";
    });

    // The change, what it says, and what is saved after it, done or not.
    private void Try(string what, Func<string> change)
    {
        try
        {
            Status.Show(change(), success: true);
        }
        catch (Exception ex)
        {
            Status.Show($"Could not {what}: {ex.Message}", success: false);
        }
        Show(_context.Service.Load());
    }
}
