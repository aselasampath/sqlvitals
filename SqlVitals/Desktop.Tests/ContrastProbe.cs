using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Whether every text of a rendered page can be read (#320): 4.5:1 against what is really behind it,
/// 3:1 for large text and for icons (WCAG AA). The tests that render a page, the shell or a window
/// check their picture with it. What is behind a text is read from the pixels: the element is drawn
/// once with its texts left out, and once with each text's box in a colour of its own, which says
/// where the text is on show at all: not scrolled away, nor under something else.
/// </summary>
internal static class ContrastProbe
{
    /// <summary>A text, and how it reads. <see cref="In"/> is the controls it is in, the nearest first.</summary>
    internal sealed record Reading(string Theme, string Picture, string Text, string In, Color Colour, Color Behind, double Ratio, double Minimum)
    {
        public bool IsBelow => Ratio < Minimum;

        public override string ToString() => $"{Ratio:0.00}:1 of {Minimum:0.0}  {Colour} on {Behind}  \"{Text}\"  in {In}";
    }

    /// <summary>
    /// What a picture's check rests on: the readings, and how many texts the layout puts on show. The
    /// two differ by what is under something else, or isn't in a plain colour, so can't be measured.
    /// </summary>
    internal sealed record Measured(List<Reading> Readings, int OnShow)
    {
        public double Share => OnShow == 0 ? 1 : (double)Readings.Count / OnShow;
    }

    // Measured on 311 pictures (#320): nearly all have every text; those with something over the page
    // (the quick switcher, the slid-over sidebar) 92 to 97 %. One with more behind says so itself.
    internal const double LeastShare = 0.9;

    // CONTRAST_REPORT=<file> also writes every reading to the file, and each picture's share: to compare two builds.
    private static readonly string? Report = Environment.GetEnvironmentVariable("CONTRAST_REPORT");

    /// <summary>Fails when a text in the element can't be read, or when fewer than <paramref name="atLeast"/>, or too small a share of those on show, could be checked.</summary>
    public static void Check(FrameworkElement root, string picture, int atLeast = 3, double leastShare = LeastShare)
    {
        var measured = Measure(root, picture);
        if (Report is not null)
        {
            var readings = measured.Readings;
            lock (typeof(ContrastProbe))
            {
                File.AppendAllText(Report + ".shares", FormattableString.Invariant($"{measured.Share:0.000}\t{readings.Count}\t{measured.OnShow}\t{picture}\n"));
                File.AppendAllLines(Report, readings.Select(r => string.Join('\t', r.Theme, r.Picture, FormattableString.Invariant($"{r.Ratio:0.00}"), r.Minimum, r.Colour, r.Behind,
                                                                             ContrastAllowed.Entry(r)?.Section ?? "", r.In, r.Text)));
            }
        }
        var problem = Problem(picture, measured, atLeast, leastShare);
        Assert.True(problem is null, problem);
    }

    /// <summary>What is wrong with a picture's readings; null when every text can be read.</summary>
    internal static string? Problem(string picture, Measured measured, int atLeast, double leastShare = LeastShare)
    {
        var readings = measured.Readings;
        if (readings.Count < atLeast)
            return $"{picture}: only {readings.Count} texts found to check, expected {atLeast} or more.";
        if (measured.Share < leastShare)
            return FormattableString.Invariant($"{picture}: only {readings.Count} of the {measured.OnShow} texts on show could be measured, expected {leastShare:P0} or more.");
        var stale = ContrastAllowed.Stale(picture, readings).ToList();
        if (stale.Count > 0)
            return $"No text needs these exceptions any more. Take them out of {nameof(ContrastAllowed)}:\n  " + string.Join("\n  ", stale);
        var below = readings.Where(r => r.IsBelow && ContrastAllowed.Entry(r) is null).OrderBy(r => r.Ratio).ToList();
        return below.Count == 0 ? null
            : $"{picture} has {below.Count} texts that can't be read in the {below[0].Theme} theme. Use a text key (SuccessText, WarningText, " +
              "DangerText, AccentText, InfoText, TextMuted), not a dot's colour:\n  " + string.Join("\n  ", below.Take(25));
    }

    /// <summary>Each tab the page isn't on, drawn (and so checked) by <paramref name="render"/>; back on the one it was on at the end.</summary>
    public static void RenderOtherTabs(FrameworkElement root, string picture, Action<FrameworkElement, string> render)
    {
        foreach (var tabs in UiThread.Find<TabControl>(root).Where(t => t.ActualHeight > 0).ToList())
        {
            var was = tabs.SelectedIndex;
            try
            {
                foreach (var tab in tabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible && t.IsEnabled && !t.IsSelected).ToList())
                {
                    tabs.SetCurrentValue(Selector.SelectedIndexProperty, tabs.Items.IndexOf(tab));
                    UiThread.Wait(Task.Delay(60));   // the tab lays out its rows
                    root.UpdateLayout();
                    var header = string.Join('-', $"{tab.Header}".Split(Path.GetInvalidFileNameChars()));
                    render(root, $"{Path.ChangeExtension(picture, null)} · {header}.png");
                }
            }
            finally
            {
                tabs.SetCurrentValue(Selector.SelectedIndexProperty, was);
                root.UpdateLayout();
            }
        }
    }

    /// <summary>Every text on show in the element, with its contrast.</summary>
    internal static List<Reading> Read(FrameworkElement root, string picture) => Measure(root, picture).Readings;

    /// <summary>The same, with how many there were to measure.</summary>
    internal static Measured Measure(FrameworkElement root, string picture)
    {
        root.UpdateLayout();
        int width = (int)root.ActualWidth, height = (int)root.ActualHeight;
        var texts = Texts(root).ToList();
        if (width < 1 || height < 1 || texts.Count == 0)
            return new([], texts.Count);

        var page  = ((SolidColorBrush)root.FindResource("BgDeep")).Color;
        var theme = Luminance(page) < 0.2 ? "dark" : "light";
        uint[] without, marked;
        // What is said of each text while it is still as the page has it.
        var parts = texts.Select(t => t is TextBlock block ? Parts(block).ToList() : [Whole((TextBox)t)]).ToList();
        var dims  = texts.Select(t => Dimmed(t, root)).ToList();
        var words = parts.Select(of => of.Where(p => !string.IsNullOrWhiteSpace(p.Text) && !IsDot(p.Text)).ToList()).ToList();
        var onShow = Enumerable.Range(0, texts.Count).Where(i => IsOnShow(texts[i], root, width, height)).Sum(i => words[i].Count);
        try
        {
            foreach (var text in texts)
                Hide(text);
            without = Pixels(root, width, height);
            for (var i = 0; i < texts.Count; i++)
                Mark(texts[i], Marker(i));
            marked = Pixels(root, width, height);
        }
        finally
        {
            foreach (var text in texts)
                Restore(text);
            root.UpdateLayout();
        }

        var readings = new List<Reading>();
        for (var i = 0; i < texts.Count; i++)
        {
            if (Behind(texts[i], root, without, marked, width, height, exact: texts[i] is TextBlock && dims[i] == 1 ? Marker(i) : null) is not { } pixel)
                continue;
            var behind = Over(pixel, page);
            if (texts[i] is TextBlock { Background: SolidColorBrush own })
                behind = Over(Faded(own, dims[i]), behind);
            foreach (var part in words[i])
                if (part.Brush is SolidColorBrush brush)
                {
                    var colour = Over(Faded(brush, dims[i]), behind);
                    readings.Add(new Reading(theme, picture, Short(part.Text), In(texts[i], root), brush.Color, behind, Ratio(colour, behind),
                                             part.IsIcon || part.Size >= 24 || part is { Size: >= 18.66, IsBold: true } ? 3 : 4.5));
                }
        }
        return new(readings, onShow);
    }

    // ── Colours ──────────────────────────────────────────────────────────

    /// <summary>WCAG's contrast ratio of two opaque colours, 1 to 21.</summary>
    internal static double Ratio(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>A colour laid over an opaque one.</summary>
    internal static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte u) => (byte)Math.Round(t * a + u * (1 - a));
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    private static double Luminance(Color c)
    {
        static double Linear(byte v) => v / 255.0 is var x && x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static Color Faded(SolidColorBrush brush, double opacity) =>
        Color.FromArgb((byte)Math.Round(brush.Color.A * brush.Opacity * opacity), brush.Color.R, brush.Color.G, brush.Color.B);

    // ── The texts ────────────────────────────────────────────────────────

    // A disabled control's text may be faint, so that is not asked of it.
    private static IEnumerable<FrameworkElement> Texts(DependencyObject under)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(under); i++)
        {
            var child = VisualTreeHelper.GetChild(under, i);
            if (child is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: 0 } or UIElement { IsEnabled: false })
                continue;
            if (child is TextBlock { ActualWidth: > 1 } or TextBox { ActualWidth: > 1, Text.Length: > 0 })
                yield return (FrameworkElement)child;
            foreach (var deeper in Texts(child))
                yield return deeper;
        }
    }

    private sealed record Part(string Text, Brush? Brush, double Size, bool IsBold, bool IsIcon);

    // A text block's runs, each with its own colour, or its text as a whole.
    private static IEnumerable<Part> Parts(TextBlock block)
    {
        var runs = Runs(block).ToList();
        return runs.Count > 0
            ? runs.Select(r => new Part(r.Text, r.Foreground, r.FontSize, IsBold(r.FontWeight), IsIcon(r.Text, r.FontFamily)))
            : [new Part(block.Text, block.Foreground, block.FontSize, IsBold(block.FontWeight), IsIcon(block.Text, block.FontFamily))];
    }

    private static Part Whole(TextBox box) => new(box.Text, box.Foreground, box.FontSize, IsBold(box.FontWeight), IsIcon: false);

    // Not by Inlines, which makes a text block with one plain text a complex one for good.
    private static IEnumerable<Run> Runs(DependencyObject of)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(of))
            if (child is Run run)
                yield return run;
            else if (child is Span span)
                foreach (var deeper in Runs(span))
                    yield return deeper;
    }

    private static bool IsBold(FontWeight weight) => weight.ToOpenTypeWeight() >= 700;

    // An icon font's glyph, or a symbol on its own: "✓", "!", "▶".
    private static bool IsIcon(string text, FontFamily font) =>
        font.Source.Contains("MDL2") || font.Source.Contains("Fluent") || (text.Trim() is { Length: 1 } one && !char.IsLetterOrDigit(one[0]));

    // A dot of a status's or a line's colour, with the words beside it.
    private static bool IsDot(string text) => text.Trim() is "●" or "■" or "•" or "·";

    private static double Dimmed(FrameworkElement text, Visual root)
    {
        var opacity = 1.0;
        for (DependencyObject? at = text; at is not null; at = at == root ? null : VisualTreeHelper.GetParent(at))
            if (at is UIElement element)
                opacity *= element.Opacity;
        return opacity;
    }

    // Whether the layout leaves enough of the text's box to see: inside the picture, and inside every
    // scrolling or clipping element it is in.
    private static bool IsOnShow(FrameworkElement text, Visual root, int width, int height)
    {
        var box = text.TransformToAncestor(root).TransformBounds(new Rect(text.RenderSize));
        for (DependencyObject? at = text; at is Visual visual && at != root; at = VisualTreeHelper.GetParent(at))
            if (VisualTreeHelper.GetClip(visual) is { } clip)
                box.Intersect(visual.TransformToAncestor(root).TransformBounds(clip.Bounds));
        if (box.IsEmpty)
            return false;
        box.Offset(VisualTreeHelper.GetOffset(root));
        box.Intersect(new Rect(0, 0, width, height));
        return box is { IsEmpty: false, Width: >= 4, Height: >= 4 };
    }

    private static string Short(string text) => text.ReplaceLineEndings(" ").Trim() is var line && line.Length > 60 ? line[..60] + "…" : line;

    private static string In(FrameworkElement text, Visual root)
    {
        var names = new List<string>();
        if (!string.IsNullOrEmpty(text.Name))
            names.Add(text.Name);
        for (var at = VisualTreeHelper.GetParent(text); at is not null && at != root; at = VisualTreeHelper.GetParent(at))
            if (at is Control and not ContentControl { Name: "", IsTabStop: false } || at is DataGridCell or TabItem)
                names.Add(at.GetType().Name + (at is DataGridCell { IsSelected: true } ? " selected" : "") + (((Control)at).Name is { Length: > 0 } name ? ":" + name : ""));
        return names.Count == 0 ? root.GetType().Name : string.Join(" < ", names);
    }

    // ── The two drawings ─────────────────────────────────────────────────

    // SetCurrentValue, so a local value, a binding or a style's setter is still there to go back to.
    private static void Hide(FrameworkElement text)
    {
        if (text is TextBlock)
            text.SetCurrentValue(UIElement.OpacityProperty, 0.0);
        else
            text.SetCurrentValue(Control.ForegroundProperty, Brushes.Transparent);
    }

    private static void Mark(FrameworkElement text, Color marker)
    {
        if (text is TextBlock)
        {
            text.InvalidateProperty(UIElement.OpacityProperty);
            text.SetCurrentValue(TextBlock.BackgroundProperty, new SolidColorBrush(marker));
        }
        else
            text.SetCurrentValue(Control.ForegroundProperty, new SolidColorBrush(marker));
    }

    private static void Restore(FrameworkElement text)
    {
        if (text is TextBlock)
        {
            text.InvalidateProperty(UIElement.OpacityProperty);
            text.InvalidateProperty(TextBlock.BackgroundProperty);
        }
        else
            text.InvalidateProperty(Control.ForegroundProperty);
    }

    private static Color Marker(int text) => Color.FromRgb((byte)(255 - text / 256), 0, (byte)(text % 256));

    private static uint[] Pixels(FrameworkElement root, int width, int height)
    {
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(SmallScreen.Whole(root));
        var pixels = new uint[width * height];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    // The colour most of the text's box has without the text, where the box is on show; null when it isn't.
    private static Color? Behind(FrameworkElement text, Visual root, uint[] without, uint[] marked, int width, int height, Color? exact)
    {
        var box = text.TransformToAncestor(root).TransformBounds(new Rect(text.RenderSize));
        box.Offset(VisualTreeHelper.GetOffset(root));
        box.Intersect(new Rect(0, 0, width, height));
        if (box.IsEmpty)
            return null;
        var mine   = exact is { } m ? 0xFF000000 | (uint)(m.R << 16 | m.G << 8 | m.B) : (uint?)null;
        var counts = new Dictionary<uint, int>();
        for (var y = (int)box.Top; y < Math.Min(height, Math.Ceiling(box.Bottom)); y++)
            for (var x = (int)box.Left; x < Math.Min(width, Math.Ceiling(box.Right)); x++)
            {
                var at = y * width + x;
                if (marked[at] != without[at] && (mine is null || marked[at] == mine))
                    counts[without[at]] = counts.GetValueOrDefault(without[at]) + 1;
            }
        if (counts.Values.Sum() < 8)
            return null;
        // Premultiplied: the colour itself is what its alpha was taken out of.
        var pixel = counts.MaxBy(c => c.Value).Key;
        var alpha = pixel >> 24;
        byte Plain(int shift) => alpha == 0 ? (byte)0 : (byte)Math.Min(255, ((pixel >> shift) & 255) * 255 / alpha);
        return Color.FromArgb((byte)alpha, Plain(16), Plain(8), Plain(0));
    }
}
