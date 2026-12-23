using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Alerts;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// The form in Settings → Alerts &amp; chat to add or edit a maintenance window (#296), as typed.
/// Made for the window it edits, and closed again with it.
/// </summary>
public sealed partial class MaintenanceWindowForm : ObservableObject
{
    private static readonly double[] LengthHours = [0.5, 1, 1.5, 2, 3, 4, 6, 8, 10, 12, 24, 48, 72, 168];

    private readonly MaintenanceWindow? _saved;

    /// <param name="window">The saved window; null for a new one.</param>
    /// <param name="connections">The saved connections, for its tick boxes.</param>
    /// <param name="today">The date a new window that happens once starts on, before another is picked.</param>
    internal MaintenanceWindowForm(MaintenanceWindow? window, IEnumerable<ConnectionSettings> connections, DateTime today)
    {
        _saved          = window;
        Title           = window is null ? "New maintenance window" : $"Edit maintenance window — {window.Name}";
        _name           = window?.Name ?? string.Empty;
        _allConnections = window is not { ConnectionIds: not null };
        _weekly         = window is not { Date: not null };
        _date           = window?.Date?.ToDateTime(TimeOnly.MinValue) ?? today.Date;
        _startText      = MaintenanceWindow.Clock(window?.Start ?? TimeSpan.FromHours(22));
        _length         = window?.Length ?? TimeSpan.FromHours(4);
        Connections = connections
            .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ChatConnectionItem(c.Id, c.DisplayName) { Chosen = window?.ConnectionIds?.Contains(c.Id) == true })
            .ToList();
        Days = MaintenanceWindow.Week.Select(d => new MaintenanceDayItem(d) { Chosen = window?.Days.Contains(d) == true }).ToList();
        // A length set with the collector's command, which isn't one of these, is offered too.
        LengthChoices = LengthHours.Select(TimeSpan.FromHours).Append(_length).Distinct().Order()
                                   .Select(l => new Choice<TimeSpan>(l, MaintenanceWindow.LengthText(l))).ToList();
    }

    /// <summary>The window being edited; null for a new one.</summary>
    public Guid? WindowId => _saved?.Id;

    public string Title { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlyChosen))]
    private bool _allConnections;

    public bool OnlyChosen
    {
        get => !AllConnections;
        set => AllConnections = !value;
    }

    public IReadOnlyList<ChatConnectionItem> Connections { get; }

    /// <summary>Every week on the days ticked; otherwise once, on <see cref="Date"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Once))]
    private bool _weekly;

    public bool Once
    {
        get => !Weekly;
        set => Weekly = !value;
    }

    public IReadOnlyList<MaintenanceDayItem> Days { get; }

    [ObservableProperty]
    private DateTime? _date;

    /// <summary>"22:00", on this PC's clock.</summary>
    [ObservableProperty]
    private string _startText;

    [ObservableProperty]
    private TimeSpan _length;

    public IReadOnlyList<Choice<TimeSpan>> LengthChoices { get; }

    /// <summary>What Save said, under the form.</summary>
    public StatusLine Message { get; } = new();

    /// <summary>The window as typed, or why it can't be saved.</summary>
    internal (MaintenanceWindow? Window, string? Problem) Read(DateTime nowUtc, TimeZoneInfo zone)
    {
        var name = Name.Trim();
        if (name.Length == 0)
            return (null, "Enter a name for the window, e.g. Monthly patching.");
        if (!QuietData.TryTime(StartText, out var start))
            return (null, "Enter the start as a time of day, such as 22:00.");
        if (Once && Date is null)
            return (null, "Choose the date it starts on.");

        var window = new MaintenanceWindow(
            WindowId ?? Guid.NewGuid(), name,
            AllConnections ? null : Connections.Where(c => c.Chosen).Select(c => c.Id).ToList(),
            Once ? DateOnly.FromDateTime(Date!.Value) : null,
            Once ? [] : Days.Where(d => d.Chosen).Select(d => d.Day).ToList(),
            start, Length);
        return window.Problem is { } problem                                                          ? (null, problem)
             : window.RunningUntil(nowUtc, zone) is null && window.NextStart(nowUtc, zone) is null ? (null, "That time has already passed. Choose a later date.")
             : (window, null);
    }
}
