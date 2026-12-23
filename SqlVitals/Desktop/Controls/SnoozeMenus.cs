using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SqlVitals.Desktop.ViewModels;

namespace SqlVitals.Desktop.Controls;

/// <summary>Opens an alert's snooze menu (#296) under what was clicked: the Alerts page's and the Overview's.</summary>
internal static class SnoozeMenus
{
    public static ContextMenu Open(FrameworkElement anchor, IReadOnlyList<SnoozeChoice?> choices)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        Fill(menu, choices);
        menu.IsOpen = true;
        return menu;
    }

    private static void Fill(ItemsControl menu, IReadOnlyList<SnoozeChoice?> choices)
    {
        foreach (var choice in choices)
        {
            if (choice is null)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            var item = new MenuItem { Header = choice.Header, IsEnabled = choice.IsEnabled, ToolTip = choice.ToolTip };
            ToolTipService.SetShowOnDisabled(item, true);
            if (choice.More is { } more)
                Fill(item, more);
            else if (choice.Choose is { } choose)
                item.Click += (_, _) => choose();
            menu.Items.Add(item);
        }
    }
}
