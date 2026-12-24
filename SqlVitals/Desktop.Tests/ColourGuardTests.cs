using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// "Use brush keys, never hex" (docs/Architecture.md, UI conventions), checked over the app's
/// sources (#164). Colours live in <c>Styles/LightTheme.xaml</c> and <c>DarkTheme.xaml</c>; code
/// names a key (<c>SetResourceReference</c>, <c>ThemeResources</c>, <c>ChartTheme</c>), so both
/// themes can set it. C# has no colour literal left; the pages' XAML has an allowlist of today's
/// counts that may only shrink.
/// </summary>
public sealed class ColourGuardTests
{
    /// <summary>Hex colours each XAML file still has. Lower a count (or remove the file) when its colours move to keys.</summary>
    private static readonly Dictionary<string, int> XamlAllowed = new()
    {
        ["Controls/ExecutionPlanView.xaml"]          = 1,
        ["Controls/ProcessMapControl.xaml"]          = 15,
        ["Controls/QuickSwitcherOverlay.xaml"]       = 1,
        ["Controls/SidebarStyles.xaml"]              = 2,
        ["Pages/ConfigChecksPage.xaml"]              = 2,
        ["Pages/ExportPage.xaml"]                    = 10,
        ["Pages/FileIoPage.xaml"]                    = 3,
        ["Pages/LiveMetricsDashboardPage.xaml"]      = 19,
        ["Pages/PlanCacheHealthPage.xaml"]           = 15,
        ["Pages/ProcessesPage.xaml"]                 = 1,
        ["Pages/QueryStorePage.xaml"]                = 2,
        ["Pages/SecurityAuditPage.xaml"]             = 2,
        ["Pages/Settings/ConnectionEditor.xaml"]     = 2,
        ["Pages/Settings/SettingsStyles.xaml"]       = 1,
        ["Pages/SettingsPage.xaml"]                  = 2,
        ["Pages/SpTracePage.xaml"]                   = 1,
        ["Pages/StaleStatisticsPage.xaml"]           = 2,
        ["Windows/QueryExecutionPlanWindow.xaml"]    = 1,
        ["Windows/SqlScriptWindow.xaml"]             = 1,
    };

    private static readonly string[] ThemeFiles = ["Styles/DarkTheme.xaml", "Styles/LightTheme.xaml"];

    // The app's sources as the MVVM guard compiles them (parsed once), less the implicit usings.
    private static IEnumerable<SyntaxTree> AppTrees => DesktopSource.Compilation.SyntaxTrees.Where(t => t.FilePath.Length > 0);

    [Fact]
    public void Code_NamesThemeKeys_NotColours()
    {
        var found = AppTrees
            .SelectMany(tree => ColourRules.InCode(tree, DesktopSource.Relative(tree.FilePath)))
            .Select(o => $"{DesktopSource.Where(o.File, o.Line)}: {o.What}")
            .ToList();

        Assert.True(found.Count == 0,
            "Use a theme key, not a colour (docs/Architecture.md, UI conventions): add the colour to both Styles/*Theme.xaml " +
            "and name its key with SetResourceReference, ThemeResources or ChartTheme.\n" + string.Join('\n', found));
    }

    [Fact]
    public void Xaml_HasNoNewColours()
    {
        var grown = XamlCounts()
            .Where(f => f.Count > XamlAllowed.GetValueOrDefault(f.File))
            .Select(f => $"Desktop/{f.File}: {f.Count} hex colours, {XamlAllowed.GetValueOrDefault(f.File)} allowed")
            .ToList();

        Assert.True(grown.Count == 0,
            "Use a theme brush ({DynamicResource Key}), not a hex colour; add the colour to both Styles/*Theme.xaml.\n" + string.Join('\n', grown));
    }

    [Fact]
    public void Xaml_AllowlistOnlyShrinks()
    {
        var counts = XamlCounts().ToDictionary(f => f.File, f => f.Count);
        var stale  = XamlAllowed
            .Where(a => counts.GetValueOrDefault(a.Key) < a.Value)
            .Select(a => $"{a.Key}: {counts.GetValueOrDefault(a.Key)} now; lower {nameof(XamlAllowed)} to match")
            .ToList();

        Assert.True(stale.Count == 0, "The allowlist only shrinks:\n" + string.Join('\n', stale));
    }

    [Fact]
    public void Themes_DefineTheSameKeys()
    {
        var dark  = ThemeKeys("Styles/DarkTheme.xaml");
        var light = ThemeKeys("Styles/LightTheme.xaml");

        Assert.Empty(dark.Except(light));
        Assert.Empty(light.Except(dark));
    }

    // ── PR 3 of #320 (control templates) ─────────────────────────────────
    // The coloured text its styles take over. EMPTY THIS SECTION once it is merged.
    private static readonly string[] TextColoursUntilPr3 =
    [
        "Pages/ProcessesPage.xaml: Success on BtnAutoRefresh",
        "Pages/SpTracePage.xaml: Success on BtnTrace",
        "Pages/Settings/ConnectionEditor.xaml: Accent on Setter",   // the selected tab
    ];

    /// <summary>
    /// Text takes a text key (#320): Success, Warning, Danger, Accent and the health, state and chart
    /// colours are for dots, borders and lines, and too faint for words in one theme or the other.
    /// </summary>
    [Fact]
    public void Text_NamesTextKeys_NotDotColours()
    {
        var xaml = DesktopSource.Files("*.xaml")
            .Select(DesktopSource.Relative)
            .SelectMany(file => ColourRules.TextColoursInXaml(File.ReadAllText(Path.Combine(DesktopSource.Dir, file)))
                .Select(what => (Where: $"{file}: {what.Name} on {what.On}", what.Line)))
            .ToList();
        var code = AppTrees.SelectMany(tree => ColourRules.TextColoursInCode(tree, DesktopSource.Relative(tree.FilePath)))
            .Select(o => (Where: $"{o.File}: {o.Name}", o.Line));
        var found = xaml.Concat(code).Where(o => !TextColoursUntilPr3.Contains(o.Where)).Select(o => $"{o.Where} (line {o.Line})").ToList();

        Assert.True(found.Count == 0,
            "Write text in a text key: SuccessText, WarningText, DangerText, AccentText, InfoText, TextMuted; with the HealthBrush converter, " +
            "ConverterParameter=Text (docs/Architecture.md, UI conventions).\n" + string.Join('\n', found));
        Assert.Empty(TextColoursUntilPr3.Except(xaml.Select(o => o.Where)));
    }

    /// <summary>
    /// A chart left to itself takes its background, legend and axis names from Windows' theme (#320):
    /// black words on the app's dark card, or a white box on it.
    /// </summary>
    [Fact]
    public void Charts_TakeTheirBackgroundAndWordsFromTheAppsTheme()
    {
        var trees = AppTrees.ToDictionary(tree => DesktopSource.Relative(tree.FilePath));
        var found = DesktopSource.Files("*.xaml").Select(DesktopSource.Relative)
            .SelectMany(file => ColourRules.ChartsInXaml(File.ReadAllText(Path.Combine(DesktopSource.Dir, file)), trees.GetValueOrDefault(file + ".cs")).Select(what => $"{file}: {what}"))
            .Concat(trees.SelectMany(tree => ColourRules.ChartsInCode(tree.Value).Select(what => $"{tree.Key}: {what}")))
            .ToList();

        Assert.True(found.Count == 0, "Give a chart a transparent background, and its legend and axes new SolidColorPaint(ChartTheme.AxisColor):\n" + string.Join('\n', found));
    }

    [Fact]
    public void ChartRules_FindBothKindsOfChart()
    {
        const string ns = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:lvc=\"charts\"";
        var xaml = $"""
            <StackPanel {ns}>
                <lvc:CartesianChart x:Name="Good" Background="Transparent" LegendPosition="Bottom"/>
                <lvc:CartesianChart x:Name="Plain" Background="Transparent"/>
                <lvc:CartesianChart x:Name="White" LegendPosition="Hidden"/>
                <lvc:CartesianChart x:Name="Black" Background="Transparent" LegendPosition="Right"/>
                <lvc:PieChart x:Name="Later" Background="Transparent"/>
            </StackPanel>
            """;
        var code = DesktopSource.Parse("""
            class Page
            {
                void Draw()
                {
                    Good.LegendTextPaint = new SolidColorPaint(ChartTheme.AxisColor);
                    Black.LegendTextPaint = new SolidColorPaint(SKColors.Black);
                    Later.LegendPosition = LegendPosition.Bottom;
                    var none = new LiveChartsCore.SkiaSharpView.WPF.CartesianChart { LegendPosition = LegendPosition.Hidden, Background = Brushes.Transparent };
                    var bare = new CartesianChart();
                    var axes = new[]
                    {
                        new Axis { Name = "GB", NamePaint = new SolidColorPaint(axisColor), LabelsPaint = new SolidColorPaint(ChartTheme.OfBrush("AccentText")) },
                        new Axis { Name = "Value", LabelsPaint = new SolidColorPaint(ChartTheme.AxisColor) { IsAntialias = true } },
                        new DateTimeAxis(second, Label) { LabelsPaint = new SolidColorPaint(ColPle) },
                    };
                }

                CartesianChart Make() => _all[0] = new() { Background = Brushes.Transparent, LegendPosition = LegendPosition.Bottom };
            }
            """);

        Assert.Equal(["White: no Background=\"Transparent\"", "Black: a legend, and no LegendTextPaint from ChartTheme", "Later: a legend, and no LegendTextPaint from ChartTheme"],
                     ColourRules.ChartsInXaml(xaml, code));
        Assert.Equal(["line 9: no Background = Brushes.Transparent", "line 18: a legend, and no LegendTextPaint from ChartTheme",
                      "line 13: an axis whose NamePaint isn't a text colour from ChartTheme", "line 14: an axis whose LabelsPaint isn't a text colour from ChartTheme"],
                     ColourRules.ChartsInCode(code));
    }

    [Fact]
    public void Code_NamesKeysTheXamlHas()
    {
        var keys    = DesktopSource.Files("*.xaml").SelectMany(path => ThemeKeys(DesktopSource.Relative(path))).ToHashSet();
        var missing = AppTrees
            .SelectMany(tree => ColourRules.KeysNamed(DesktopSource.Compilation.GetSemanticModel(tree), DesktopSource.Relative(tree.FilePath)))
            .Where(o => !keys.Contains(o.Name))
            .Select(o => $"{DesktopSource.Where(o.File, o.Line)}: \"{o.Name}\"")
            .ToList();

        Assert.True(missing.Count == 0, "No resource with that key in the app's XAML:\n" + string.Join('\n', missing));
    }

    private static HashSet<string> ThemeKeys(string file) =>
        Regex.Matches(File.ReadAllText(Path.Combine(DesktopSource.Dir, file)), "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();

    private static IEnumerable<(string File, int Count)> XamlCounts() =>
        DesktopSource.Files("*.xaml")
            .Select(DesktopSource.Relative)
            .Where(file => !ThemeFiles.Contains(file))
            .Select(file => (file, ColourRules.InXaml(File.ReadAllText(Path.Combine(DesktopSource.Dir, file)))))
            .Where(f => f.Item2 > 0);

    // ── The rules themselves ─────────────────────────────────────────────────

    [Fact]
    public void InCode_FindsHexStringsAndLiteralChannels()
    {
        var code = """
            using System.Windows.Media;
            using SkiaSharp;

            class Page
            {
                Brush A = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E"));  // ✗
                SKColor B = SKColor.Parse("#FF7C3AED");                                            // ✗
                Color C = Color.FromRgb(0xFF, 0x80, 0x00);                                          // ✗
                Color D = Color.FromArgb(0x26, 255, 128, 0);                                        // ✗
                SKColor E = new SKColor(0x7C, 0x3A, 0xED);                                          // ✗
                Brush F = Frozen(0x22, 0xC5, 0x5E);                                                 // ✗
                Color G(Color c) => Color.FromArgb(0x1A, c.R, c.G, c.B);
                Color H = Colors.Gray;
                string I = 1234.5.ToString("#,0.##");
                string J = "#1";
                Brush K(byte r) => Frozen(r, 0, 0);
            }
            """;

        var expected = code.Split('\n').Select((line, i) => (line, i + 1)).Where(l => l.line.Contains("// ✗")).Select(l => l.Item2);
        Assert.Equal(expected, ColourRules.InCode(DesktopSource.Parse(code), "Snippet.cs").Select(o => o.Line));
    }

    [Fact]
    public void KeysNamed_FindsKeyArguments_NotOtherStrings()
    {
        var code = """
            using System.Windows;
            using System.Windows.Controls;

            class Page : UserControl
            {
                void Card(string label, string brushKey) { }
                void State(string state) { }
                void Show(TextBlock text, bool ok)
                {
                    Card("Queries", "Accent");                                        // ✗ Accent
                    Card("State", ok ? "Success" : "Danger");                         // ✗ Success, Danger
                    State("Blocked");
                    text.SetResourceReference(TextBlock.ForegroundProperty, "Info");  // ✗ Info
                    _ = TryFindResource("KpiCard");                                   // ✗ KpiCard
                    Card($"Plans {1}", brushKey: "TextMuted");                        // ✗ TextMuted
                }
            }
            """;
        var tree     = DesktopSource.Parse(code, "Snippet.cs");
        var model    = DesktopSource.Compile([tree]).GetSemanticModel(tree);
        var expected = code.Split('\n')
            .Select((line, i) => (Line: i + 1, Mark: line.Split("// ✗ ") is [_, var keys] ? keys.Trim() : null))
            .Where(l => l.Mark is not null)
            .SelectMany(l => l.Mark!.Split(", ").Select(key => $"{l.Line}: {key}"));

        Assert.Equal(expected, ColourRules.KeysNamed(model, "Snippet.cs").Select(o => $"{o.Line}: {o.Name}"));
    }

    [Fact]
    public void InXaml_CountsAttributesAndContent()
    {
        Assert.Equal(3, ColourRules.InXaml("""
            <Border Background="#1A7C3AED" BorderBrush="{DynamicResource Border}">
                <TextBlock Foreground="#FFF" Text="Item #12" />
                <Border.Resources><Color x:Key="Local">#FF22C55E</Color></Border.Resources>
            </Border>
            """));
    }

    [Fact]
    public void TextColoursInXaml_FindsForegrounds_NotFillsOrText()
    {
        var found = ColourRules.TextColoursInXaml("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    BorderBrush="{DynamicResource Danger}" Background="{StaticResource Accent}">
                <Border.Resources>
                    <Style TargetType="TextBlock"><Setter Property="Foreground" Value="{StaticResource Warning}"/></Style>
                    <Style TargetType="Border"><Setter Property="TextElement.Foreground" Value="{DynamicResource Accent}"/></Style>
                </Border.Resources>
                <StackPanel>
                    <TextBlock x:Name="Bad" Foreground="{DynamicResource HealthNone}"/>
                    <TextBlock Foreground="{Binding Level, Converter={StaticResource Health}}"/>
                    <TextBlock Foreground="{Binding Level, Converter={StaticResource HealthBrush}, ConverterParameter=Text}"/>
                    <TextBlock Foreground="{DynamicResource DangerText}" Text="Danger"/>
                    <ProgressBar Foreground="{StaticResource Accent}"/>
                </StackPanel>
            </Border>
            """);

        Assert.Equal([("Warning", "Setter"), ("Accent", "Setter"), ("HealthNone", "Bad"), ("Health, no ConverterParameter=Text,", "TextBlock")],
                     found.Select(f => (f.Name, f.On)));
    }

    [Fact]
    public void TextColoursInCode_FindsKeysAndBrushes_NotTheDotBesideAWord()
    {
        var code = """
            class Page
            {
                void Show(TextBlock text, Border box, bool ok)
                {
                    text.SetResourceReference(TextBlock.ForegroundProperty, "Accent");                      // ✗
                    text.SetResourceReference(TextBlock.ForegroundProperty, ok ? "TextMuted" : "Danger");   // ✗
                    text.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
                    box.SetResourceReference(Border.BorderBrushProperty, "Danger");
                    text.Foreground = HealthBrushes.For(level);                                             // ✗
                    var head = new TextBlock { Foreground = ProcessStates.BrushOf("Blocked") };             // ✗
                    text.SetResourceReference(TextBlock.ForegroundProperty, "Info");                        // ✗
                    title.WithForeground("ChartSeries3");                                                   // ✗
                    title.WithForeground("TextMuted");
                    text.Foreground = ok ? ThemeResources.BrushOf("InfoText") : ThemeResources.BrushOf("HistogramEq");   // ✗
                    text.Foreground = (Brush)FindResource("Danger");                                        // ✗
                    text.Foreground = Application.Current.Resources["Accent"] as Brush;                     // ✗
                    text.Foreground = (Brush)FindResource("DangerText");
                    var dot  = new Run("● ") { Foreground = HealthBrushes.For(level) };
                    text.Foreground = Brushes.White;
                }
            }
            """;

        var expected = code.Split('\n').Select((line, i) => (line, i + 1)).Where(l => l.line.Contains("// ✗")).Select(l => l.Item2);
        Assert.Equal(expected, ColourRules.TextColoursInCode(DesktopSource.Parse(code), "Snippet.cs").Select(o => o.Line));
    }
}

/// <summary>Where code writes a colour instead of naming a theme key.</summary>
internal static partial class ColourRules
{
    private static readonly string[] ChannelMethods = ["FromRgb", "FromArgb", "FromScRgb"];

    public static IEnumerable<Offence> InCode(SyntaxTree tree, string file)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } s when HexColour().IsMatch(s.Token.ValueText):
                    yield return Found(s, $"\"{s.Token.ValueText}\"");
                    break;

                // Color.FromRgb(0xFF, 0x80, 0x00), new SKColor(124, 58, 237), and helpers like Frozen(0x22, 0xC5, 0x5E).
                case InvocationExpressionSyntax call when LiteralChannels(call.ArgumentList, Name(call.Expression)):
                    yield return Found(call, call.ToString());
                    break;
                case BaseObjectCreationExpressionSyntax create when create.ArgumentList is { } args
                                                                    && LiteralChannels(args, (create as ObjectCreationExpressionSyntax)?.Type.ToString()):
                    yield return Found(create, create.ToString());
                    break;
            }
        }

        Offence Found(SyntaxNode at, string what) =>
            new(file, at.GetLocation().GetLineSpan().StartLinePosition.Line + 1, what, what);
    }

    // Parameters that take a resource key, by name: ours (brushKey, colorKey) and WPF's (resourceKey).
    private static readonly string[] KeyParameters = ["brushKey", "colorKey", "resourceKey"];

    /// <summary>
    /// Resource keys code names as literals: an argument for a <c>brushKey</c> or <c>colorKey</c>
    /// parameter (<c>AddCard(…, "Success")</c>, <c>ChartTheme.Of("WaitCpuColor")</c>), WPF's
    /// <c>FindResource</c>, and <c>SetResourceReference</c>, which goes by name because its element is
    /// often a XAML field the compilation doesn't have. Both arms of <c>ok ? "Success" : "Danger"</c>
    /// count, and a switch's.
    /// </summary>
    public static IEnumerable<Offence> KeysNamed(SemanticModel model, string file)
    {
        foreach (var call in model.SyntaxTree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var args = call.ArgumentList.Arguments;
            IEnumerable<ArgumentSyntax> keyArgs = Name(call.Expression) switch
            {
                "SetResourceReference" when args.Count == 2 => [args[1]],
                _ when model.GetSymbolInfo(call).Symbol is IMethodSymbol method
                    => args.Where(a => KeyParameters.Contains(ParameterOf(method, a, args)?.Name)),
                _ => [],
            };

            foreach (var literal in keyArgs.SelectMany(a => Results(a.Expression)))
                yield return new Offence(file, literal.GetLocation().GetLineSpan().StartLinePosition.Line + 1, literal.Token.ValueText, "key");
        }
    }

    // Colours to be seen, not read (#320): a dot, a border, a line.
    [GeneratedRegex("^(Success|Warning|Danger|Accent|AccentLight|Info|ChartSeries[0-9]+|Histogram[A-Z][a-zA-Z]+|Health(Good|Warning|Critical|None)|Process[A-Z][a-zA-Z]+|Wait[A-Z][a-zA-Z]+|Metric[A-Z][a-zA-Z]+)$")]
    private static partial Regex DotColour();

    [GeneratedRegex(@"^\{(?:Static|Dynamic)Resource (\w+)\}$")]
    private static partial Regex ResourceNamed();

    /// <summary>A XAML file's foregrounds in such a colour, by its key or by the health converter without its Text parameter; a progress bar's is its fill.</summary>
    public static IEnumerable<(string Name, string On, int Line)> TextColoursInXaml(string xaml)
    {
        XName named = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (var element in XDocument.Parse(xaml, LoadOptions.SetLineInfo).Descendants().Where(e => e.Name.LocalName != "ProgressBar"))
        {
            var value = element.Name.LocalName == "Setter" && ((string?)element.Attribute("Property"))?.EndsWith("Foreground", StringComparison.Ordinal) == true
                ? (string?)element.Attribute("Value")
                : element.Attributes().FirstOrDefault(a => a.Name.LocalName is "Foreground" or "TextElement.Foreground" or "TextBlock.Foreground")?.Value;
            var what = value is null ? null
                : ResourceNamed().Match(value) is { Success: true } key && DotColour().IsMatch(key.Groups[1].Value) ? key.Groups[1].Value
                : Regex.IsMatch(value, @"Converter=\{StaticResource Health(Brush)?\}") && !value.Contains("ConverterParameter=Text", StringComparison.Ordinal)
                    ? "Health, no ConverterParameter=Text," : null;
            if (what is not null)
                yield return (what, (string?)element.Attribute(named) ?? element.Name.LocalName, ((IXmlLineInfo)element).LineNumber);
        }
    }

    /// <summary>The same in code: such a key for a ForegroundProperty, or a Foreground set to a health or state brush. The dot beside a word keeps it.</summary>
    public static IEnumerable<Offence> TextColoursInCode(SyntaxTree tree, string file)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            var what = node switch
            {
                InvocationExpressionSyntax { ArgumentList.Arguments: { Count: 2 } args } call
                    when Name(call.Expression) == "SetResourceReference" && Name(args[0].Expression) == "ForegroundProperty"
                    => Results(args[1].Expression).Select(l => l.Token.ValueText).FirstOrDefault(key => DotColour().IsMatch(key)),
                InvocationExpressionSyntax { ArgumentList.Arguments: { Count: > 0 } args } call when Name(call.Expression) == "WithForeground"
                    => Results(args[^1].Expression).Select(l => l.Token.ValueText).FirstOrDefault(key => DotColour().IsMatch(key)),
                AssignmentExpressionSyntax set
                    when Name(set.Left) == "Foreground" && !IsDotRun(set) && LookedUp(set.Right).FirstOrDefault(key => DotColour().IsMatch(key)) is { } key
                    => key,
                AssignmentExpressionSyntax set
                    when Name(set.Left) == "Foreground" && set.Right.ToString() is var right
                         && (right.Contains("HealthBrushes.", StringComparison.Ordinal) || right.Contains("ProcessStates.", StringComparison.Ordinal))
                         && !IsDotRun(set)
                    => right,
                _ => null,
            };
            if (what is not null)
                yield return new Offence(file, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, what, "text colour");
        }
    }

    // A new Run("● ") { Foreground = … }: the dot beside a word.
    private static bool IsDotRun(AssignmentExpressionSyntax set) =>
        set.Parent?.Parent is BaseObjectCreationExpressionSyntax { ArgumentList: { } made } && made.ToString().Contains('●');

    // The keys a brush is looked up by: ThemeResources.BrushOf("…"), FindResource("…") and Resources["…"], in either arm of ?: or a switch's.
    private static IEnumerable<string> LookedUp(ExpressionSyntax e) => e switch
    {
        CastExpressionSyntax c          => LookedUp(c.Expression),
        ParenthesizedExpressionSyntax p => LookedUp(p.Expression),
        BinaryExpressionSyntax b        => LookedUp(b.Left).Concat(LookedUp(b.Right)),   // as Brush, ?? another
        PostfixUnaryExpressionSyntax u  => LookedUp(u.Operand),
        ConditionalExpressionSyntax c   => LookedUp(c.WhenTrue).Concat(LookedUp(c.WhenFalse)),
        SwitchExpressionSyntax s        => s.Arms.SelectMany(arm => LookedUp(arm.Expression)),
        InvocationExpressionSyntax { ArgumentList.Arguments: { Count: > 0 } args } call when Name(call.Expression) is "BrushOf" or "FindResource" or "TryFindResource"
                                        => Results(args[0].Expression).Select(l => l.Token.ValueText),
        ElementAccessExpressionSyntax { ArgumentList.Arguments: { Count: 1 } args }
                                        => Results(args[0].Expression).Select(l => l.Token.ValueText),
        _                               => [],
    };

    /// <summary>
    /// Charts that LiveCharts would colour by Windows' theme rather than the app's (#320): no transparent
    /// Background, or a legend without a LegendTextPaint. A XAML chart's paint is set in its code-behind,
    /// which may show the legend too; a legend is hidden until something shows it.
    /// </summary>
    public static IEnumerable<string> ChartsInXaml(string xaml, SyntaxTree? codeBehind)
    {
        XName named = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var set = codeBehind?.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>().ToList() ?? [];
        foreach (var chart in XDocument.Parse(xaml).Descendants().Where(e => IsChart(e.Name.LocalName)))
        {
            var name = (string?)chart.Attribute(named) ?? chart.Name.LocalName;
            var mine = set.Where(a => a.Left is MemberAccessExpressionSyntax m && m.Expression.ToString() == name).ToList();
            if ((string?)chart.Attribute("Background") != "Transparent")
                yield return $"{name}: no Background=\"Transparent\"";
            if (((string?)chart.Attribute("LegendPosition") is { } at && at != "Hidden"
                 || mine.Any(a => Name(a.Left) == "LegendPosition" && Name(a.Right) != "Hidden"))
                && !mine.Any(a => Name(a.Left) == "LegendTextPaint" && a.Right.ToString().Contains("ChartTheme.", StringComparison.Ordinal)))
                yield return $"{name}: a legend, and no LegendTextPaint from ChartTheme";
        }
    }

    /// <summary>The same for charts built in code, which say it all in their initializer, and the words of every axis: its labels and its name.</summary>
    public static IEnumerable<string> ChartsInCode(SyntaxTree tree)
    {
        foreach (var made in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Where(m => IsChart(TypeOf(m))))
        {
            var line = made.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var set  = made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().ToDictionary(a => a.Left.ToString(), a => a.Right) ?? [];
            if (!set.TryGetValue("Background", out var background) || Name(background) != "Transparent")
                yield return $"line {line}: no Background = Brushes.Transparent";
            if (set.TryGetValue("LegendPosition", out var legend) && Name(legend) != "Hidden"
                && !(set.TryGetValue("LegendTextPaint", out var paint) && paint.ToString().Contains("ChartTheme.", StringComparison.Ordinal)))
                yield return $"line {line}: a legend, and no LegendTextPaint from ChartTheme";
        }

        foreach (var made in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Where(m => TypeOf(m) is "Axis" or "DateTimeAxis"))
        {
            var line = made.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var set  = made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().ToDictionary(a => a.Left.ToString(), a => a.Right.ToString()) ?? [];
            if (!AxisText().IsMatch(set.GetValueOrDefault("LabelsPaint", "")))
                yield return $"line {line}: an axis whose LabelsPaint isn't a text colour from ChartTheme";
            if (set.ContainsKey("Name") && !AxisText().IsMatch(set.GetValueOrDefault("NamePaint", "")))
                yield return $"line {line}: an axis whose NamePaint isn't a text colour from ChartTheme";
        }
    }

    // The two axis colours, by a local of that name too, or a text key; not a line's colour.
    [GeneratedRegex("""^new SolidColorPaint\((ChartTheme\.(Muted)?AxisColor|axisColor|ChartTheme\.OfBrush\("\w+Text"\))\)""")]
    private static partial Regex AxisText();

    // The type's name, a target-typed new()'s from what it is returned as or assigned to the declaration of.
    private static string TypeOf(BaseObjectCreationExpressionSyntax made) => made is ObjectCreationExpressionSyntax named
        ? named.Type.ToString().Split('.')[^1]
        : (made.Ancestors().Select(a => a switch
          {
              MethodDeclarationSyntax m   => m.ReturnType,
              PropertyDeclarationSyntax p => p.Type,
              VariableDeclarationSyntax v => v.Type,
              _                           => null,
          }).FirstOrDefault(type => type is not null)?.ToString() ?? "").Split('.')[^1];

    private static bool IsChart(string type) => type is "CartesianChart" or "PieChart" or "PolarChart";

    // The string literals an expression can evaluate to: itself, either arm of ?:, a switch's arms.
    // Not a condition's strings, and not a key built with + (that one is only known at run time).
    private static IEnumerable<LiteralExpressionSyntax> Results(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => [l],
        ParenthesizedExpressionSyntax p => Results(p.Expression),
        ConditionalExpressionSyntax c   => Results(c.WhenTrue).Concat(Results(c.WhenFalse)),
        SwitchExpressionSyntax s        => s.Arms.SelectMany(arm => Results(arm.Expression)),
        _                               => [],
    };

    private static IParameterSymbol? ParameterOf(IMethodSymbol method, ArgumentSyntax arg, SeparatedSyntaxList<ArgumentSyntax> args) =>
        arg.NameColon is { } named
            ? method.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText)
            : method.Parameters.ElementAtOrDefault(args.IndexOf(arg));

    /// <summary>Hex colours in a XAML file: attribute values and element content (<c>&lt;Color&gt;#FF22C55E&lt;/Color&gt;</c>).</summary>
    public static int InXaml(string xaml) => XamlColour().Count(xaml);

    // Red, green and blue all written as numbers: by a colour method or type, or as three or more 0x literals.
    private static bool LiteralChannels(ArgumentListSyntax list, string? name)
    {
        var args = list.Arguments.Select(a => a.Expression).ToList();
        if (args.Count < 3)
            return false;
        if (name is not null && (ChannelMethods.Contains(name) || name.EndsWith("SKColor", StringComparison.Ordinal) || name == "Color"))
            return args.TakeLast(3).All(IsNumber);
        return args.All(a => IsNumber(a) && a.ToString().StartsWith("0x", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsNumber(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l => l.IsKind(SyntaxKind.NumericLiteralExpression),
        CastExpressionSyntax c    => IsNumber(c.Expression),
        _                         => false,
    };

    private static string? Name(ExpressionSyntax e) => e switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        IdentifierNameSyntax i         => i.Identifier.ValueText,
        _                              => null,
    };

    [GeneratedRegex("^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{4}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColour();

    [GeneratedRegex("(?<=[\">])#([0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{4}|[0-9A-Fa-f]{3})(?=[\"<])")]
    private static partial Regex XamlColour();
}
