using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace SqlVitals.Desktop.Tests;

/// <summary>The contrast check itself (<see cref="ContrastProbe"/>, #320): what it reads, what it leaves out, and that it leaves no trace.</summary>
public sealed class ContrastProbeTests
{
    private static readonly SolidColorBrush Faint = new(Color.FromRgb(0xFB, 0xBF, 0x24));   // the amber dot's colour: 1.67:1 on white

    private static TextBlock Text(string text, Brush? colour = null, double size = 12) => new() { Text = text, Foreground = colour ?? Brushes.Black, FontSize = size };

    private static List<ContrastProbe.Reading> Read(params UIElement[] children)
    {
        var panel = new StackPanel { Background = Brushes.White };
        foreach (var child in children)
            panel.Children.Add(child);
        var root = new Border { Child = panel };
        UiThread.Layout(root, 400, 300);
        return ContrastProbe.Read(root, "test");
    }

    [Fact]
    public void ItReadsAText_AgainstThePixelsBehindIt() => UiThread.Run(() =>
    {
        var read = Read(
            Text("faint", Faint),
            new Border { Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), Child = Text("on a wash") },
            new Border { Opacity = 0.5, Child = Text("dimmed") });

        Assert.Equal(["faint", "on a wash", "dimmed"], read.Select(r => r.Text));
        Assert.Equal(1.67, read[0].Ratio, 2);
        Assert.True(read[0].IsBelow);
        Assert.Equal(Colors.White, read[0].Behind);
        Assert.InRange(read[1].Behind.R, 0x7E, 0x80);   // half black over white, as drawn
        Assert.Equal(ContrastProbe.Ratio(Color.FromRgb(0x80, 0x80, 0x80), Colors.White), read[2].Ratio, tolerance: 0.1);
        Assert.True(read[2].IsBelow);
    });

    [Fact]
    public void ItReadsEachRunsColour_ATextBox_AndAsksLessOfIconsAndLargeText() => UiThread.Run(() =>
    {
        var runs = new TextBlock { Foreground = Brushes.Black, FontSize = 12 };
        runs.Inlines.Add(new Run("● ") { Foreground = Faint });   // a dot, with the words beside it
        runs.Inlines.Add(new Run("plain, "));
        runs.Inlines.Add(new Bold(new Run("faint") { Foreground = Faint }));
        var read = Read(runs, new TextBox { Text = "typed", Foreground = Faint, Background = Brushes.White }, Text("✓"), Text("86", size: 26), Text("i"));

        Assert.Equal([("plain,", 4.5), ("faint", 4.5), ("typed", 4.5), ("✓", 3.0), ("86", 3.0), ("i", 4.5)], read.Select(r => (r.Text, r.Minimum)));
        Assert.Equal(["faint", "typed"], read.Where(r => r.IsBelow).Select(r => r.Text));
    });

    [Fact]
    public void ItLeavesOutWhatIsNotOnShow() => UiThread.Run(() =>
    {
        var rows = new StackPanel();
        for (var i = 0; i < 40; i++)
            rows.Children.Add(Text($"row {i}", Faint));
        var covered = new Grid();
        covered.Children.Add(Text("covered", Faint));
        covered.Children.Add(new Border { Background = Brushes.White, Child = Text("over it") });
        var read = Read(
            covered,
            new ContentControl { IsEnabled = false, Content = Text("disabled", Faint) },
            new Border { Visibility = Visibility.Hidden, Child = Text("hidden", Faint) },
            new Border { Opacity = 0, Child = Text("clear", Faint) },
            new ScrollViewer { Height = 60, Content = rows });

        Assert.Equal("over it", read[0].Text);
        Assert.Equal("row 0", read[1].Text);
        Assert.InRange(read.Count, 4, 6);   // the rows in the 60 px, not the 40
    });

    [Fact]
    public void ItPutsBackWhatItChanged() => UiThread.Run(() =>
    {
        var source = new TextBlock { Tag = 0.9 };
        var local  = new TextBlock { Text = "local", Opacity = 0.8, Background = Brushes.Beige };
        var bound  = new TextBlock { Text = "bound" };
        bound.SetBinding(UIElement.OpacityProperty, new Binding(nameof(source.Tag)) { Source = source });
        var styled = new TextBlock { Text = "styled", Style = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.BackgroundProperty, Brushes.Azure) } } };
        var keyed  = new TextBox { Text = "keyed", Resources = { ["Ink"] = Brushes.Navy } };
        keyed.SetResourceReference(Control.ForegroundProperty, "Ink");

        Read(local, bound, styled, keyed);

        Assert.Equal((0.8, Brushes.Beige), (local.Opacity, local.Background));
        Assert.Equal(0.9, bound.Opacity);
        source.Tag = 0.7;
        Assert.Equal(0.7, bound.Opacity);
        Assert.Same(Brushes.Azure, styled.Background);
        Assert.Equal(DependencyProperty.UnsetValue, styled.ReadLocalValue(TextBlock.BackgroundProperty));
        Assert.Same(Brushes.Navy, keyed.Foreground);
        keyed.Resources["Ink"] = Brushes.Teal;   // as a switch of themes does
        Assert.Same(Brushes.Teal, keyed.Foreground);
    });

    [Fact]
    public void ItFails_OnAFaintText_AndWhenTooFewAreThere() => UiThread.Run(() =>
    {
        var root = new Border { Background = Brushes.White, Child = Text("faint", Faint) };
        UiThread.Layout(root, 200, 40);

        Assert.Contains("\"faint\"", ContrastProbe.Problem("test", ContrastProbe.Measure(root, "test"), atLeast: 1));
        ((TextBlock)root.Child).Foreground = Brushes.Black;
        Assert.Null(ContrastProbe.Problem("test", ContrastProbe.Measure(root, "test"), atLeast: 1));
        Assert.Contains("only 1 texts", ContrastProbe.Problem("test", ContrastProbe.Measure(root, "test"), atLeast: 3));
        // An exception that nothing needs any more has to go.
        // The one for all of the switcher's pictures as well as one picture's own (#320's review).
        Assert.Contains("the page under the switcher", ContrastProbe.Problem("quick-switcher/2-temp", ContrastProbe.Measure(root, "quick-switcher/2-temp"), atLeast: 1));
        Assert.Contains("Take them out", ContrastProbe.Problem("quick-switcher/3-unavailable", ContrastProbe.Measure(root, "quick-switcher/3-unavailable"), atLeast: 1));
    });

    [Fact]
    public void ItFails_WhenTooFewOfTheTextsOnShowCanBeMeasured() => UiThread.Run(() =>
    {
        // Five to read, and a list of forty, of which the 60 px show a few: none of the rest counts.
        var rows = new StackPanel();
        for (var i = 0; i < 40; i++)
            rows.Children.Add(Text($"row {i}"));
        var panel = new StackPanel { Background = Brushes.White };
        for (var i = 0; i < 5; i++)
            panel.Children.Add(Text($"text {i}"));
        panel.Children.Add(new ScrollViewer { Height = 60, Content = rows });
        var root = new Grid();
        root.Children.Add(panel);
        UiThread.Layout(root, 400, 300);
        var all = ContrastProbe.Measure(root, "test");
        Assert.InRange(all.OnShow, 8, 11);
        Assert.Equal(all.OnShow, all.Readings.Count);
        Assert.Null(ContrastProbe.Problem("test", all, atLeast: 3));

        // Something over all but the first four, as a panel that no longer goes away would be.
        root.Children.Add(new Border { Background = Brushes.White, Margin = new Thickness(0, ((FrameworkElement)panel.Children[4]).TranslatePoint(new Point(), root).Y, 0, 0) });
        UiThread.Layout(root, 400, 300);
        var some = ContrastProbe.Measure(root, "test");
        Assert.Equal(4, some.Readings.Count);
        Assert.Contains($"only 4 of the {all.OnShow} texts", ContrastProbe.Problem("test", some, atLeast: 3));
    });
}
