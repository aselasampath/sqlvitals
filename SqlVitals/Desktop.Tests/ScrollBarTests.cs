using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using SqlVitals.Desktop.Controls;
using SqlVitals.Engine.ExecutionPlans;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The scrollbars in both themes (#320): the style's one Width squashed every horizontal bar to 6 px,
/// with no thumb left to drag, so a wide grid's last columns couldn't be reached with the mouse.
/// To look at: %TEMP%\SqlVitalsTests\page-template-rollout\scrollbars-*.png.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class ScrollBarTests
{
    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    // As thick as Windows' own, so its arrows show.
    private static double Thickness(Orientation orientation) =>
        orientation == Orientation.Vertical ? SystemParameters.VerticalScrollBarWidth : SystemParameters.HorizontalScrollBarHeight;

    private static DataGrid Grid(int columns, int rows)
    {
        var grid = new DataGrid { ItemsSource = Enumerable.Range(1, rows).ToList() };
        for (var i = 1; i <= columns; i++)
            grid.Columns.Add(new DataGridTextColumn { Header = $"Column {i}", Width = 120, Binding = new Binding { StringFormat = $"Row {{0}}, {i}" } });
        return grid;
    }

    private static void Shown(FrameworkElement content, string png, Action test)
    {
        // A page's margin: the window's own border covers the last few pixels, where the bars would be.
        var page = new Page { Content = new Border { Padding = new Thickness(20), Child = content } };
        page.SetResourceReference(Page.BackgroundProperty, "BgDeep");
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, png, test, width: 800, height: 500);
    }

    private static ScrollBar BarOf(ScrollViewer scroller, Orientation orientation) =>
        UiThread.Find<ScrollBar>(scroller).Single(b => b.Orientation == orientation && ReferenceEquals(b.TemplatedParent, scroller));

    // The thumb, where the mouse finds it: at its middle, nothing else on top.
    private static Thumb ThumbUnderTheMouse(ScrollBar bar)
    {
        var thumb = bar.Track.Thumb;
        Assert.True(thumb.ActualWidth > 0 && thumb.ActualHeight > 0,
            $"The {bar.Orientation} bar of {bar.ActualWidth:N0} × {bar.ActualHeight:N0} has a thumb of {thumb.ActualWidth:N0} × {thumb.ActualHeight:N0}.");
        // Not InputHitTest: Windows' template enables the track only while the mouse is over the bar.
        var hit = VisualTreeHelper.HitTest(bar, thumb.TranslatePoint(new Point(thumb.ActualWidth / 2, thumb.ActualHeight / 2), bar))?.VisualHit;
        while (hit is not null and not Thumb)
            hit = VisualTreeHelper.GetParent(hit);
        Assert.Same(thumb, hit);
        return thumb;
    }

    private static void Drag(ScrollBar bar, double across, double down)
    {
        var thumb = ThumbUnderTheMouse(bar);
        thumb.RaiseEvent(new DragStartedEventArgs(0, 0));
        thumb.RaiseEvent(new DragDeltaEventArgs(across, down));
        thumb.RaiseEvent(new DragCompletedEventArgs(across, down, canceled: false));
        UiThread.Wait(Task.Delay(50));
        bar.UpdateLayout();
    }

    [Theory, MemberData(nameof(Themes))]
    public void AWideGrid_ReachesItsLastColumn_ByDraggingTheBar(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var grid = Grid(columns: 20, rows: 40);
        Shown(grid, $"scrollbars-grid-{theme}.png", () =>
        {
            var scroller = UiThread.Find<ScrollViewer>(grid).First();
            var bar = BarOf(scroller, Orientation.Horizontal);
            Assert.Equal(scroller.ViewportWidth, bar.ActualWidth, 1.0);
            Assert.Equal(Thickness(bar.Orientation), bar.ActualHeight, 0.5);

            // About a third of the columns fit, so the thumb is about a third of the bar.
            Assert.True(bar.Track.Thumb.ActualWidth > 100, $"The thumb is {bar.Track.Thumb.ActualWidth:N0} wide.");

            Drag(bar, across: 60, down: 0);
            Assert.InRange(scroller.HorizontalOffset, 1, scroller.ScrollableWidth - 1);

            Drag(bar, across: bar.ActualWidth, down: 0);
            Assert.Equal(scroller.ScrollableWidth, scroller.HorizontalOffset, 1.0);
            var last  = UiThread.Find<DataGridColumnHeader>(grid).Single(h => Equals(h.Content, "Column 20"));
            var right = last.TranslatePoint(new Point(last.ActualWidth, 0), scroller).X;
            Assert.True(right <= scroller.ViewportWidth + 1, $"The last column ends at {right:N0}, past the {scroller.ViewportWidth:N0} shown.");
        });
    });

    [Theory, MemberData(nameof(Themes))]
    public void ALongGrid_ReachesItsLastRow_ByDraggingTheBar(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var grid = Grid(columns: 3, rows: 5_000);
        Shown(grid, $"scrollbars-long-grid-{theme}.png", () =>
        {
            var scroller = UiThread.Find<ScrollViewer>(grid).First();
            var bar = BarOf(scroller, Orientation.Vertical);
            Assert.Equal(Thickness(bar.Orientation), bar.ActualWidth, 0.5);

            // In proportion it would be 1 or 2 px high: Windows keeps it at 8, enough to grab.
            Assert.True(bar.Track.Thumb.ActualHeight >= 8, $"The thumb is {bar.Track.Thumb.ActualHeight:N1} high.");

            Drag(bar, across: 0, down: 100);
            Assert.InRange(scroller.VerticalOffset, 1, scroller.ScrollableHeight - 1);

            Drag(bar, across: 0, down: bar.ActualHeight);
            Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset);
            Assert.Contains(UiThread.Find<DataGridRow>(grid), r => r.IsVisible && Equals(r.Item, 5_000));
        });
    });

    // Joins, each inside the one before it: 12 operators across.
    private static string WidePlan()
    {
        const string join = """<RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="10" EstimatedTotalSubtreeCost="2"><NestedLoops>""";
        const string seek = """<RelOp NodeId="1" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="0.5"><IndexScan /></RelOp>""";
        return $"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements>
              <StmtSimple StatementText="SELECT * FROM dbo.Orders" StatementType="SELECT" StatementSubTreeCost="2">
                <QueryPlan>{string.Concat(Enumerable.Repeat(join, 11))}{seek}{string.Concat(Enumerable.Repeat("</NestedLoops></RelOp>", 11))}</QueryPlan>
              </StmtSimple>
            </Statements></Batch></BatchSequence></ShowPlanXML>
            """;
    }

    [Theory, MemberData(nameof(Themes))]
    public void AWidePlan_IsDraggedAcross_WithTheThemesBar(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var view = new ExecutionPlanView();
        view.Show(ShowplanParser.Parse(WidePlan()), "none");
        Shown(view, $"scrollbars-plan-{theme}.png", () =>
        {
            var scroller = view.DiagramScroll;
            var bar = BarOf(scroller, Orientation.Horizontal);
            Assert.Equal(scroller.ViewportWidth, bar.ActualWidth, 1.0);
            Assert.Equal(Thickness(bar.Orientation), bar.ActualHeight, 0.5);

            Drag(bar, across: bar.ActualWidth, down: 0);
            Assert.True(scroller.ScrollableWidth > 0);
            Assert.Equal(scroller.ScrollableWidth, scroller.HorizontalOffset, 1.0);
        });
    });
}
