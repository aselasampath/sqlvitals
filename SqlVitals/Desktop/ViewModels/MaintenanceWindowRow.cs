using System.Windows.Input;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>A maintenance window in Settings → Alerts &amp; chat (#296): when, for which servers, and whether it's running.</summary>
/// <param name="Status">"Running until 06:00", "Next: Sat 22:00", "Over".</param>
public sealed record MaintenanceWindowRow(Guid Id, string Name, string Detail, string Status, bool IsRunning, ICommand Edit, ICommand Remove)
{
    public string EditName   => $"Edit {Name}";
    public string RemoveName => $"Remove {Name}";
}
