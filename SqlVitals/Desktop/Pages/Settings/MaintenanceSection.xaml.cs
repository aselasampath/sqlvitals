using System.Windows.Controls;
using System.Windows.Threading;
using SqlVitals.Desktop.ViewModels.Settings;

namespace SqlVitals.Desktop.Pages.Settings;

/// <summary>
/// Maintenance windows and snoozed alerts in Settings → Alerts &amp; chat (#296), bound to
/// <see cref="MaintenanceSectionViewModel"/>: the code-behind only shows the form as it opens.
/// </summary>
internal partial class MaintenanceSection : UserControl
{
    public MaintenanceSection(MaintenanceSectionViewModel model)
    {
        DataContext = model;
        InitializeComponent();
        // Once the form has laid out its boxes for the window just opened.
        WindowForm.IsVisibleChanged += (_, _) =>
        {
            if (WindowForm.IsVisible)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    WindowForm.BringIntoView();
                    TxtWindowName.Focus();
                });
        };
    }
}
