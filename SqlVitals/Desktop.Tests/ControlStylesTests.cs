using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Xml.Linq;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Pages;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Services.Wpf;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels.Pages;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The control styles are in one file, <c>Styles/Controls.xaml</c>, which both themes merge (#320):
/// the themes hold no style, no page has its own copy of a shared one, and every colour in it comes
/// from the theme by <c>DynamicResource</c>, so a theme switch recolours what is on screen.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed partial class ControlStylesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));

    private ConnectionSettingsService Settings() => new(_dir);

    private const string ControlsFile = "Styles/Controls.xaml";

    private static readonly string[] ThemeFiles = ["Styles/DarkTheme.xaml", "Styles/LightTheme.xaml"];

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    // ── Where styles and keys may be ─────────────────────────────────────

    [Fact]
    public void TheThemes_HoldNoStyle()
    {
        var found = ThemeFiles
            .SelectMany(file => Xaml(file).Descendants()
                .Where(e => e.Name.LocalName is "Style" or "ControlTemplate" or "DataTemplate")
                .Select(e => $"{At(file, e)}: {e.Name.LocalName} {Key(e) ?? e.Attribute("TargetType")?.Value}"))
            .ToList();

        Assert.True(found.Count == 0,
            $"A theme holds colours only: put the style in {ControlsFile}, and a value that differs under one key in both themes.\n" + string.Join('\n', found));
    }

    [Fact]
    public void NoOtherXaml_DefinesASharedKey()
    {
        var shared = Keys(ControlsFile);
        var found  = Files()
            .Where(file => file != ControlsFile)
            .SelectMany(file => Xaml(file).Descendants().Where(e => Key(e) is { } key && shared.Contains(key)).Select(e => $"{At(file, e)}: {Key(e)}"))
            .ToList();

        Assert.NotEmpty(shared);
        Assert.True(found.Count == 0, $"{ControlsFile} has these: use it, or give a style that differs its own name, BasedOn the shared one.\n" + string.Join('\n', found));
    }

    // The same style under another name: a change to the shared one would miss it.
    [Fact]
    public void NoOtherXaml_RepeatsASharedStyle()
    {
        var shared = Styles(ControlsFile).ToLookup(s => s.Setters, s => Key(s.Style)!);
        var found  = Files()
            .Where(file => file != ControlsFile)
            .SelectMany(file => Styles(file)
                .Where(s => shared.Contains(s.Setters))
                .Select(s => $"{At(file, s.Style)}: {Key(s.Style)} is {shared[s.Setters].First()}"))
            .ToList();

        Assert.True(shared.Count > 5, $"Only {shared.Count} shared styles found: has the search stopped working?");
        Assert.True(found.Count == 0, $"{ControlsFile} has these under another name: use that.\n" + string.Join('\n', found));

        // A keyed style that is only setters with plain values, those in any order.
        static IEnumerable<(XElement Style, string Setters)> Styles(string file) => Xaml(file).Descendants()
            .Where(e => e.Name.LocalName == "Style" && Key(e) is not null && e.HasElements
                        && e.Elements().All(s => s.Name.LocalName == "Setter" && s.Attribute("Value") is not null))
            .Select(e => (e, $"{e.Attribute("TargetType")?.Value} {e.Attribute("BasedOn")?.Value}: " + string.Join("; ", e.Elements()
                .Select(s => $"{s.Attribute("Property")!.Value}={s.Attribute("Value")!.Value.Replace("{StaticResource ", "{DynamicResource ", StringComparison.Ordinal)}")
                .Order(StringComparer.Ordinal))));
    }

    // A missing DynamicResource says nothing at run time: the control just has the wrong colour.
    [Fact]
    public void EveryResourceNamedInXaml_IsWithinReach()
    {
        // The app's: the theme, the shared styles, and the one brush that is made in code.
        var app = ThemeFiles.Append(ControlsFile).SelectMany(Keys).Append(LoadingPlaceholder.GridBackgroundKey).ToHashSet();
        var missing = new List<string>();
        var named   = 0;
        foreach (var file in Files())
        {
            var own = Merged(file).Append(file).SelectMany(Keys).ToHashSet();
            foreach (var (key, line) in Named(file))
            {
                named++;
                if (!app.Contains(key) && !own.Contains(key))
                    missing.Add($"{DesktopSource.Where(file, line)}: {key}");
            }
        }

        Assert.True(named > 1000, $"Only {named} resources found: has the search stopped working?");
        Assert.True(missing.Count == 0, "No resource with that key in the themes, the shared styles, or the file and what it merges:\n" + string.Join('\n', missing));
    }

    // ── Colours in the shared file ───────────────────────────────────────

    [Fact]
    public void TheSharedStyles_TakeEveryColourFromTheTheme_ByDynamicResource()
    {
        var found = new List<string>();
        foreach (var e in Xaml(ControlsFile).Descendants())
        {
            if (e.Name.LocalName == "Color" || e.Name.LocalName.EndsWith("Brush", StringComparison.Ordinal))
                found.Add($"{At(ControlsFile, e)}: a {e.Name.LocalName}");
            if (e.Name.LocalName == "Setter" && IsColour(e.Attribute("Property")!.Value) && e.Attribute("Value") is { } value && !FollowsTheme(value.Value))
                found.Add($"{At(ControlsFile, e)}: {e.Attribute("Property")!.Value}={value.Value}");
            found.AddRange(e.Attributes().Where(a => IsColour(a.Name.LocalName) && !FollowsTheme(a.Value)).Select(a => $"{At(ControlsFile, e)}: {a.Name.LocalName}={a.Value}"));
        }

        Assert.True(found.Count == 0, "Name a theme brush with DynamicResource; a new one goes in both Styles/*Theme.xaml.\n" + string.Join('\n', found));

        static bool IsColour(string property) =>
            property.Split('.')[^1] is "Background" or "Foreground" or "Fill" or "Stroke" or "RowBackground" or "AlternatingRowBackground"
            || property.EndsWith("Brush", StringComparison.Ordinal);
        static bool FollowsTheme(string value) =>
            value is "Transparent" or "{x:Null}" || value.StartsWith("{DynamicResource ", StringComparison.Ordinal)
            || value.StartsWith("{TemplateBinding ", StringComparison.Ordinal) || value.StartsWith("{Binding ", StringComparison.Ordinal);
    }

    // It is loaded before the theme that merges it, so a StaticResource to a theme key would find the last theme's, or nothing.
    [Fact]
    public void TheSharedStyles_NameByStaticResource_OnlyWhatIsAboveThem()
    {
        var above = new HashSet<string>();
        var found = new List<string>();
        foreach (var e in Xaml(ControlsFile).Descendants())
        {
            found.AddRange(e.Attributes()
                .SelectMany(a => StaticKeys().Matches(a.Value).Select(m => m.Groups[1].Value))
                .Where(key => !above.Contains(key))
                .Select(key => $"{At(ControlsFile, e)}: {key}"));
            if (Key(e) is { } own)
                above.Add(own);
        }

        Assert.True(found.Count == 0, "Use DynamicResource for what the theme has:\n" + string.Join('\n', found));
    }

    // ── What a page leaves to the shared styles ──────────────────────────

    // A value on the grid beats its rows' styles: a grid with its own RowBackground never showed which row is selected.
    [Fact]
    public void NoGrid_SetsItsRowsBackground_OutsideTheSharedStyles()
    {
        var found = Files()
            .Where(file => file != ControlsFile)
            .SelectMany(file => Xaml(file).Descendants()
                .SelectMany(e => e.Attributes().Where(a => IsRows(a.Name.LocalName) || a.Name.LocalName == "Property" && IsRows(a.Value)).Select(a => $"{At(file, e)}: {e.Name.LocalName} {a.Name.LocalName}={a.Value}")))
            .ToList();

        Assert.True(found.Count == 0, $"Leave the rows' colours to {ControlsFile}; a row style of the page is BasedOn the shared one.\n" + string.Join('\n', found));

        static bool IsRows(string property) => property.Split('.')[^1] is "RowBackground" or "AlternatingRowBackground";
    }

    // Without BasedOn it has none of the shared rows' colours. The last trigger that applies wins, and a
    // style's own come after those it is based on: one that colours a row says again what a selected row is, last.
    [Fact]
    public void ARowStyle_ColoursTheSelectedRow_AsEveryOtherGridDoes()
    {
        var styles = StylesOf("DataGridRow").Where(s => s.File != ControlsFile).ToList();
        var wrong  = new List<string>();
        foreach (var (file, style) in styles)
        {
            if (style.Attribute("BasedOn")?.Value is not "{StaticResource {x:Type DataGridRow}}")
                wrong.Add($"{At(file, style)}: not BasedOn the shared row");
            var triggers  = style.Elements().Where(e => e.Name.LocalName == "Style.Triggers").Elements().ToList();
            var colouring = triggers.Where(t => t.Descendants().Any(e => e.Name.LocalName == "Setter" && e.Attribute("Property")?.Value == "Background")).ToList();
            if (colouring.Count > 0 && !IsSelection(colouring[^1]))
                wrong.Add($"{At(file, colouring[^1])}: the last trigger to colour the row isn't IsSelected with SelectionWash");
        }

        Assert.True(styles.Count >= 5, $"Only {styles.Count} found: has the search stopped working?");
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));

        static bool IsSelection(XElement trigger) =>
            trigger.Name.LocalName == "Trigger" && trigger.Attribute("Property")?.Value == "IsSelected" && trigger.Attribute("Value")?.Value == "True"
            && trigger.Elements().Any(e => e.Attribute("Property")?.Value == "Background" && e.Attribute("Value")?.Value == "{DynamicResource SelectionWash}");
    }

    private static IEnumerable<(string File, XElement Style)> StylesOf(params string[] types) => Files()
        .SelectMany(file => Xaml(file).Descendants()
            .Where(e => e.Name.LocalName == "Style" && types.Contains(e.Attribute("TargetType")?.Value.Replace("{x:Type ", "").TrimEnd('}')))
            .Select(e => (file, e)));

    // Its template has the only colours that can be read in both themes: a colour on a page undoes that for one theme.
    [Fact]
    public void NoComboBoxTabOrListItem_HasColoursOfItsOwn()
    {
        static bool IsLook(string? property) => property is "Background" or "Foreground" or "BorderBrush" or "ItemContainerStyle" or "Template";
        var found = Files()
            .Where(file => file != ControlsFile)
            .SelectMany(file => Xaml(file).Descendants()
                .Where(e => e.Name.LocalName is "ComboBox" or "TabControl" or "TabItem")
                .SelectMany(e => e.Attributes().Where(a => IsLook(a.Name.LocalName)).Select(a => $"{At(file, e)}: {e.Name.LocalName} {a.Name.LocalName}={a.Value}")))
            .ToList();
        var styles = StylesOf("ComboBox", "TabControl", "TabItem", "ListBoxItem", "TreeViewItem").Where(s => s.File != ControlsFile).ToList();
        foreach (var (file, style) in styles)
        {
            if (style.Attribute("BasedOn") is null)
                found.Add($"{At(file, style)}: a style not BasedOn a shared one, so Windows' look");
            found.AddRange(style.Descendants()
                .Where(e => e.Name.LocalName == "Setter" && IsLook(e.Attribute("Property")?.Value))
                .Select(e => $"{At(file, e)}: a style sets {e.Attribute("Property")!.Value}"));
        }

        Assert.True(styles.Count >= 3, $"Only {styles.Count} styles found: has the search stopped working?");
        Assert.True(found.Count == 0, $"{ControlsFile} has the look of these.\n" + string.Join('\n', found));
    }

    // ── A theme switch ───────────────────────────────────────────────────

    [Fact]
    public void AThemeSwitch_RecoloursTheControlsOnScreen() => UiThread.Run(() =>
    {
        using var restored = MergedPagesTests.Themed("LightTheme");
        var app = Application.Current.Resources;

        // Each has its style as a page's StaticResource gives it: the light theme's own, kept after the switch.
        T Styled<T>(string key) where T : FrameworkElement, new() => new() { Style = (Style)app[key] };
        var primary   = Styled<Button>("RefreshButton");
        var secondary = Styled<Button>("SecondaryButton");
        var active    = Styled<Button>("NavButtonActive");
        var lacking   = Styled<Button>("NavButton");
        var arrow     = Styled<Button>("NavArrowButton");
        var card      = Styled<Border>("KpiCard");
        var value     = Styled<TextBlock>("KpiValue");
        var label     = Styled<TextBlock>("ToolbarLabel");
        var combo     = Styled<ComboBox>("ToolbarCombo");
        var item      = Styled<ComboBoxItem>("ComboItem");
        var box       = Styled<TextBox>("ToolbarNumberBox");
        var muted     = Styled<TextBlock>("MutedCell");
        var grid      = new DataGrid { ItemsSource = new[] { "a row", "another" }, Columns = { new DataGridTextColumn { Header = "Text", Binding = new Binding() } } };
        lacking.IsEnabled = false;
        var panel = new StackPanel();
        foreach (var element in new FrameworkElement[] { primary, secondary, active, lacking, arrow, card, value, label, combo, item, box, muted, grid })
            panel.Children.Add(element);
        var window = new Window { Content = panel, Width = 400, Height = 700, Left = -20_000, Top = -20_000,
                                  WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            window.UpdateLayout();
            // Found again each time: a grid makes its rows anew when its style changes.
            (DependencyObject At, DependencyProperty Property, string Key)[] Parts() =>
            [
                (primary, Control.BackgroundProperty, "PrimaryButtonFill"), (primary, Control.ForegroundProperty, "PrimaryButtonText"),
                (UiThread.Find<Border>(primary).First(), Border.BackgroundProperty, "PrimaryButtonFill"),
                (secondary, Control.BackgroundProperty, "BgCard"), (secondary, Control.BorderBrushProperty, "Border"),
                (active, Control.ForegroundProperty, "NavActiveText"), (arrow, Control.ForegroundProperty, "TextPrimary"),
                (lacking, Control.ForegroundProperty, "TextDisabled"),
                (UiThread.Find<Border>(lacking).Single(b => b.Name == "NotAvailable"), Border.BorderBrushProperty, "TextDisabled"),
                (card, Border.BackgroundProperty, "BgCard"), (value, TextBlock.ForegroundProperty, "TextPrimary"),
                (label, TextBlock.ForegroundProperty, "TextMuted"), (muted, TextBlock.ForegroundProperty, "TextMuted"),
                (combo, Control.BackgroundProperty, "BgCard"), (item, Control.BackgroundProperty, "ComboItemFill"),
                (box, TextBoxBase.CaretBrushProperty, "TextPrimary"),
                (grid, Control.BackgroundProperty, "BgCard"), (grid, DataGrid.AlternatingRowBackgroundProperty, "GridRowStripe"),
                (UiThread.Find<DataGridColumnHeader>(grid).First(h => h.Column is not null), Control.BackgroundProperty, "GridHeaderFill"),
                (grid.ItemContainerGenerator.ContainerFromIndex(0), Control.ForegroundProperty, "TextPrimary"),
            ];
            Color Theme(string key) => ((SolidColorBrush)app[key]).Color;
            string[] Wrong() => Parts()
                .Where(p => (p.At.GetValue(p.Property) as SolidColorBrush)?.Color != Theme(p.Key))
                .Select(p => $"{p.At.GetType().Name} {p.Property.Name}: {p.At.GetValue(p.Property)}, not {p.Key}").ToArray();

            Assert.Empty(Wrong());
            Assert.Equal((FontWeights.SemiBold, new Thickness(1)), (primary.FontWeight, primary.BorderThickness));
            var light = Parts().Select(p => (p.Key, Was: Theme(p.Key))).ToList();

            new WpfThemeService(() => app).Set(AppTheme.Dark);
            window.UpdateLayout();

            Assert.DoesNotContain(light, p => Theme(p.Key) == p.Was);   // each differs, so each has to follow
            Assert.Empty(Wrong());
            Assert.Equal((FontWeights.SemiBold, new Thickness(1)), (primary.FontWeight, primary.BorderThickness));
        }
        finally
        {
            window.Close();
            app.Remove(LoadingPlaceholder.GridBackgroundKey);   // the service made it; the page tests' application has none
        }
    });

    // ── The grid cells ───────────────────────────────────────────────────

    [Fact]
    public void ACellWithATip_IsOneLine_AndSaysItsWholeTextOnHover() => UiThread.Run(() =>
    {
        static TextBlock Cell(string key)
        {
            var cell = new TextBlock { Text = "first line\nsecond line", Style = (Style)Application.Current.FindResource(key), DataContext = new { QueryTextTip = "the query" } };
            UiThread.Layout(cell, 300, 100);
            UiThread.Wait(Task.Delay(20));   // the bindings
            return cell;
        }

        foreach (var key in new[] { "TextCellWithTip", "MutedCell" })
        {
            Assert.Equal("first line\nsecond line", Cell(key).ToolTip);
            Assert.Equal(18, Cell(key).MaxHeight);
        }
        Assert.Null(Cell("TextCell").ToolTip);
        Assert.Equal(double.PositiveInfinity, Cell("TextCell").MaxHeight);
        Assert.Null(Cell("NumberCell").ToolTip);
        Assert.Equal("the query", Cell("QueryTextCell").ToolTip);
    });

    /// <summary>Each page whose cells say their whole text on hover, with the columns that do. A picture can't show it.</summary>
    public static TheoryData<string, string> CellsWithATip => new()
    {
        { "AgentJobs", "JobsGrid: Job, Next run, Category, Owner, Last message; RunsGrid: Message; StepsGrid: Name, Message" },
        { "Alerts", "" },
        { "Backups", "DatabasesGrid: Database, Warnings; HistoryGrid: Finished, Type, Recovery, By, Written to" },
        { "ConfigChecks", "ChecksGrid: Check, Scope, Current, Recommended, Explanation" },
        { "Deadlocks", "DeadlocksGrid: Victim, Other participants, Objects, Database, Victim statement; ProcessesGrid: Login, Host, Application, Database, Procedure / statement, Waiting for, Holding, Isolation, Wait resource; " +
          "ResourcesGrid: Object, Held by, Wanted by, Detail; PatternsGrid: Objects, Code" },
        { "FileIo", "FilesGrid: Database, File, Type, Volume; VolumesGrid: Volume" },
        { "QueryRegressions", "" },
        { "QueryStore", "TopGrid: Object, Forced plan; VariationGrid: Object; WaitQueriesGrid: Object; ForcedGrid: Object, Forced by, Last failure reason; " +
          "HintsGrid: Hint, Source, Last failure reason" },
        { "ResourceQueries", "" },
        { "SecurityAudit", "FindingsGrid: Check, Scope, Login, database or user, Finding, Risk" },
    };

    [Theory, MemberData(nameof(CellsWithATip))]
    public void ThePagesCells_KeepTheirTips(string name, string columns) => UiThread.Run(() =>
    {
        var repo = new FakeRepository();
        Page page = name switch
        {
            "AgentJobs"        => Wave2Pages.AgentJobs(repo),
            "Alerts"           => new AlertsPage(new AlertsViewModel(new FakeAlertFeed(), Settings(), new FakeNavigator(), new FakeUiDispatcher()), Settings()),
            "Backups"          => new BackupsPage(new BackupsViewModel(repo, Settings()), Settings()),
            "ConfigChecks"     => Wave2Pages.ConfigChecks(repo, null),
            "Deadlocks"        => Wave3Pages.Deadlocks(repo),
            "FileIo"           => Wave3Pages.FileIo(repo, Settings()),
            "QueryRegressions" => Wave3Pages.QueryRegressions(repo, null, Settings()),
            "QueryStore"       => Wave5Pages.QueryStore(repo, Settings()),
            "ResourceQueries"  => Wave2Pages.ResourceQueries(repo),
            _                  => Wave2Pages.SecurityAudit(repo, null),
        };
        var grids = page.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Select(f => f.GetValue(page)).OfType<DataGrid>();
        var tips  = grids
            .Select(g => (g.Name, Columns: g.Columns.OfType<DataGridBoundColumn>().Where(c => TipIsTheText(c.ElementStyle)).Select(HeaderText).ToList()))
            .Where(g => g.Columns.Count > 0)
            .Select(g => $"{g.Name}: {string.Join(", ", g.Columns)}");
        var now = string.Join("; ", tips);

        Assert.True(columns == now, $"{name}'s columns with a tip are now: {now}");
    });

    private static string? HeaderText(DataGridColumn column) => column.Header as string ?? (column.Header as TextBlock)?.Text;

    // The style's tooltip, its own or the nearest it is based on, is the cell's own text.
    private static bool TipIsTheText(Style? style)
    {
        for (; style is not null; style = style.BasedOn)
            if (style.Setters.OfType<Setter>().LastOrDefault(s => s.Property == FrameworkElement.ToolTipProperty) is { } tip)
                return tip.Value is Binding { Path.Path: "Text", RelativeSource.Mode: RelativeSourceMode.Self };
        return false;
    }

    // ── The app's XAML ───────────────────────────────────────────────────

    private static IEnumerable<string> Files() => DesktopSource.Files("*.xaml").Select(DesktopSource.Relative);

    private static XDocument Xaml(string file) => XDocument.Load(Path.Combine(DesktopSource.Dir, file), LoadOptions.SetLineInfo);

    private static string? Key(XElement e) => e.Attribute(X + "Key")?.Value;

    private static HashSet<string> Keys(string file) => Xaml(file).Descendants().Select(Key).OfType<string>().ToHashSet();

    private static string At(string file, XElement e) => DesktopSource.Where(file, ((System.Xml.IXmlLineInfo)e).LineNumber);

    // The dictionaries a file merges, by their Source: "/SqlVitals.Desktop;component/Pages/TableStatisticsStyles.xaml".
    private static IEnumerable<string> Merged(string file) => Xaml(file).Descendants()
        .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute("Source") is not null)
        .Select(e => e.Attribute("Source")!.Value.Split(";component/")[^1]);

    private static IEnumerable<(string Key, int Line)> Named(string file) => Xaml(file).Descendants()
        .SelectMany(e => e.Attributes().SelectMany(a => NamedKeys().Matches(a.Value)).Select(m => (m.Groups[1].Value, ((System.Xml.IXmlLineInfo)e).LineNumber)));

    [GeneratedRegex(@"\{(?:Static|Dynamic)Resource (?:ResourceKey=)?(\w+)\}")]
    private static partial Regex NamedKeys();

    [GeneratedRegex(@"\{StaticResource (?:ResourceKey=)?(\w+)\}")]
    private static partial Regex StaticKeys();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
