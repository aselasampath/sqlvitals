using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Pages;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The fourth wave of #180 (#188), the chart pages Waits, Perfmon and SP Trace, bound to their view
/// models and rendered whole in both themes (to %TEMP%\SqlVitalsTests\page-template-rollout\
/// &lt;page&gt;-&lt;theme&gt;.png). Each fails on any binding error, and checks the view code each page
/// kept: the charts drawn from the view model, the controls bound to it, the trace button and the
/// mode badge in their colours, the drawer. What their view models decide is tested without a
/// page, in their own tests.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class Wave4PagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));

    private ConnectionSettingsService Settings() => new(_dir);

    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    // Renders the page, its view model loading it, and fails on any binding error. The test puts
    // the theme on before it builds the page: its StaticResource brushes are looked up then.
    private static void Rendered(string theme, Page page, Func<Task> load, string name, Action whileShown)
    {
        using var errors = BindingErrors.Watch();
        TemplateRolloutTests.Hosted(page, load, $"{name}-{theme}.png", whileShown);
        errors.AssertNone();
    }

    private static Color Colour(FrameworkElement page, string key) => ((SolidColorBrush)page.FindResource(key)).Color;

    // ── Waits ────────────────────────────────────────────────────────────

    private static TopWaitType Top(int rank, string type, string category, long ms, double pct) =>
        new(rank, type, category, ms / 7, ms, ms / 50, ms / 9, ms - ms / 9, 11, ms / 1000.0, 7, pct, pct, DateTime.Now, "#000", "");

    private static WaitStatCumulative Totals(string type, long ms) =>
        new(type, "I/O", 0, 10, ms, 0, 0, ms, 1, 1, 1, ms / 1000.0, DateTime.Now, DateTime.Now.AddDays(-3), "#000", "");

    private static FakeRepository WaitsRepo()
    {
        var n = 0;
        return new FakeRepository
        {
            GetTopWaitTypesAsync    = () => Task.FromResult<IEnumerable<TopWaitType>>(
                [Top(1, "PAGEIOLATCH_SH", "I/O", 4_120_000, 38.2), Top(2, "WRITELOG", "I/O", 1_510_000, 14.0), Top(3, "CXPACKET", "CPU", 1_010_000, 9.4)]),
            GetCumulativeWaitsAsync = () =>
            {
                var i = n++;
                return Task.FromResult<IEnumerable<WaitStatCumulative>>([Totals("WRITELOG", 800_000 + i * 9_000), Totals("CXPACKET", 300_000 + i * i * 4_000)]);
            },
        };
    }

    [Theory, MemberData(nameof(Themes))]
    public void Waits_Renders_TheTrendAndTheTopWaits_FromItsViewModel(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = Wave4Pages.Waits(WaitsRepo(), null, Settings());
        ((IPageContext)page).TakeBarTools();

        Rendered(theme, page, async () =>
        {
            await page.ViewModel.OnNavigatedToAsync();
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(60);
                await page.ViewModel.RefreshAsync();
            }
        }, "waits-vm", () =>
        {
            TemplateRolloutTests.AssertLaidOut(page.Shell, page.TrendChart, minDetail: 180);
            Assert.Equal(3, page.WaitsGrid.Items.Count);
            Assert.Equal("Top wait types since the server started", page.TxtTopHeader.Text);
            Assert.Single(page.TopChart.Series);
            Assert.Equal(2, page.TrendChart.Series.Count());
            Assert.True(page.TrendChart.IsVisible);
            Assert.Equal(Visibility.Collapsed, page.TxtNoData.Visibility);
            Assert.Equal(2, page.WaitTypeList.Items.Count);
            Assert.Equal("2 / 2 selected", page.TxtSelCount.Text);
            Assert.Equal("Wait Time (ms/sec)", page.CmbMetric.SelectedItem);
            Assert.Equal("10s", page.CmbInterval.SelectedItem);
            Assert.Equal("--", page.TxtCountdown.Text);
            Assert.StartsWith("Updated ", page.TxtStatus.Text);

            // The list's buttons and boxes reach the view model, and the chart follows.
            TemplateRolloutTests.Click(page.BtnClearAll);
            Assert.Empty(page.TrendChart.Series);
            Assert.Equal(Visibility.Hidden, page.TrendChart.Visibility);   // else its own lines cross the hint
            Assert.Equal(Visibility.Visible, page.TxtNoData.Visibility);
            Assert.Equal("0 / 2 selected", page.TxtSelCount.Text);
            TemplateRolloutTests.Click(page.BtnTopWaits);
            Assert.Equal(2, page.TrendChart.Series.Count());
            Assert.True(page.TrendChart.IsVisible);
            page.TxtSearch.Text = "write";
            Assert.Single(page.WaitTypeList.Items);

            // Resume and Pause in the top bar reach the view model (its countdown is in its own tests).
            ((IPageContext)page).SetPaused(false);
            Assert.False(page.ViewModel.IsPaused);
            ((IPageContext)page).SetPaused(true);
            Assert.True(page.ViewModel.IsPaused);
        });
    });

    // ── Perfmon ──────────────────────────────────────────────────────────

    private static PerfmonCounter Counter(string name, long value, bool rate = false) =>
        new("SQLServer:SQL Statistics", name, "", value, rate ? LiveMetricsRepository.PerfmonRateCounterType : 65792, DateTime.Now);

    private static FakeRepository PerfmonRepo()
    {
        var n = 0;
        return new FakeRepository
        {
            GetPerfmonCountersAsync = () =>
            {
                var i = n++;
                return Task.FromResult<IEnumerable<PerfmonCounter>>(
                [
                    Counter("Batch Requests/sec", 1_200_000 + i * 900, rate: true),
                    Counter("SQL Compilations/sec", 40_000 + i * 60, rate: true),
                    Counter("Memory Grants Pending", 3),
                ]);
            },
        };
    }

    [Theory, MemberData(nameof(Themes))]
    public void Perfmon_Renders_TheCountersTicked_FromItsViewModel(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var page = Wave4Pages.Perfmon(PerfmonRepo(), null, Settings());
        ((IPageContext)page).TakeBarTools();

        Rendered(theme, page, async () =>
        {
            await page.ViewModel.OnNavigatedToAsync();
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(60);
                await page.ViewModel.RefreshAsync();
            }
        }, "perfmon-vm", () =>
        {
            TemplateRolloutTests.AssertLaidOut(page.Shell, page.PerfmonChart);
            Assert.Equal("General Throughput", page.CmbGroup.SelectedItem);
            Assert.Equal(3, page.CounterList.Items.Count);
            Assert.Equal(2, page.PerfmonChart.Series.Count());
            Assert.True(page.PerfmonChart.IsVisible);
            Assert.Equal(Visibility.Collapsed, page.TxtNoData.Visibility);
            Assert.Equal("10s", page.CmbInterval.SelectedItem);
            Assert.StartsWith("Last refresh: ", page.TxtStatus.Text);

            page.CmbGroup.SelectedItem = "Memory Pressure";
            Assert.Single(page.PerfmonChart.Series);
            Assert.Equal("Memory Grants Pending is 3: queries wait for a memory grant", page.Shell.Verdict!.Headline);

            page.TxtSearch.Text = "batch";
            Assert.Single(page.CounterList.Items);
            page.TxtSearch.Text = "";
            TemplateRolloutTests.Click(UiThread.Find<Button>(page).Single(b => b.Content as string == "Select All"));
            Assert.Equal(3, page.PerfmonChart.Series.Count());
            TemplateRolloutTests.Click(UiThread.Find<Button>(page).Single(b => b.Content as string == "Clear All"));
            Assert.Empty(page.PerfmonChart.Series);
            Assert.Equal(Visibility.Hidden, page.PerfmonChart.Visibility);   // else its own lines cross the hint
            Assert.Equal(Visibility.Visible, page.TxtNoData.Visibility);
        });
    });

    // ── SP Trace ─────────────────────────────────────────────────────────

    private static SpTraceEvent Call(int secondsAgo, string proc, long ms, int spid, string app) =>
        new(DateTime.Now.AddSeconds(-secondsAgo), "rpc_completed", proc, "P", "SalesDb", ms, ms / 3, ms * 41, 0, ms / 100, 12, spid, "svc_orders",
            app, "APP-WEB03", $"EXEC {proc} @CustomerId = 1042", Guid.NewGuid().ToString());

    // One request: the client calls dbo.usp_PlaceOrder, which calls usp_PriceBasket (#238).
    private static SpTraceEvent Nested(string ev, string proc, double startMs, double durationMs, int seq) =>
        new(DateTime.Today.AddHours(10).AddMilliseconds(Math.Floor(startMs + durationMs)), ev, proc, ev == "module_end" ? "P" : null,
            "SalesDb", (long)durationMs, 1, 10, 0, 0, 1, 61, "svc_orders", "OrderService", "APP-WEB03", "EXEC x",
            $"5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F-{seq}")
        {
            DurationUs = (long)(durationMs * 1000),
        };

    [Fact]
    public void SpTrace_TheDrawer_SaysTheCaller_OnceItsEventIsRead() => UiThread.Run(() =>
    {
        var running = new TraceSessionStatus(true, "SqlVitals_SpTrace", 3, 0);
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>(
        [
            [Nested("module_end", "usp_PriceBasket", 3, 15, 1)],
            [Nested("module_end", "usp_PlaceOrder", 0.1, 20, 2), Nested("rpc_completed", "dbo.usp_PlaceOrder", 0, 20.3, 3)],
        ]);
        var page = Wave4Pages.SpTrace(new FakeRepository
        {
            StartTraceAsync         = _ => Task.FromResult(running),
            StopTraceAsync          = () => Task.FromResult(TraceSessionStatus.Stopped("SqlVitals_SpTrace")),
            GetTraceStatusAsync     = () => Task.FromResult(running),
            PollTraceEventsAsync    = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []),
            CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted),
            GetObjectQueryPlanAsync = _ => Task.FromResult<string?>("<ShowPlanXML/>"),
        }, Settings());
        var source = (IDetailsSource)page;

        UiThread.Wait(page.ViewModel.ToggleTraceCommand.ExecuteAsync(null));   // Start
        page.ViewModel.PrepareForShutdown();   // no timed poll during the test
        UiThread.Wait(page.ViewModel.RefreshAsync());
        page.CallsGrid.SelectedItem = page.CallsGrid.Items[0];
        var view = Assert.IsType<RowDetailsView>(source.Details.Body);
        Assert.Contains("Called by: — (not known)", view.RowTexts);   // usp_PlaceOrder hasn't ended yet
        var drawn = 0;
        source.DetailsChanged += _ => drawn++;

        UiThread.Wait(page.ViewModel.RefreshAsync());

        Assert.Equal("usp_PriceBasket", ((SpTraceCall)page.CallsGrid.SelectedItem).Event.ObjectName);
        Assert.Contains("Called by: dbo.usp_PlaceOrder", view.RowTexts);
        Assert.Contains("Level: 2: its time is in its caller's too", view.RowTexts);
        Assert.Equal(0, drawn);   // the rows only: the statement and the plan stay as they were

        // The client's call is one row (#308), which Top-level only keeps.
        Assert.Equal(2, page.CallsGrid.Items.Count);
        page.ChkTopLevelOnly.IsChecked = true;
        var top = Assert.Single(page.CallsGrid.Items.Cast<SpTraceCall>());
        Assert.Equal(("rpc_completed", 1), (top.Event.EventName, top.Level));
        page.ViewModel.OnNavigatedFrom();
    });

    [Fact]
    public void SpTrace_TheDrawersStatement_IsTheClients_OnceItsEventIsRead() => UiThread.Run(() =>
    {
        var running = new TraceSessionStatus(true, "SqlVitals_SpTrace", 3, 0);
        const string sent = "exec sp_executesql N'EXEC dbo.usp_PlaceOrder @p0',N'@p0 int',@p0=77";
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>(
        [
            [Nested("module_end", "usp_PlaceOrder", 0.1, 20, 2) with { Statement = "EXEC dbo.usp_PlaceOrder @p0" }],
            [Nested("rpc_completed", "sp_executesql", 0, 20.3, 3) with { Statement = sent }],
        ]);
        var page = Wave4Pages.SpTrace(new FakeRepository
        {
            StartTraceAsync         = _ => Task.FromResult(running),
            StopTraceAsync          = () => Task.FromResult(TraceSessionStatus.Stopped("SqlVitals_SpTrace")),
            GetTraceStatusAsync     = () => Task.FromResult(running),
            PollTraceEventsAsync    = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []),
            CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted),
        }, Settings());
        UiThread.Wait(page.ViewModel.ToggleTraceCommand.ExecuteAsync(null));   // Start
        page.ViewModel.PrepareForShutdown();   // no timed poll during the test
        UiThread.Wait(page.ViewModel.RefreshAsync());
        page.CallsGrid.SelectedItem = page.CallsGrid.Items[0];
        var view = Assert.IsType<RowDetailsView>(((IDetailsSource)page).Details.Body);
        Assert.DoesNotContain("77", view.Text, StringComparison.Ordinal);

        UiThread.Wait(page.ViewModel.RefreshAsync());

        Assert.Single(page.CallsGrid.Items);
        Assert.Contains("@p0=77", view.Text, StringComparison.Ordinal);
        page.ViewModel.OnNavigatedFrom();
    });

    [Theory, MemberData(nameof(Themes))]
    public void SpTrace_Renders_TheButtonInItsColours_AndTheDrawerFollowsTheCall(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        var running = new TraceSessionStatus(true, "SqlVitals_SpTrace", 4, 0);
        var stops   = 0;
        var page = Wave4Pages.SpTrace(new FakeRepository
        {
            StartTraceAsync         = _ => Task.FromResult(running),
            StopTraceAsync          = () => { stops++; return Task.FromResult(TraceSessionStatus.Stopped("SqlVitals_SpTrace")); },
            GetTraceStatusAsync     = () => Task.FromResult(running),
            PollTraceEventsAsync    = () => Task.FromResult<IReadOnlyList<SpTraceEvent>>(
            [
                Call(9, "dbo.usp_GetOrderHistory", 1_840, 61, "OrderService"),
                Call(6, "dbo.usp_PriceBasket", 42, 64, "OrderService"),
                Call(3, "dbo.usp_BillOrder", 310, 72, "BillingService"),
                Call(1, "dbo.usp_ShipOrder", 96, 77, "OrderService"),
            ]),
            CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted),
            GetObjectQueryPlanAsync = _ => Task.FromResult<string?>("<ShowPlanXML/>"),
        }, Settings());
        var source = (IDetailsSource)page;

        Rendered(theme, page, async () =>
        {
            await page.ViewModel.OnNavigatedToAsync();
            Assert.Equal("● Start", page.BtnTrace.Content);
            Assert.Equal(Colour(page, "SuccessText"), ((SolidColorBrush)page.BtnTrace.Foreground).Color);
            TemplateRolloutTests.Click(page.BtnTrace);   // Start
            page.ViewModel.PrepareForShutdown();   // no timed poll during the test: one read, below
            await page.ViewModel.RefreshAsync();
        }, "sp-trace-vm", () =>
        {
            TemplateRolloutTests.AssertLaidOut(page.Shell, page.CallsGrid, minDetail: 300);
            Assert.Equal(("■ Stop", true), (page.BtnTrace.Content, page.BtnTrace.IsChecked));
            Assert.Equal(Colour(page, "WarningText"), ((SolidColorBrush)page.BtnTrace.Foreground).Color);
            Assert.Equal(4, page.CallsGrid.Items.Count);
            Assert.Equal("dbo.usp_ShipOrder", ((SpTraceCall)page.CallsGrid.Items[0]).Event.ObjectName);   // newest first
            Assert.Equal(Visibility.Collapsed, page.TxtNoCalls.Visibility);
            Assert.Equal("2s", page.CmbInterval.SelectedItem);

            // A value ticked in a filter box narrows the grid; Clear filters puts it back (#237).
            Assert.Equal(true, page.ChkHideSqlVitals.IsChecked);
            page.FilterApp.IsOpen = true;
            ((FrameworkElement)page.FilterApp.DropList.Child).UpdateLayout();
            var billing = (CheckBox)VisualTreeHelper.GetChild(page.FilterApp.ChoiceList.ItemContainerGenerator.ContainerFromIndex(0), 0);
            TemplateRolloutTests.Click(billing);   // BillingService
            Assert.Single(page.CallsGrid.Items);
            Assert.Equal("Showing 1 of 4", page.TxtFilterCount.Text);
            Assert.Equal("BillingService", page.FilterApp.BtnOpen.ToolTip);
            page.FilterApp.IsOpen = false;
            TemplateRolloutTests.Click(page.BtnClearFilters);
            Assert.Equal(4, page.CallsGrid.Items.Count);
            Assert.Equal(false, billing.IsChecked);
            Assert.Equal("(All)", page.FilterApp.BtnOpen.ToolTip);

            // A call selected goes to the drawer; the verdict's Show the slowest opens it there.
            page.CallsGrid.SelectedItem = page.CallsGrid.Items[1];
            Assert.Equal("dbo.usp_BillOrder", source.Details.Title);
            TemplateRolloutTests.Press(page.Shell.VerdictView, 1);   // Show the slowest
            Assert.Equal("dbo.usp_GetOrderHistory", ((SpTraceCall)page.CallsGrid.SelectedItem).Event.ObjectName);
            Assert.Equal("dbo.usp_GetOrderHistory", source.Details.Title);
            var view = Assert.IsType<RowDetailsView>(source.Details.Body);
            Assert.Equal(["Cached plan of the procedure"], view.PlanHeadings);

            // A poll that keeps the call selected leaves the drawer as it is (its plan, its scroll).
            var drawn = 0;
            source.DetailsChanged += _ => drawn++;
            UiThread.Wait(page.ViewModel.RefreshAsync());
            Assert.Equal(8, page.CallsGrid.Items.Count);
            Assert.Equal("dbo.usp_GetOrderHistory", ((SpTraceCall)page.CallsGrid.SelectedItem).Event.ObjectName);
            Assert.Equal(0, drawn);

            // Stop, then Clear: the button goes back, the drawer says to select a call.
            TemplateRolloutTests.Click(page.BtnTrace);
            Assert.Equal(1, stops);
            Assert.Equal(("● Start", false), (page.BtnTrace.Content, page.BtnTrace.IsChecked));
            Assert.Equal(Colour(page, "SuccessText"), ((SolidColorBrush)page.BtnTrace.Foreground).Color);
            TemplateRolloutTests.Click(page.BtnClear);
            Assert.Equal(Visibility.Visible, page.TxtNoCalls.Visibility);
            Assert.Equal("No calls captured yet.", page.TxtNoCalls.Text);
            Assert.Equal("Call details", source.Details.Title);
        });
    });

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    // A GroupName spans every page not in a window: another page's choice changed this one's (#308).
    [Fact]
    public void SpTrace_TheDatabaseChosen_IsEachPagesOwn() => UiThread.Run(() =>
    {
        var one = Wave4Pages.SpTrace(new FakeRepository(), Settings());
        var two = Wave4Pages.SpTrace(new FakeRepository(), Settings());
        UiThread.Layout(one, 1400, 860);
        Assert.Equal((true, false, true), (one.RadThisDatabase.IsChecked, one.RadAllDatabases.IsChecked, one.ViewModel.CaptureThisDatabase));

        two.RadAllDatabases.IsChecked = true;
        UiThread.Layout(one, 1400, 860);
        Assert.Equal((false, true), (two.RadThisDatabase.IsChecked, two.ViewModel.CaptureAllDatabases));
        Assert.True(one.ViewModel.CaptureThisDatabase);
    });

    // ── Reading the list while calls arrive (#308) ───────────────────────

    [Fact]
    public void SpTrace_TheRowsInView_StayWhereTheyAre_AsCallsArrive() => UiThread.Run(() =>
    {
        var running = new TraceSessionStatus(true, "SqlVitals_SpTrace", 4, 0);
        var next = 0;
        var request = Guid.NewGuid().ToString();
        var ran = Call(0, "dbo.usp_Ran", 0, 61, "OrderService") with { EventName = SpTraceEvent.Module, ActivityId = $"{request}-1" };
        IReadOnlyList<SpTraceEvent>? more = null;
        IReadOnlyList<SpTraceEvent> More(int count) => [.. Enumerable.Range(0, count).Select(_ => Call(0, $"dbo.usp_{next}", next, 61, "OrderService") with { EventTime = DateTime.Now.AddSeconds(next++) })];
        var page = Wave4Pages.SpTrace(new FakeRepository
        {
            StartTraceAsync      = _ => Task.FromResult(running),
            StopTraceAsync       = () => Task.FromResult(TraceSessionStatus.Stopped("SqlVitals_SpTrace")),
            GetTraceStatusAsync  = () => Task.FromResult(running),
            PollTraceEventsAsync = () => Task.FromResult(more ?? More(next == 0 ? 300 : 20)),
            CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted),
        }, Settings());

        TemplateRolloutTests.Hosted(page, async () =>
        {
            await page.ViewModel.OnNavigatedToAsync();
            TemplateRolloutTests.Click(page.BtnTrace);
            page.ViewModel.PrepareForShutdown();   // no timed poll during the test
            await page.ViewModel.RefreshAsync();
        }, null, () =>
        {
            var grid = page.CallsGrid;
            var scroller = Scroller(grid);
            void Poll() { UiThread.Wait(page.ViewModel.RefreshAsync()); page.UpdateLayout(); }
            string? Top() => ((SpTraceCall)grid.Items[(int)scroller.VerticalOffset]).Event.ObjectName;

            // Nothing selected: the newest stays in view.
            Assert.Equal("dbo.usp_299", Top());
            Poll();
            Assert.Equal("dbo.usp_319", Top());

            // A call selected: it and its neighbours stay.
            scroller.ScrollToVerticalOffset(100);
            page.UpdateLayout();
            grid.SelectedItem = grid.Items[102];
            var top = Top();
            Poll();
            Assert.Equal((top, 120d), (Top(), scroller.VerticalOffset));

            // Not selected, sorted by duration: the list isn't scrolled to the newest.
            grid.SelectedItem = null;
            grid.Items.SortDescriptions.Add(new("Event.DurationMs", System.ComponentModel.ListSortDirection.Ascending));
            page.UpdateLayout();
            top = Top();
            Poll();
            Assert.Equal(top, Top());

            // A row that changes in place takes its place in the sort: the call's client event has more.
            next = 1000;
            more = [ran with { DurationMs = 0 }];
            Poll();
            Assert.Equal(0, ((SpTraceCall)grid.Items[0]).Event.DurationMs);
            more = [ran with { EventName = SpTraceEvent.Rpc, ActivityId = $"{request}-2", DurationMs = 5000, DurationUs = 5_000_000 }];
            Poll();
            Assert.Equal((5000L, 2), (((SpTraceCall)grid.Items[^1]).Event.DurationMs, ((SpTraceCall)grid.Items[^1]).Sources.Count));
        });
        page.ViewModel.OnNavigatedFrom();

        static ScrollViewer Scroller(DependencyObject parent) =>
            Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(parent)).Select(i => VisualTreeHelper.GetChild(parent, i))
                .Select(c => c as ScrollViewer ?? Scroller(c)).FirstOrDefault(s => s is not null)!;
    });

    // The Filter rows… box looks in the text the grid shows, column for column.
    [Fact]
    public void SpTrace_ARowsText_IsTheGridsColumns() => UiThread.Run(() =>
    {
        var page = Wave4Pages.SpTrace(new FakeRepository(), Settings());
        var call = new SpTraceCall(new(Call(9, "dbo.usp_GetOrderHistory", 1_840, 61, "OrderService"), new("dbo.usp_Outer", 2), [], []));
        var culture = page.CallsGrid.Language.GetSpecificCulture();   // the cells', not the PC's

        var cells = page.CallsGrid.Columns.Select(c => SqlVitals.Engine.Filtering.RowFilter.CellText(
            c.OnCopyingCellClipboardContent(call), ((System.Windows.Data.Binding)((DataGridBoundColumn)c).Binding).StringFormat, culture));

        Assert.Equal(SqlVitals.Engine.Filtering.RowFilter.RowText(cells), call.RowText);
        page.FilterRows.Text = "history";
        Assert.Equal("history", page.ViewModel.FilterText);
        page.ViewModel.ClearFiltersCommand.Execute(null);
        Assert.Equal("", page.FilterRows.Text);

        // Typed, and cleared before the box passed it on.
        page.FilterRows.TxtFilter.Text = "orders";
        Assert.Equal("", page.ViewModel.FilterText);
        page.ViewModel.ClearFiltersCommand.Execute(null);
        Assert.Equal(("", ""), (page.FilterRows.Text, page.ViewModel.FilterText));
    });
}
