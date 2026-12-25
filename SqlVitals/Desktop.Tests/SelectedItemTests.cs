using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.ExecutionPlans;
using Path = System.IO.Path;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The item picked in a list or a tree (#320) has the app's selection colour, as a grid's row has.
/// Windows' own is blue with the keyboard on it and grey without: neither can muted text be read on.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class SelectedItemTests
{
    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    private static Color Theme(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    // With the keyboard on it and without: Windows' templates have a colour for each.
    private static void AssertSelection(Page page, Control item, FrameworkElement header, double x)
    {
        var wash = Theme("SelectionWash");
        byte Mixed(byte over, byte under) => (byte)Math.Round(over * wash.A / 255.0 + under * (255 - wash.A) / 255.0);
        var card = Theme("BgCard");
        var expected = Color.FromRgb(Mixed(wash.R, card.R), Mixed(wash.G, card.G), Mixed(wash.B, card.B));

        foreach (var focused in new[] { true, false })
        {
            if (focused)
                item.Focus();
            else
                Keyboard.ClearFocus();
            Assert.Equal(focused, item.IsKeyboardFocused);
            page.UpdateLayout();
            var seen = new ControlPicture(page).At(header, x, header.ActualHeight / 2);
            Assert.True(Math.Abs(seen.R - expected.R) <= 2 && Math.Abs(seen.G - expected.G) <= 2 && Math.Abs(seen.B - expected.B) <= 2,
                        $"Selected, {(focused ? "with" : "without")} the keyboard: {seen}, not {expected}.");
        }
        Assert.Equal(Theme("TextPrimary"), ((SolidColorBrush)item.Foreground).Color);
    }

    [Theory, MemberData(nameof(Themes))]
    public void AWaitCategory(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = QueryStoreScrollingTests.Page(new ConnectionSettingsService(Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"))), categories: 3, rows: 2);
        TemplateRolloutTests.Hosted(page, page.ViewModel.RefreshAsync, null, () =>
        {
            page.Tabs.SelectedItem = page.TabWaits;
            UiThread.Wait(page.ViewModel.TabLoaded);
            page.ViewModel.SelectedWaitBar = page.ViewModel.WaitBars[0];
            page.UpdateLayout();
            var item = UiThread.Find<ListBoxItem>(page.WaitCategoriesList).First();
            Assert.True(item.IsSelected);
            AssertSelection(page, item, item, x: 3);
        }, width: 1060, height: 700);
    });

    [Theory, MemberData(nameof(Themes))]
    public void AnOperatorsProperty(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var view = new ExecutionPlanView();
        view.Show(ShowplanParser.Parse(ScrollBarTests.WidePlan()), "none");
        var page = new Page { Content = view };
        page.SetResourceReference(Control.BackgroundProperty, "BgDeep");
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, null, () =>
        {
            view.PropertiesTree.ItemsSource = new[]
            {
                new PlanProperty("Estimated rows", "10", []),
                new PlanProperty("Output", "2 columns", [new PlanProperty("Column", "Id", [])]),
            };
            page.UpdateLayout();
            var items = UiThread.Find<TreeViewItem>(view.PropertiesTree).ToList();
            Assert.Equal(2, items.Count);   // the nested one is closed

            // Its arrow opens it; one with nothing inside has none.
            static ToggleButton Arrow(TreeViewItem item) => (ToggleButton)item.Template.FindName("Expander", item);
            Assert.False(Arrow(items[0]).IsVisible);
            Assert.True(Arrow(items[1]).IsVisible);
            TemplateRolloutTests.Click(Arrow(items[1]));
            Assert.True(items[1].IsExpanded);
            page.UpdateLayout();
            items = UiThread.Find<TreeViewItem>(view.PropertiesTree).ToList();
            Assert.Equal(3, items.Count);
            Assert.True(items[2].IsVisible);

            // The keyboard's edge is round the open item's own line, not all inside it.
            Assert.Null(items[1].FocusVisualStyle);
            var line = (Border)items[1].Template.FindName("Bd", items[1]);
            Assert.True(line.ActualHeight < items[1].ActualHeight - 10);
            Assert.Equal(new Thickness(1), line.BorderThickness);
            items[1].Focus();
            Assert.Equal(Theme("FocusRing"), ((SolidColorBrush)line.BorderBrush).Color);
            Keyboard.ClearFocus();
            Assert.NotEqual(Theme("FocusRing"), ((SolidColorBrush)line.BorderBrush).Color);

            items[0].IsSelected = true;
            var header = UiThread.Find<ContentPresenter>(items[0]).First();
            AssertSelection(page, items[0], header, x: -1);   // beside the text, in its padding
            TemplateRolloutTests.Render(page, $"selected-property-{theme}.png");
        }, width: 1060, height: 700);
    });
}
