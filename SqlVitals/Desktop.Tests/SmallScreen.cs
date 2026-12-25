using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The tests' windows on a screen as small as a CI runner's, 1024 × 768 (#320). Windows makes no window
/// larger than the screen, so a page of 1400 px was cut off there and whole on a developer's PC.
/// </summary>
internal static class SmallScreen
{
    /// <summary>The window as large as the runner's screen allows, on any PC: what fails there fails here.</summary>
    public static Window Capped(this Window window)
    {
        window.MaxWidth  = 1024;
        window.MaxHeight = 768;
        return window;
    }

    /// <summary>
    /// What to draw for a picture of the element. A page larger than its window is clipped to it, and the
    /// rest of its picture would be empty. What the page holds has the page's own size and no such clip.
    /// </summary>
    public static Visual Whole(FrameworkElement element) =>
        element is Page && VisualTreeHelper.GetChildrenCount(element) > 0 ? (Visual)VisualTreeHelper.GetChild(element, 0) : element;
}
