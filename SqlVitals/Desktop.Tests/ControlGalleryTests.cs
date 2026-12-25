using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Engine.Models;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Each shared control in each of its states (#320), on the page and on a card, in both themes:
/// read off the picture, as Windows' own templates paint their own colours whatever the style says.
/// To look at: %TEMP%\SqlVitalsTests\page-template-rollout\gallery-*.png.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class ControlGalleryTests
{
    // WCAG AA: text to read, and what is only to be seen, such as an edge or a thumb.
    private const double ToRead = 4.5;
    private const double ToSee  = 3;

    // The light theme's TextMuted is 4.2:1 on the page and 4.0:1 on a grid's header.
    internal const double Muted = 3.9;

    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    public static TheoryData<string, string> Grounds => new()
    {
        { "DarkTheme", "BgDeep" }, { "DarkTheme", "BgCard" }, { "LightTheme", "BgDeep" }, { "LightTheme", "BgCard" },
    };

    // ── The controls ─────────────────────────────────────────────────────

    private static readonly string[] Servers = ["PROD-SQL01", "PROD-SQL02", "TEST-SQL01"];

    private static T Styled<T>(string key, Action<T>? set = null) where T : FrameworkElement, new()
    {
        var element = new T { Style = (Style)Application.Current.FindResource(key), HorizontalAlignment = HorizontalAlignment.Left };
        set?.Invoke(element);
        return element;
    }

    private static ComboBox Combo(bool editable = false, bool enabled = true) => new()
    {
        Width = 160, Height = 32, HorizontalAlignment = HorizontalAlignment.Left,
        ItemsSource = Servers, SelectedIndex = 1, IsEditable = editable, IsEnabled = enabled,
    };

    private static TabControl Tabs() => new()
    {
        Items =
        {
            new TabItem { Header = "Top queries", Content = new TextBlock { Text = "What the tab holds" } },
            new TabItem { Header = "Waits" },
            new TabItem { Header = "Hints", IsEnabled = false },
        },
    };

    private static DataGrid Grid()
    {
        var grid = new DataGrid { Height = 130, ItemsSource = new[] { 1, 2, 3, 4 }, Columns = { new DataGridTextColumn { Header = "Row", Binding = new Binding() } } };
        grid.Loaded += (_, _) => grid.SelectedIndex = 1;   // once shown, as by a click: before, its cells aren't selected with it
        return grid;
    }

    /// <summary>Each shared control in each state it can be put in without the mouse or the keyboard.</summary>
    internal static List<Control> Gallery() =>
    [
        Combo(), Combo(editable: true), Combo(enabled: false), Combo(editable: true, enabled: false),
        Styled<ComboBox>("ToolbarCombo", c => { c.ItemsSource = Servers; c.SelectedIndex = 0; }),
        Tabs(),
        Styled<ToggleButton>("ToolbarToggle", t => t.Content = "Pause"),
        Styled<ToggleButton>("ToolbarToggle", t => { t.Content = "Paused"; t.IsChecked = true; }),
        Styled<ToggleButton>("StartStopToggle", t => t.Content = "Start"),
        Styled<ToggleButton>("StartStopToggle", t => { t.Content = "Stop"; t.IsChecked = true; }),
        Styled<Button>("RefreshButton", b => b.Content = "Refresh"),
        Styled<Button>("SecondaryButton", b => b.Content = "Copy"),
        Grid(),
    ];

    private static void Shown(string theme, string ground, Func<IEnumerable<FrameworkElement>> elements, string? png, Action<Page> test) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var panel = new StackPanel { Margin = new Thickness(20) };
        foreach (var element in elements())
        {
            element.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(element);
        }
        var page = new Page { Content = panel };
        page.SetResourceReference(Page.BackgroundProperty, ground);
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, png, () => test(page), width: 500, height: 800);
    });

    private static Color Theme(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    // ── Every state but the open list ────────────────────────────────────

    [Theory, MemberData(nameof(Grounds))]
    public void EveryControl_CanBeRead_AndHasNoPatchOfTheOtherTheme(string theme, string ground)
    {
        Shown(theme, ground, Gallery, $"gallery-{ground}-{theme}.png", page =>
        {
            Assert.True(UiThread.Find<DataGridCell>(page).ElementAt(1).IsSelected);
            var texts = Texts(page);
            var behind = ControlPicture.Behind(page, texts);
            var wrong  = new List<string>();
            foreach (var text in texts)
            {
                var ratio = ControlPicture.Contrast(ColourOf(text), behind[text]);
                if (ratio < Least(text))
                    wrong.Add($"{Named(text)} is {ratio:N2}:1, {ColourOf(text)} on {behind[text]}");
                if (ControlPicture.IsLight(behind[text]) != (theme == "LightTheme"))
                    wrong.Add($"{Named(text)} is on {behind[text]}");
            }
            Assert.True(wrong.Count == 0, string.Join('\n', wrong));
            Assert.Equal(25, texts.Count);   // each control's text was found, and so measured
        });

        static double Least(FrameworkElement text) =>
            !text.IsEnabled ? ToSee : ColourOf(text) == Theme("TextMuted") ? Muted : ToRead;
    }

    private static List<FrameworkElement> Texts(DependencyObject root) => UiThread.Find<FrameworkElement>(root)
        .Where(e => e.IsVisible && e is TextBlock { Text.Length: > 0 } or TextBox).ToList();

    private static Color ColourOf(FrameworkElement text) =>
        ((SolidColorBrush)(text is TextBox box ? box.Foreground : ((TextBlock)text).Foreground)).Color;

    private static string Named(FrameworkElement text)
    {
        DependencyObject owner = text;
        while (owner is not (ComboBox or ComboBoxItem or TabItem or TabControl or ButtonBase or DataGrid) || owner is ToggleButton { TemplatedParent: ComboBox })
            owner = VisualTreeHelper.GetParent(owner);
        return $"{(text as TextBox)?.Text ?? ((TextBlock)text).Text} of {owner.GetType().Name}{(text.IsEnabled ? "" : " (disabled)")}";
    }

    // ── A tab ────────────────────────────────────────────────────────────

    // What a tab holds inherits from the tab: a header's colour or weight set there would spread to the whole page.
    [Theory, MemberData(nameof(Themes))]
    public void ASelectedTab_IsMarkedInItsHeader_AndItsContentLooksAsItDid(string theme)
    {
        Shown(theme, "BgDeep", () => [Tabs()], null, page =>
        {
            var tabs    = UiThread.Find<TabControl>(page).Single();
            var headers = UiThread.Find<TabItem>(tabs).Select(t => UiThread.Find<TextBlock>(t).Single()).ToList();
            var content = UiThread.Find<TextBlock>(tabs).Single(t => t.Text == "What the tab holds");
            Assert.Equal((Theme("AccentText"), FontWeights.SemiBold), (ColourOf(headers[0]), headers[0].FontWeight));
            Assert.Equal((Theme("TextMuted"), FontWeights.Normal), (ColourOf(headers[1]), headers[1].FontWeight));
            Assert.Equal((Theme("TextPrimary"), FontWeights.Normal), (ColourOf(content), content.FontWeight));
            Assert.Null(content.Cursor);

            // The line under the selected one.
            var line = new ControlPicture(page).At(headers[0], 8, headers[0].ActualHeight + 6);
            Assert.True(ControlPicture.Contrast(line, Theme("BgDeep")) >= ToSee, $"Under the selected tab there is only {line}.");

            tabs.SelectedIndex = 1;
            page.UpdateLayout();
            Assert.Equal(Theme("AccentText"), ColourOf(headers[1]));
            Assert.Equal(Theme("TextMuted"), ColourOf(headers[0]));
        });
    }

    // ── An open list ─────────────────────────────────────────────────────

    private static void Press(FrameworkElement on, Key key)
    {
        on.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(on)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
        UiThread.Wait(Task.Delay(50));
    }

    [Theory, MemberData(nameof(Themes))]
    public void AnOpenList_SaysWhichIsChosen_AndWhichTheMouseOrTheKeyboardIsOn(string theme)
    {
        Shown(theme, "BgDeep", () => [Combo()], null, page =>
        {
            var combo = UiThread.Find<ComboBox>(page).Single();
            var open  = UiThread.Find<ToggleButton>(combo).Single();

            // A press anywhere on the box opens it, on the value too.
            foreach (var x in new[] { 10, combo.ActualWidth / 2, combo.ActualWidth - 5 })
                Assert.Same(open, Above<ToggleButton>(combo.InputHitTest(new Point(x, combo.ActualHeight / 2))));
            TemplateRolloutTests.Click(open);
            UiThread.Wait(Task.Delay(100));
            Assert.True(combo.IsDropDownOpen);

            // It opens on the chosen item; down one is the last.
            Press(combo, Key.Down);
            var list  = (FrameworkElement)((Popup)combo.Template.FindName("PART_Popup", combo)).Child;
            Assert.True(list.ActualWidth >= combo.ActualWidth, $"The list is {list.ActualWidth:N0} wide.");
            var items = Enumerable.Range(0, 3).Select(i => (ComboBoxItem)combo.ItemContainerGenerator.ContainerFromIndex(i)).ToList();
            Assert.Equal([(false, false), (true, false), (false, true)], items.Select(i => (i.IsSelected, i.IsHighlighted)));
            TemplateRolloutTests.Render(list, $"gallery-list-{theme}.png");

            var texts  = items.Select(i => (FrameworkElement)UiThread.Find<TextBlock>(i).Single()).ToList();
            var behind = ControlPicture.Behind(list, texts);
            foreach (var text in texts)
            {
                var ratio = ControlPicture.Contrast(ColourOf(text), behind[text]);
                Assert.True(ratio >= ToRead, $"{Named(text)} is {ratio:N2}:1, {ColourOf(text)} on {behind[text]}");
                Assert.Equal(theme == "LightTheme", ControlPicture.IsLight(behind[text]));
            }
            // Not Windows' grey for the chosen one, which looks like any other.
            var expected = new[] { Theme("ComboItemFill"), ControlPicture.Over(Theme("ComboItemSelectedFill"), Theme("BgCard")), ControlPicture.Over(Theme("SelectionWash"), Theme("BgCard")) };
            Assert.All(texts.Zip(expected), t => Assert.True(ControlPicture.Contrast(behind[t.First], t.Second) < 1.02, $"{Named(t.First)} is on {behind[t.First]}, not {t.Second}"));

            // The one it is on has an edge.
            var picture = new ControlPicture(list);
            Assert.True(ControlPicture.Contrast(picture.At(items[2], 20, 0.5), behind[texts[0]]) >= ToSee, "The highlighted item has no edge.");
            Assert.True(ControlPicture.Contrast(picture.At(items[0], 20, 0.5), behind[texts[0]]) < 1.1, "An item it isn't on has an edge.");

            Press(combo, Key.Enter);
            Assert.False(combo.IsDropDownOpen);
            Assert.Equal("TEST-SQL01", combo.SelectedItem);

            // Opened again and picked with the mouse.
            combo.IsDropDownOpen = true;
            UiThread.Wait(Task.Delay(100));
            items[0].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.False(combo.IsDropDownOpen);
            Assert.Equal("PROD-SQL01", combo.SelectedItem);
        });
    }

    private static T? Above<T>(IInputElement? hit) where T : DependencyObject
    {
        var at = hit as DependencyObject;
        while (at is not null and not T)
            at = VisualTreeHelper.GetParent(at);
        return at as T;
    }

    // ── The keyboard ─────────────────────────────────────────────────────

    // The one difference between the pictures is the ring: its colour, against what was there before.
    // A button and a tab have it when the keyboard moved to them; a click leaves the focus there and no ring.
    // A combo box has it whichever way the focus came: it says where the typing goes.
    [Theory, MemberData(nameof(Grounds))]
    public void WhereTheKeyboardIs_HasARing_AndAClickedButtonHasNone(string theme, string ground)
    {
        static IEnumerable<FrameworkElement> Focusable() =>
        [
            new TextBox { Width = 60, Text = "elsewhere" }, Combo(), Combo(editable: true), Tabs(),
            Styled<ToggleButton>("ToolbarToggle", t => t.Content = "Pause"), Styled<ToggleButton>("StartStopToggle", t => t.Content = "Start"),
            Styled<Button>("RefreshButton", b => b.Content = "Refresh"), Styled<Button>("SecondaryButton", b => b.Content = "Copy"),
            Styled<Button>("NavArrowButton", b => b.Content = "\uE72B"),
        ];
        Shown(theme, ground, Focusable, null, page =>
        {
            using var usual = LastInput.OnlyAfterTheKeyboard();
            Window.GetWindow(page)!.Activate();
            // The window's own: a button's ring is over the page, not in it.
            var root      = (FrameworkElement)VisualTreeHelper.GetChild(Window.GetWindow(page)!, 0);
            var controls  = ((StackPanel)page.Content).Children.Cast<Control>().ToList();
            var elsewhere = controls[0];
            foreach (var (control, previous) in controls.Skip(1).Zip(controls))
            {
                Control target = control switch
                {
                    TabControl                    => UiThread.Find<TabItem>(control).First(),
                    ComboBox { IsEditable: true } => UiThread.Find<TextBox>(control).Single(),
                    _                             => control,
                };
                var ringed = target is TabItem ? target : control;
                var name   = control is ButtonBase b ? $"{b.Content}" : target.GetType().Name;
                Assert.True(LastInput.Focus(elsewhere, after: Mouse.PrimaryDevice));
                var before = new ControlPicture(root);

                // In code after the mouse, as a page does it.
                Assert.True(LastInput.Focus(target, after: Mouse.PrimaryDevice), $"{name} can't be focused.");
                Assert.True(target.IsKeyboardFocused);
                AssertRing(shown: control is ComboBox, "focused after the mouse");

                if (control is not ComboBox)
                {
                    LastInput.Focus(elsewhere, after: Mouse.PrimaryDevice);
                    LastInput.Click(target);
                    Assert.True(target.IsKeyboardFocused, $"{name} doesn't take the focus when clicked.");
                    AssertRing(shown: false, "clicked");
                }

                // Tab, from the control before it.
                LastInput.Focus(previous switch
                {
                    TabControl                    => UiThread.Find<TabItem>(previous).First(),
                    ComboBox { IsEditable: true } => UiThread.Find<TextBox>(previous).Single(),
                    _                             => previous,
                }, after: Mouse.PrimaryDevice);
                LastInput.Key(Key.Tab, page);
                Assert.True(target.IsKeyboardFocused, $"Tab went to {Keyboard.FocusedElement}, not to {name}.");
                AssertRing(shown: true, "reached with Tab");

                void AssertRing(bool shown, string how)
                {
                    var (ring, under, pixels) = new ControlPicture(root).NewAround(ringed, before);
                    if (!shown)
                    {
                        Assert.True(pixels == 0, $"{name}, {how}, has a ring: {pixels} pixels differ.");
                        return;
                    }
                    Assert.True(pixels >= target.ActualWidth, $"{name}, {how}, looks the same: {pixels} pixels differ.");
                    var ratio = ControlPicture.Contrast(ring, under);
                    Assert.True(ratio >= ToSee, $"The ring of {name} is {ratio:N2}:1, {ring} on {under}.");
                }
            }
        });
    }

    // ── A selected row ───────────────────────────────────────────────────

    // Four of the pages had grids whose own RowBackground hid which row was selected.
    [Theory, MemberData(nameof(Themes))]
    public void ASelectedRow_Shows_OnAPageWhoseGridHidIt(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = Wave2Pages.ResourceQueries(new FakeRepository());
        // The page's own grid, styles and all, with rows that aren't in a group.
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, null, () =>
        {
            var grid = page.ReadsGrid;
            BindingOperations.ClearBinding(grid, ItemsControl.ItemsSourceProperty);
            grid.ItemsSource = Enumerable.Range(1, 4).Select(i => new ResourceIntensiveQuery($"SELECT {i}", "SalesDb", null, i, i, i, i, i, i, i, i, i, DateTime.Now, DateTime.Now, DateTime.Now, null, i, "Ad-Hoc")).ToList();
            UiThread.Wait(Task.Delay(100));
            var plain = Row(page, grid);
            grid.SelectedIndex = 2;
            page.UpdateLayout();
            var selected = Row(page, grid);

            Assert.NotEqual(plain, selected);
            Assert.True(selected.B > selected.G, $"The selected row is {selected}, not violet.");
        });

        static Color Row(Page page, DataGrid grid)
        {
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(2);
            return new ControlPicture(page).At(row, 3, row.ActualHeight / 2);
        }
    });

    // ── The scrollbars ───────────────────────────────────────────────────

    [Theory, MemberData(nameof(Grounds))]
    public void AScrollBar_IsSeen_AndAClickBesideItsThumbMovesAPage(string theme, string ground)
    {
        static IEnumerable<FrameworkElement> Scroller() =>
        [
            new ScrollViewer { Height = 300, Width = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Width = 900, Height = 900 } },
        ];
        Shown(theme, ground, Scroller, $"gallery-scrollbars-{ground}-{theme}.png", page =>
        {
            var scroller = UiThread.Find<ScrollViewer>(page).First();
            var picture  = new ControlPicture(page);
            foreach (var bar in UiThread.Find<ScrollBar>(scroller))
            {
                var thumb = bar.Track.Thumb;
                var seen  = picture.At(thumb, thumb.ActualWidth / 2, thumb.ActualHeight / 2);
                var ratio = ControlPicture.Contrast(seen, Theme(ground));
                Assert.True(ratio >= ToSee, $"The thumb of the {bar.Orientation} bar is {ratio:N2}:1, {seen} on {Theme(ground)}.");
                Assert.Equal(Theme(ground), picture.At(bar, bar.ActualWidth - 3, bar.ActualHeight - 3));

                var beside = Above<RepeatButton>(bar.InputHitTest(new Point(bar.ActualWidth - 6, bar.ActualHeight - 6)));
                Assert.Same(bar.Track.IncreaseRepeatButton, beside);
                TemplateRolloutTests.Click(beside!);
                TemplateRolloutTests.Click(beside!);
                TemplateRolloutTests.Click(bar.Track.DecreaseRepeatButton);
                page.UpdateLayout();
                var (offset, shown) = bar.Orientation == Orientation.Vertical ? (scroller.VerticalOffset, scroller.ViewportHeight) : (scroller.HorizontalOffset, scroller.ViewportWidth);
                Assert.Equal(shown, offset, 1.0);
            }
            // The corner where the two bars meet.
            Assert.Equal(Theme(ground), new ControlPicture(page).At(scroller, scroller.ActualWidth - 5, scroller.ActualHeight - 5));
        });
    }

    // ── What must not be a style of every toggle button ──────────────────

    [Fact]
    public void AToggleButton_WithoutAKey_IsAsItWas() => UiThread.Run(() =>
    {
        // FoldSection, the verdict's Details and the grids' group headers are toggles that style themselves.
        Assert.Null(Application.Current.Resources[typeof(ToggleButton)]);
        Assert.NotNull(Application.Current.Resources[typeof(ComboBox)]);
    });
}

/// <summary>An element as it is drawn, to read its colours. Its background has to be opaque.</summary>
internal sealed class ControlPicture
{
    private readonly FrameworkElement _root;
    private readonly int _width;
    private readonly int _height;
    private readonly uint[] _pixels;

    public ControlPicture(FrameworkElement root)
    {
        _root   = root;
        _width  = (int)root.ActualWidth;
        _height = (int)root.ActualHeight;
        _pixels = new uint[_width * _height];
        var bitmap = new RenderTargetBitmap(_width, _height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(SmallScreen.Whole(root));
        bitmap.CopyPixels(_pixels, _width * 4, 0);
    }

    /// <summary>The pixel at a point of an element.</summary>
    public Color At(FrameworkElement element, double x, double y)
    {
        var at = element.TranslatePoint(new Point(x, y), _root);
        return Of(_pixels[(int)at.Y * _width + (int)at.X]);
    }

    /// <summary>What is behind each text: the commonest pixel of its box, in a picture without the texts.</summary>
    public static Dictionary<FrameworkElement, Color> Behind(FrameworkElement root, IReadOnlyList<FrameworkElement> texts)
    {
        foreach (var text in texts)
            text.Opacity = 0;
        root.UpdateLayout();
        var picture = new ControlPicture(root);
        foreach (var text in texts)
            text.ClearValue(UIElement.OpacityProperty);
        return texts.ToDictionary(t => t, t => Of(Commonest(picture.Box(t, 0).Select(i => picture._pixels[i]))));
    }

    /// <summary>What an earlier picture didn't have, on an element's edge and just outside it: the new pixels' commonest colour, what was there, and how many.</summary>
    public (Color Now, Color Before, int Pixels) NewAround(FrameworkElement element, ControlPicture before)
    {
        var differ = Box(element, 4).Except(Box(element, -2)).Where(i => _pixels[i] != before._pixels[i]).ToList();
        if (differ.Count == 0)
            return (default, default, 0);
        var now  = Commonest(differ.Select(i => _pixels[i]));
        var same = differ.Where(i => _pixels[i] == now).ToList();
        return (Of(now), Of(Commonest(same.Select(i => before._pixels[i]))), same.Count);
    }

    /// <summary>The sides of an element with nothing new just outside them along most of their length: where a ring is cut off.</summary>
    public List<string> SidesWithout(FrameworkElement element, ControlPicture before)
    {
        var box = element.TransformToAncestor(_root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bool New(double x, double y) => x >= 0 && y >= 0 && x < _width && y < _height && (int)y * _width + (int)x is var i && _pixels[i] != before._pixels[i];
        double Along(double length, Func<double, double, bool> at) =>   // of the middle, as the corners are round
            Enumerable.Range(8, Math.Max(1, (int)length - 16)).Average(d => Enumerable.Range(1, 4).Any(outside => at(d, outside)) ? 1.0 : 0);
        return new (string Side, double Drawn)[]
        {
            ("left",   Along(box.Height, (d, o) => New(box.Left - o, box.Top + d))), ("right",  Along(box.Height, (d, o) => New(box.Right - 1 + o, box.Top + d))),
            ("top",    Along(box.Width,  (d, o) => New(box.Left + d, box.Top - o))), ("bottom", Along(box.Width,  (d, o) => New(box.Left + d, box.Bottom - 1 + o))),
        }.Where(s => s.Drawn < 0.9).Select(s => s.Side).ToList();
    }

    private IEnumerable<int> Box(FrameworkElement element, double around)
    {
        var box = element.TransformToAncestor(_root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        box.Inflate(around, around);
        box.Intersect(new Rect(0, 0, _width, _height));
        Assert.True(box is { IsEmpty: false, Width: >= 2, Height: >= 2 }, $"{element} isn't in the picture.");
        for (var y = (int)box.Top; y < (int)box.Bottom; y++)
            for (var x = (int)box.Left; x < (int)box.Right; x++)
                yield return y * _width + x;
    }

    private static uint Commonest(IEnumerable<uint> pixels) => pixels.CountBy(p => p).MaxBy(p => p.Value).Key;

    private static Color Of(uint pixel)
    {
        Assert.Equal(255u, pixel >> 24);
        return Color.FromRgb((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel);
    }

    public static bool IsLight(Color colour) => Luminance(colour) > 0.35;

    /// <summary>WCAG's contrast ratio, 1 to 21.</summary>
    public static double Contrast(Color one, Color other)
    {
        var (a, b) = (Luminance(one), Luminance(other));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>A colour that lets some of what is behind it through, as it looks there.</summary>
    public static Color Over(Color colour, Color behind)
    {
        byte Mixed(byte one, byte other) => (byte)Math.Round(other + (one - other) * colour.A / 255.0);
        return Color.FromRgb(Mixed(colour.R, behind.R), Mixed(colour.G, behind.G), Mixed(colour.B, behind.B));
    }

    private static double Luminance(Color colour)
    {
        static double Linear(byte part) => part / 255.0 is var x && x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(colour.R) + 0.7152 * Linear(colour.G) + 0.0722 * Linear(colour.B);
    }
}
