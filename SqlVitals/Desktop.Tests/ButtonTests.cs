using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Helpers;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels.Windows;
using SqlVitals.Desktop.Windows;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The app's buttons (#320): each has a template of the app's, as Windows' turns light blue under
/// the mouse whatever the theme; can be read with the mouse on it; and has the ring when the
/// keyboard moved to it, not after a click.
/// To look at: %TEMP%\SqlVitalsTests\page-template-rollout\ring-*.png and hover-*.png.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class ButtonTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));

    private ConnectionSettingsService Settings() => new(_dir);

    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    private static Color Theme(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    // ── Every button has a template of the app's ─────────────────────────

    /// <summary>Those the text colours' pull request (#320, part 4) gives SecondaryButton. Empty it when that is merged.</summary>
    private static readonly string[] WindowsTemplateUntilPart4 =
    [
        "Controls/ProcessMapControl.xaml: Show Legend",
        "Pages/ExportPage.xaml: BtnSelectAll", "Pages/ExportPage.xaml: BtnSelectNone", "Pages/ExportPage.xaml: …",
        "Pages/WaitsPage.xaml: BtnTopWaits", "Pages/WaitsPage.xaml: BtnClearAll",
    ];

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Xaml(string file) => XDocument.Load(Path.Combine(DesktopSource.Dir, file));

    private static bool IsButton(string? type) => type is "Button" or "ToggleButton" or "RepeatButton";

    // A file's styles by key, then those it merges, then the shared ones: as a page finds them.
    private static bool KeyHasTemplate(string file, string key)
    {
        var merged = Xaml(file).Descendants().Where(e => e.Name.LocalName == "ResourceDictionary").Select(e => e.Attribute("Source")?.Value)
            .OfType<string>().Select(s => s.Split(";component/")[^1]).Where(s => File.Exists(Path.Combine(DesktopSource.Dir, s)));
        foreach (var at in merged.Prepend(file).Append("Styles/Controls.xaml").Append("Controls/SidebarStyles.xaml"))
            if (Xaml(at).Descendants().FirstOrDefault(e => e.Name.LocalName == "Style" && e.Attribute(X + "Key")?.Value == key) is { } style)
                return StyleHasTemplate(at, style);
        return false;
    }

    private static bool StyleHasTemplate(string file, XElement style) =>
        style.Elements().Any(e => e.Name.LocalName == "Setter" && e.Attribute("Property")?.Value == "Template")
        || NamedKey(style.Attribute("BasedOn")?.Value) is { } based && KeyHasTemplate(file, based);

    private static string? NamedKey(string? value) => value?.TrimEnd('}').Split(' ')[^1];

    private static bool HasTemplate(string file, XElement button)
    {
        XElement? Part(string name) => button.Elements().FirstOrDefault(e => e.Name.LocalName == $"{button.Name.LocalName}.{name}");
        return button.Attribute("Template") is not null || Part("Template") is not null
            || NamedKey(button.Attribute("Style")?.Value) is { } key && KeyHasTemplate(file, key)
            || Part("Style")?.Elements().Single() is { } own && StyleHasTemplate(file, own);
    }

    [Fact]
    public void EveryButtonInXaml_HasATemplateOfTheApps()
    {
        var all = 0;
        var without = new List<string>();
        foreach (var file in DesktopSource.Files("*.xaml").Select(DesktopSource.Relative))
            foreach (var button in Xaml(file).Descendants().Where(e => IsButton(e.Name.LocalName)))
            {
                all++;
                if (!HasTemplate(file, button))
                    without.Add($"{file}: {button.Attribute(X + "Name")?.Value ?? button.Attribute("Content")?.Value}");
            }

        Assert.True(all > 100, $"Only {all} buttons found: has the search stopped working?");
        var added = without.Except(WindowsTemplateUntilPart4).ToList();
        Assert.True(added.Count == 0, "Windows' own button is light blue under the mouse in both themes. Give it a shared style, such as SecondaryButton:\n" + string.Join('\n', added));
        var fixedNow = WindowsTemplateUntilPart4.Except(without).ToList();
        Assert.True(fixedNow.Count == 0, "These have a template now: take them off the list.\n" + string.Join('\n', fixedNow));
    }

    [Fact]
    public void EveryButtonMadeInCode_HasATemplateOfTheApps()
    {
        var all = 0;
        var without = new List<string>();
        foreach (var tree in DesktopSource.Compilation.SyntaxTrees)
            foreach (var made in tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Where(n => IsButton(n.Type.ToString().Split('.')[^1])))
            {
                all++;
                if (!GetsTemplate(tree, made))
                    without.Add($"{DesktopSource.Where(DesktopSource.Relative(tree.FilePath), made.GetLocation().GetLineSpan().StartLinePosition.Line + 1)}: {made.ToString().Split('\n')[0].Trim()}");
            }

        Assert.True(all > 15, $"Only {all} buttons found: has the search stopped working?");
        Assert.True(without.Count == 0, "Give it a shared style, as with SetResourceReference(StyleProperty, \"SecondaryButton\"):\n" + string.Join('\n', without));

        // Its initializer's Style or Template, or a style given to the variable or field it is put in.
        static bool GetsTemplate(SyntaxTree tree, ObjectCreationExpressionSyntax made)
        {
            var file = Path.ChangeExtension(DesktopSource.Relative(tree.FilePath), null);   // X.xaml.cs's own styles are in X.xaml
            foreach (var set in made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>() ?? [])
                if (set.Left.ToString() == "Template" || set.Left.ToString() == "Style" && Keys(set.Right, file))
                    return true;
            var name = made.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } => variable.Identifier.Text,
                AssignmentExpressionSyntax assigned                                   => assigned.Left.ToString(),
                _                                                                     => null,
            };
            // A field is used all over its type; a variable only where it is made.
            SyntaxNode? within = made.Parent is AssignmentExpressionSyntax ? made.FirstAncestorOrSelf<TypeDeclarationSyntax>() : made.FirstAncestorOrSelf<BlockSyntax>();
            return name is not null && (Styled(within!, name, file) || made.FirstAncestorOrSelf<TypeDeclarationSyntax>()!.Members.OfType<MethodDeclarationSyntax>().Any(method =>
                // Handed to a method of the type that styles it
                within!.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call =>
                    call.Expression.ToString() == method.Identifier.Text && call.ArgumentList.Arguments.Count > 0 && call.ArgumentList.Arguments[0].ToString() == name)
                && Styled(method, method.ParameterList.Parameters[0].Identifier.Text, file)));
        }

        static bool Styled(SyntaxNode within, string name, string file) => within.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call =>
            call.Expression.ToString() == $"{name}.SetResourceReference"
            && call.ArgumentList.Arguments[0].ToString().Split('.')[^1] == "StyleProperty"
            && Keys(call.ArgumentList.Arguments[1].Expression, file));

        static bool Keys(ExpressionSyntax value, string file)
        {
            var keys = value.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)).Select(l => l.Token.ValueText).ToList();
            var own  = File.Exists(Path.Combine(DesktopSource.Dir, file)) ? file : "Styles/Controls.xaml";
            return keys.Count > 0 && keys.All(key => KeyHasTemplate(own, key));
        }
    }

    // ── Under the mouse ──────────────────────────────────────────────────

    private static ProcessNode Session(int spid, int blockedBy = 0) =>
        new(spid, blockedBy, blockedBy != 0 ? "suspended" : "sleeping", "svc_orders", "APP-WEB03", "OrderService", blockedBy != 0 ? "LCK_M_X" : null, blockedBy != 0 ? 252_000 : 0,
            null, null, "SalesDb", 0, 0, 0, DateTime.MinValue, DateTime.MinValue, 0, null, null, "");

    private static Page PageOf(string name)
    {
        switch (name)
        {
            case "SpTrace": return Wave4Pages.SpTrace(new FakeRepository());
            case "Perfmon": return Wave4Pages.Perfmon(new FakeRepository());
            case "Gallery":
                var gallery = new StackPanel { Margin = new Thickness(20) };
                foreach (var button in ControlGalleryTests.Gallery().OfType<ButtonBase>())
                {
                    button.Margin = new Thickness(0, 0, 0, 12);
                    gallery.Children.Add(button);
                }
                var page = new Page { Content = gallery };
                page.SetResourceReference(Page.BackgroundProperty, "BgDeep");
                return page;
            default:
                var map = new ProcessMapControl { ShowGrid = name == "ProcessGrid" };
                map.UpdateNodes([Session(87), Session(112, 87), Session(5)]);
                var filter = new GridFilterBox();
                filter.TxtFilter.Text = "orders";
                DockPanel.SetDock(filter, Dock.Top);
                var of = new Page { Content = new DockPanel { Margin = new Thickness(20), Children = { filter, map } } };
                of.SetResourceReference(Page.BackgroundProperty, "BgDeep");
                return of;
        }
    }

    [Theory]
    [InlineData("Gallery", "Start, Stop, Refresh, Copy, Pause")]
    [InlineData("SpTrace", "Clear, Clear filters, Start")]
    [InlineData("Perfmon", "Select All, Clear All")]
    [InlineData("ProcessMap", "✕, −, +, Reset, SPID 87  ·  1 blocked  ·  longest wait 4.2 min")]
    [InlineData("ProcessGrid", "Expand all, Collapse all")]
    public void AButton_CanBeRead_WithTheMouseOnIt(string name, string expected)
    {
        foreach (var theme in new[] { "DarkTheme", "LightTheme" })
            UiThread.Run(() =>
            {
                using var themed = MergedPagesTests.Themed(theme);
                var page = PageOf(name);
                TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, null, () =>
                {
                    var buttons = UiThread.Find<ButtonBase>(page)
                        .Where(b => b is { IsVisible: true, IsEnabled: true, Content: string } and (Button or ToggleButton) && !Equals(b.Content, "Show Legend"))
                        .ToList();
                    var names = buttons.Select(b => (string)b.Content).ToList();
                    Assert.All(expected.Split(", "), e => Assert.Contains(e, names));
                    var wrong = new List<string>();
                    foreach (var button in buttons)
                    {
                        LastInput.Hover(button);
                        Assert.True((bool)button.GetValue(UIElement.IsMouseOverProperty));
                        var text   = UiThread.Find<TextBlock>(button).First();
                        var colour = ((SolidColorBrush)text.Foreground).Color;
                        var behind = ControlPicture.Behind(page, [text])[text];
                        var ratio  = ControlPicture.Contrast(colour, behind);
                        if (ratio < (colour == Theme("TextMuted") ? ControlGalleryTests.Muted : 4.5))
                            wrong.Add($"{theme}, {button.Content} is {ratio:N2}:1, {colour} on {behind}");
                        // One that is on may be filled with the accent, as "Live" is.
                        if (button is not ToggleButton { IsChecked: true } && ControlPicture.IsLight(behind) != (theme == "LightTheme"))
                            wrong.Add($"{theme}, {button.Content} is on {behind}");
                        if (Equals(button.Content, expected.Split(", ")[0]))
                            TemplateRolloutTests.Render(page, $"hover-{name}-{theme}.png");
                        LastInput.Hover(button, false);
                    }
                    Assert.True(wrong.Count == 0, string.Join('\n', wrong));
                });
            });
    }

    // ── Where the keyboard is ────────────────────────────────────────────

    private static QueryStoreQueryWindow QueryWindow(IThemeService themes, out QueryStoreQueryViewModel model)
    {
        model = new QueryStoreQueryViewModel(new FakeRepository
        {
            GetQueryStoreQueryDetailsAsync = (_, _) => Task.FromResult(new QueryStoreQueryDetails(new QueryStoreQueryInfo(42, 0, null, "SELECT 1"),
                [new QueryStorePlanInterval(DateTime.UtcNow.AddHours(-3), 7, 0, QueryStoreTotals.Zero with { Executions = 10, DurationUs = 20_000 }, null, null)],
                [new QueryStorePlanState(7, IsForced: true, 0, null)])),
        }, 42, QueryStorePeriod.Last24Hours, new QueryStoreStatus("SalesDb", null, QueryStoreFeatures.None), new FakeDialogService(), new FakeClipboard());
        return new QueryStoreQueryWindow(model, themes)
        {
            Width = 1180, Height = 760, Left = -20_000, Top = -20_000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
    }

    // What has the ring: a button or a tab with the shared one.
    private static List<Control> Ringed(DependencyObject root) => UiThread.Find<Control>(root)
        .Where(c => c is { IsVisible: true, IsEnabled: true, Focusable: true } and (Button or ToggleButton or TabItem)
                    && (c.FocusVisualStyle == Application.Current.Resources["FocusRingVisual"] || c.FocusVisualStyle == Application.Current.Resources["FocusRingVisualOfATab"]))
        .ToList();

    // On each: none after the mouse, and a whole one after the keyboard, not cut off on any side.
    private static void AssertRings(FrameworkElement content, string png, params string[] expected)
    {
        using var usual = LastInput.OnlyAfterTheKeyboard();
        var window = Window.GetWindow(content)!;
        window.Activate();
        // The ring is over the page, not in it.
        var root  = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var names = new List<string>();
        var wrong = new List<string>();
        foreach (var control in Ringed(content))
        {
            var name = control is TabItem tab ? $"{tab.Header}" : $"{((ContentControl)control).Content}";
            var box  = control is TabItem ? (FrameworkElement)control.Template.FindName("Bd", control) : control;
            Keyboard.ClearFocus();
            LastInput.Was(Mouse.PrimaryDevice);
            window.UpdateLayout();
            var before = new ControlPicture(root);
            Assert.True(LastInput.Focus(control, after: Mouse.PrimaryDevice), $"{name} can't be focused.");
            before = Same(before) ? before : new ControlPicture(root);   // it scrolled into view
            Keyboard.ClearFocus();
            window.UpdateLayout();
            var (_, _, left) = new ControlPicture(root).NewAround(box, before);
            if (left > 0)
                wrong.Add($"{name} has a ring after the mouse: {left} pixels.");

            Assert.True(LastInput.Focus(control, after: Keyboard.PrimaryDevice));
            var sides = new ControlPicture(root).SidesWithout(box, before);
            if (sides.Count > 0)
                wrong.Add($"{name}'s ring is missing on the {string.Join(", ", sides)}.");
            if (names.Count == 0 || expected.Length > 0 && name == expected[0])
                TemplateRolloutTests.Render(root, png);
            names.Add(name);

            bool Same(ControlPicture then) => new ControlPicture(root).NewAround(box, then).Pixels == 0;
        }
        Assert.All(expected, e => Assert.Contains(e, names));
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Theory, MemberData(nameof(Themes))]
    public void TheRing_IsWhole_OnAToolbarsButtons(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = PageOf("SpTrace");
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, null, () => AssertRings(page, $"ring-toolbar-{theme}.png", "Start", "Auto-scroll", "Clear", "Clear filters"), width: 1000, height: 700);
    });

    [Theory, MemberData(nameof(Themes))]
    public void TheRing_IsWhole_OnTabs_AndOnViewPlanInAGridsRow(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = QueryStoreScrollingTests.Page(Settings(), categories: 3, rows: 2);
        TemplateRolloutTests.Hosted(page, page.ViewModel.RefreshAsync, null, () =>
        {
            page.Tabs.SelectedItem = page.TabWaits;
            UiThread.Wait(page.ViewModel.TabLoaded);
            page.ViewModel.SelectedWaitBar = page.ViewModel.WaitBars[0];
            UiThread.Wait(page.ViewModel.WaitQueriesLoaded);
            // A grid gives its columns their widths a moment after its rows.
            UiThread.WaitUntil(() => page.WaitQueriesGrid.Columns.All(c => c.ActualWidth >= c.Width.DisplayValue && c.ActualWidth > 60));
            page.UpdateLayout();
            AssertFits(page.WaitQueriesGrid, 2);
            AssertRings(page.WaitQueriesGrid, $"ring-row-{theme}.png", "View Plan");

            // Focusing a tab opens it, so only the open one.
            using var usual = LastInput.OnlyAfterTheKeyboard();
            var root = (FrameworkElement)VisualTreeHelper.GetChild(Window.GetWindow(page)!, 0);
            var box  = (FrameworkElement)page.TabWaits.Template.FindName("Bd", page.TabWaits);
            LastInput.Click(page.TabWaits);
            Assert.True(page.TabWaits.IsKeyboardFocused);
            var clicked = new ControlPicture(root);
            Keyboard.ClearFocus();
            LastInput.Focus(page.TabWaits, after: Keyboard.PrimaryDevice);
            var ringed = new ControlPicture(root);
            Assert.True(ringed.NewAround(box, clicked).Pixels > 0, "The tab looks the same clicked and reached with the keyboard.");
            Assert.Empty(ringed.SidesWithout(box, clicked));
            TemplateRolloutTests.Render(root, $"ring-tab-{theme}.png");
        }, width: 1060, height: 700);
    });

    // ── View Plan in its column ──────────────────────────────────────────

    private static void AssertFits(DependencyObject grid, int count)
    {
        var buttons = UiThread.Find<Button>(grid).Where(b => Equals(b.Content, "View Plan")).ToList();
        Assert.Equal(count, buttons.Count);
        foreach (var button in buttons)
        {
            var text = UiThread.Find<TextBlock>(button).Single();
            var cell = UiThread.Find<DataGridCell>(grid).Single(c => UiThread.Find<Button>(c).Contains(button));
            // Measured without a limit: what the button would take.
            button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var (wants, has) = (button.DesiredSize.Width, cell.ActualWidth - cell.Padding.Left - cell.Padding.Right);
            button.InvalidateMeasure();
            Assert.True(wants <= has + 0.01, $"{text.Text} takes {wants:N1} and its cell has {has:N1}.");
        }
    }

    [Fact]
    public void ViewPlan_FitsItsColumn_InTheQueryStoreQueryWindow() => UiThread.Run(() =>
    {
        var window = QueryWindow(new FakeThemeService(), out var model);
        window.Show();
        try
        {
            UiThread.Wait(model.LoadAsync());
            UiThread.Wait(Task.Delay(100));
            window.UpdateLayout();
            AssertFits(window, 1);
            window.Width = window.MinWidth;   // the other columns give way
            UiThread.Wait(Task.Delay(100));
            window.UpdateLayout();
            AssertFits(window, 1);
            AssertRings((FrameworkElement)window.Content, "ring-window.png", "View Plan");
        }
        finally { window.Close(); }
    });

    // ── The query window and the theme ───────────────────────────────────

    // LiveCharts keeps each point's dot with the point: given the same points again, the new line had no dots,
    // and a plan with one interval, which is only a dot, was gone.
    [Fact]
    public void TheQueryWindowsChart_KeepsItsDots_WhenTheThemeIsSwitched() => UiThread.Run(() =>
    {
        var themes = new FakeThemeService();
        var window = QueryWindow(themes, out var model);
        window.Show();
        try
        {
            UiThread.Wait(model.LoadAsync());
            Assert.True(Dot() > 20, "No dot before the switch.");
            themes.Set(AppTheme.Dark);   // the event: this test's colours stay the light theme's
            Assert.True(Dot() > 20, "The dot is gone.");
        }
        finally { window.Close(); }

        // Pixels of the plan's colour, above the legend.
        int Dot()
        {
            UiThread.Wait(Task.Delay(1500));   // the chart fades in
            var root    = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            var picture = new ControlPicture(root);
            var plan    = ChartTheme.Series(model.Chart.Lines.Single().Colour);
            var colour  = Color.FromRgb(plan.Red, plan.Green, plan.Blue);
            var found   = 0;
            for (var y = 0; y < window.Chart.ActualHeight * 0.8; y++)
                for (var x = 0; x < window.Chart.ActualWidth; x++)
                    if (picture.At(window.Chart, x, y) == colour)
                        found++;
            return found;
        }
    });

    // The theme service lives as long as the app: a window it still calls is never freed.
    [Fact]
    public void AClosedQueryWindow_NoLongerHearsOfAThemeSwitch() => UiThread.Run(() =>
    {
        var themes = new FakeThemeService();
        var window = QueryWindow(themes, out var model);
        window.Show();
        UiThread.Wait(model.LoadAsync());

        var drawn = window.Chart.Series;
        themes.Set(AppTheme.Dark);
        Assert.NotSame(drawn, window.Chart.Series);   // open, it draws its chart again

        drawn = window.Chart.Series;
        window.Close();
        themes.Set(AppTheme.Light);
        Assert.Same(drawn, window.Chart.Series);
    });

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }
}
