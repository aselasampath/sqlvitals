using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.WPF;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Helpers;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Services.Wpf;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels.Windows;
using SqlVitals.Desktop.Windows;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The theme switched with everything on screen that stays there (#320): the shell, every shared
/// control on a page, and the three windows, which stay open beside the main one. Nothing may keep a
/// colour of the theme before. (The page itself is Settings, which the shell then opens again.)
/// To look at: %TEMP%\SqlVitalsTests\page-template-rollout\switched-*.png.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class ThemeSwitchTests
{
    [Fact]
    public void ThePageTheShellAndTheOpenWindows_AllTakeTheNewColours() => UiThread.Run(() =>
    {
        using var restored = MergedPagesTests.Themed("LightTheme");
        var app = Application.Current.Resources;
        var themes    = new WpfThemeService(() => app);
        var clipboard = new FakeClipboard();
        var files     = new FakeFileDialogs();
        var dialogs   = new FakeDialogService();

        var shell = new WorkspaceShell { Animate = false };
        shell.ViewModel.Restore(SidebarMode.Pinned, 1320);
        var page = new StackPanel { Children = { new TopBar() } };
        foreach (var control in ControlGalleryTests.Gallery())
            page.Children.Add(control);
        Grid.SetColumn(page, 1);
        shell.Children.Add(page);

        var query = new QueryStoreQueryViewModel(new FakeRepository
        {
            GetQueryStoreQueryDetailsAsync = (_, _) => Task.FromResult(new QueryStoreQueryDetails(new QueryStoreQueryInfo(42, 0, null, "SELECT 1"),
                [new QueryStorePlanInterval(DateTime.UtcNow.AddHours(-3), 7, 0, QueryStoreTotals.Zero with { Executions = 10, DurationUs = 20_000 }, null, null)],
                [new QueryStorePlanState(7, IsForced: true, 0, null)])),
        }, 42, QueryStorePeriod.Last24Hours, new QueryStoreStatus("SalesDb", null, QueryStoreFeatures.None), dialogs, clipboard);
        Window[] windows =
        [
            new Window { Content = shell },
            new SqlScriptWindow(new SqlScriptViewModel(new SqlScript("Update Statistics", "Check the tables first.", "UPDATE STATISTICS dbo.Orders;", "u.sql"), clipboard, files, dialogs)),
            new QueryExecutionPlanWindow(new QueryPlanViewModel(ScrollBarTests.WidePlan(), "SELECT 1", "Execution plan · query 42", clipboard, files, dialogs)),
            new QueryStoreQueryWindow(query, themes),
        ];
        windows[0].SetResourceReference(Control.BackgroundProperty, "BgDeep");
        try
        {
            foreach (var window in windows)
            {
                (window.Left, window.Top, window.Width, window.Height) = (-20_000, -20_000, 1320, 820);
                (window.ShowActivated, window.ShowInTaskbar, window.WindowStartupLocation) = (false, false, WindowStartupLocation.Manual);
                window.Show();
            }
            UiThread.Wait(query.LoadAsync());
            Settle();

            var light = Brushes(app);
            var shown = windows.Sum(w => Painted(w).Count(p => light.ContainsKey(p.Brush)));
            Assert.True(shown > 300, $"Only {shown} of the theme's brushes found on screen: has the search stopped working?");

            themes.Set(AppTheme.Dark);
            Settle();
            UiThread.Wait(Task.Delay(1500));   // the chart fades its new colours in

            for (var i = 0; i < windows.Length; i++)
                TemplateRolloutTests.Render(windows[i], $"switched-{i}.png");
            var kept = windows
                .SelectMany(w => Painted(w).Where(p => light.ContainsKey(p.Brush)).Select(p => $"{w.GetType().Name}: {p.What} is still the light theme's {light[p.Brush]}"))
                .Distinct().ToList();
            Assert.True(kept.Count == 0, "Name the brush with DynamicResource, or SetResourceReference in code:\n" + string.Join('\n', kept));

            // The chart is drawn, not made of elements.
            var chart = UiThread.Find<CartesianChart>(windows[3]).Single();
            Assert.Equal(ChartTheme.AxisColor, ((SolidColorPaint)chart.LegendTextPaint!).Color);
            Assert.All(chart.XAxes.Concat(chart.YAxes), axis => Assert.Equal(ChartTheme.AxisColor, ((SolidColorPaint)axis.LabelsPaint!).Color));
        }
        finally
        {
            foreach (var window in windows)
                window.Close();
            app.Remove(LoadingPlaceholder.GridBackgroundKey);   // the service made it; the page tests' application has none
        }

        void Settle()
        {
            UiThread.Wait(Task.Delay(150));
            foreach (var window in windows)
                window.UpdateLayout();
        }
    });

    // The theme's own brushes, by the object: two keys can have the same colour in both themes.
    private static Dictionary<Brush, string> Brushes(ResourceDictionary app)
    {
        var brushes = new Dictionary<Brush, string>(ReferenceEqualityComparer.Instance);
        foreach (var theme in app.MergedDictionaries)
            foreach (var key in theme.Keys)
                if (theme[key] is Brush brush)
                    brushes[brush] = key.ToString()!;
        return brushes;
    }

    private static IEnumerable<(Brush Brush, string What)> Painted(DependencyObject root)
    {
        foreach (var element in UiThread.Find<FrameworkElement>(root).Prepend((FrameworkElement)root))
        {
            (string Name, Brush? Brush)[] own = element switch
            {
                TextBoxBase t => [("Background", t.Background), ("Foreground", t.Foreground), ("BorderBrush", t.BorderBrush), ("CaretBrush", t.CaretBrush)],
                DataGrid g    => [("Background", g.Background), ("Foreground", g.Foreground), ("RowBackground", g.RowBackground), ("AlternatingRowBackground", g.AlternatingRowBackground), ("HorizontalGridLinesBrush", g.HorizontalGridLinesBrush)],
                Control c     => [("Background", c.Background), ("Foreground", c.Foreground), ("BorderBrush", c.BorderBrush)],
                Border b      => [("Background", b.Background), ("BorderBrush", b.BorderBrush)],
                Panel p       => [("Background", p.Background)],
                TextBlock t   => [("Foreground", t.Foreground), ("Background", t.Background), .. t.Inlines.OfType<Run>().Select(r => ("Run's Foreground", r.Foreground))],
                Shape s       => [("Fill", s.Fill), ("Stroke", s.Stroke)],
                _             => [],
            };
            var name = element.Name.Length > 0 ? $"{element.GetType().Name} {element.Name}" : element is TextBlock { Text.Length: > 0 } text ? $"TextBlock \"{text.Text}\"" : element.GetType().Name;
            foreach (var (property, brush) in own)
                if (brush is not null)
                    yield return (brush, $"{property} of {name}");
        }
    }
}
