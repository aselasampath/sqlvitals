using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The themes' text colours against what they are written on (#320): 4.5:1 in both themes, whatever
/// a render happens to show. <see cref="ContrastProbe"/> then checks the pages as they are drawn.
/// </summary>
public sealed class ThemeContrastTests
{
    // The hint boxes' washes, which the pages write themselves (Plan Cache Health, Stale Statistics, Export).
    private const string PurpleHint = "#1A7C3AED", AmberHint = "#1AFBBF24", RedHint = "#1AEF4444", PurpleButton = "#227C3AED";
    // The washes of a grid's rows that need a look (File I/O, Query Store, Configuration Checks).
    private const string AmberRow = "#1FF59E0B", RedRow = "#26EF4444";
    // The focus banner's, the accent at 12 %.
    private const string FocusBanner = "#1F7C3AED";

    // A status's colour is written on the page, a card, the drawer and the sidebar, in any row of a grid.
    private static readonly string[] Anywhere =
    [
        "BgDeep", "BgCard", "BgSidebar", "BgCard + GridRowStripe", "BgCard + GridRowHover", "BgCard + SelectionWash",
        $"BgCard + {AmberRow}", $"BgCard + {RedRow}",
    ];

    /// <summary>Each text key, and what it is written on: a key, then the washes over it. A new <c>…Text</c> key goes in here.</summary>
    private static readonly Dictionary<string, string[]> WrittenOn = new()
    {
        ["TextPrimary"]        = [.. Anywhere, "BgSidebar + HoverWash", "SecondaryButtonHoverFill", "BgCard + HealthGoodTint", "BgCard + HealthWarningTint",
                                  "BgCard + HealthCriticalTint", "BgCard + HealthNoneTint", "BgDeep + HealthWarningTint",
                                  "BgCard + ConnectionActiveTint", "BgCard + ConnectionBackgroundTint"],
        ["TextMuted"]          = [.. Anywhere, "BgSidebar + HoverWash", "BgCard + HealthNoneTint", $"BgDeep + {PurpleHint}", $"BgCard + {PurpleHint}"],
        ["SuccessText"]        = [.. Anywhere, "BgCard + HealthGoodTint"],
        ["WarningText"]        = [.. Anywhere, "BgCard + HealthWarningTint", $"BgCard + {AmberHint}"],
        ["DangerText"]         = [.. Anywhere, "BgCard + HealthCriticalTint", $"BgDeep + {RedHint}"],
        ["AccentText"]         = [.. Anywhere, $"BgDeep + {PurpleHint}", $"BgCard + {PurpleButton}", $"BgDeep + {FocusBanner}"],
        ["InfoText"]           = [.. Anywhere],
        // The sidebar's findings, on a row that may be the page on screen or under the mouse.
        ["HealthWarningText"]  = ["BgSidebar", "BgSidebar + NavActiveFill", "BgSidebar + HoverWash", "BgCard + HealthWarningTint", "BgDeep + HealthWarningTint"],
        ["HealthCriticalText"] = ["BgSidebar", "BgSidebar + NavActiveFill", "BgSidebar + HoverWash"],
        // The top bar, and Table Statistics.
        ["LiveBadgeText"]      = ["BgSidebar + LiveBadgeFill"],
        ["SnapshotBadgeText"]  = ["BgSidebar + SnapshotBadgeFill"],
        ["HistoryBadgeText"]   = ["BgSidebar + HistoryBadgeFill"],
        ["StaleText"]          = [.. Anywhere],
        // The sidebar's page on screen, and Settings' menu.
        ["NavActiveText"]      = ["BgSidebar + NavActiveFill", "BgDeep + NavActiveFill", "BgCard + NavActiveFill"],
        ["PrimaryButtonText"]  = ["PrimaryButtonFill"],
        ["CountBadgeText"]     = ["CountBadgeFill"],
        ["OnAccentText"]       = ["Accent"],
    };

    // ── PR 3 of #320 (control templates) ─────────────────────────────────
    // Not checked: only its values fix these. MOVE THEM UP into the table once it is merged, and empty this.
    private static readonly Dictionary<string, string[]> UntilPr3 = new()
    {
        ["TextMuted"]             = ["GridHeaderFill"],
        ["PrimaryButtonText"]     = ["PrimaryButtonHoverFill"],
        ["ComboItemSelectedText"] = ["ComboItemSelectedFill"],
    };

    [Theory]
    [InlineData("LightTheme")]
    [InlineData("DarkTheme")]
    public void EveryTextColour_CanBeRead_OnEverythingItIsWrittenOn(string theme) => UiThread.Run(() =>
    {
        var keys  = Load(theme);
        var below = WrittenOn
            .SelectMany(text => text.Value.Select(on => (Text: text.Key, On: on, Ratio: ContrastProbe.Ratio(Colour(keys, text.Key), On(keys, on)))))
            .Where(pair => pair.Ratio < 4.5)
            .Select(pair => $"{pair.Text} on {pair.On}: {pair.Ratio:0.00}:1")
            .ToList();

        Assert.True(below.Count == 0, $"Below 4.5:1 in {theme}:\n" + string.Join('\n', below));
    });

    [Fact]
    public void EveryTextKeyOfTheThemes_IsInTheTable()
    {
        var missing = TextKeys().Except(WrittenOn.Keys).Except(UntilPr3.Keys).ToList();

        Assert.True(missing.Count == 0, $"Say in {nameof(WrittenOn)} what these are written on: " + string.Join(", ", missing));
        Assert.Empty(WrittenOn.Keys.Except([.. TextKeys(), "TextPrimary", "TextMuted"]));
    }

    // Names of their own for where they are used; one set of colours, so a theme has one red to read.
    [Theory]
    [InlineData("LightTheme")]
    [InlineData("DarkTheme")]
    public void TheNamedTextKeys_AreTheStatusColours(string theme) => UiThread.Run(() =>
    {
        var keys = Load(theme);
        foreach (var (name, status) in new[]
                 {
                     ("HealthWarningText", "WarningText"), ("HealthCriticalText", "DangerText"), ("StaleText", "WarningText"),
                     ("LiveBadgeText", "SuccessText"), ("SnapshotBadgeText", "InfoText"), ("HistoryBadgeText", "WarningText"), ("NavActiveText", "AccentText"),
                 })
            Assert.True(Colour(keys, status) == Colour(keys, name), $"{name} is {Colour(keys, name)}, {status} {Colour(keys, status)}");
    });

    [Fact]
    public void TheRatio_IsWcags()
    {
        Assert.Equal(21, ContrastProbe.Ratio(Colors.Black, Colors.White), 2);
        Assert.Equal(1, ContrastProbe.Ratio(Colors.Red, Colors.Red), 2);
        Assert.Equal(4.54, ContrastProbe.Ratio(Color.FromRgb(0x76, 0x76, 0x76), Colors.White), 2);   // the grey WCAG's own examples stop at
    }

    private static ResourceDictionary Load(string theme) =>
        (ResourceDictionary)Application.LoadComponent(new Uri($"/SqlVitals.Desktop;component/Styles/{theme}.xaml", UriKind.Relative));

    private static HashSet<string> TextKeys() =>
        Regex.Matches(File.ReadAllText(Path.Combine(DesktopSource.Dir, "Styles/LightTheme.xaml")), "<SolidColorBrush x:Key=\"(\\w+Text)\"")
             .Select(m => m.Groups[1].Value).ToHashSet();

    private static Color On(ResourceDictionary keys, string layers) =>
        layers.Split(" + ").Select(layer => Colour(keys, layer)).Aggregate((under, wash) => ContrastProbe.Over(wash, under));

    private static Color Colour(ResourceDictionary keys, string key) =>
        key.StartsWith('#') ? (Color)ColorConverter.ConvertFromString(key) : ((SolidColorBrush)keys[key]).Color;
}
