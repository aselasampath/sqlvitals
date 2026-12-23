using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Alerts;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>A day of the week in a maintenance window's form (#296).</summary>
public sealed partial class MaintenanceDayItem(DayOfWeek day) : ObservableObject
{
    public DayOfWeek Day       { get; } = day;
    public string    ShortName { get; } = MaintenanceWindow.ShortDay(day);
    public string    Name      { get; } = CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day);

    [ObservableProperty]
    private bool _chosen;
}
