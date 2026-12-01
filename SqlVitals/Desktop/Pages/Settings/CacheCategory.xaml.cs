using System.Windows.Controls;
using SqlVitals.Desktop.ViewModels.Settings;

namespace SqlVitals.Desktop.Pages.Settings;

/// <summary>Settings → Cache (#257), bound to its <see cref="CacheCategoryViewModel"/>. No logic here.</summary>
internal partial class CacheCategory : UserControl
{
    public CacheCategory(CacheCategoryViewModel model)
    {
        ViewModel   = model;
        DataContext = model;
        InitializeComponent();

        Loaded   += (_, _) => model.Activate();
        Unloaded += (_, _) => model.Deactivate();
    }

    public CacheCategoryViewModel ViewModel { get; }
}
