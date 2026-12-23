using System.Windows.Input;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>A snooze in Settings → Alerts &amp; chat (#296): "Blocking on Sales-Prod", "until 14:00, unless it turns critical", and Wake.</summary>
public sealed record SnoozeRow(string Name, string Detail, ICommand Wake)
{
    public string WakeName => $"Wake {Name}";
}
