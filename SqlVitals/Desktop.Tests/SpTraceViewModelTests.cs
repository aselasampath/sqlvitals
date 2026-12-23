using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// SP Trace's view model on its own (#188): no page, no STA thread, a fake repository. Opening it
/// never starts a trace; Start and Stop keep their safety (a failed start drops what it left, a
/// failed stop says the session may be left, leaving the page drops it); the timer polls only while
/// a trace runs; the filters (#237: several values a box, SqlVitals's own calls hidden), the call
/// selected across a poll, what called each call (#238), and what it couldn't read.
/// </summary>
public sealed class SpTraceViewModelTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly FakeUiDispatcher _ui = new();
    private readonly FakeDialogService _dialogs = new();

    private static readonly DateTime Now = DateTime.Now;

    private static readonly TraceSessionStatus Running = new(true, "SqlVitals_SpTrace", 5, 0);

    private static SpTraceEvent Call(int secondsAgo, string proc, long ms, int spid, string app, string database = "SalesDb") =>
        new(Now.AddSeconds(-secondsAgo), "rpc_completed", proc, "P", database, ms, ms / 3, ms * 41, 0, ms / 100, 12, spid, "svc_orders", app,
            "APP-WEB03", $"EXEC {proc} @CustomerId = 1042", Guid.NewGuid().ToString());

    private static readonly SpTraceEvent[] Calls =
    [
        Call(9, "dbo.usp_GetOrderHistory", 1_840, 61, "OrderService"),
        Call(7, "dbo.usp_PriceBasket", 42, 64, "OrderService"),
        Call(4, "dbo.usp_BillOrder", 310, 72, "BillingService", "BillingDb"),
        Call(2, "sys.sp_reset_connection", 0, 64, "OrderService"),
        Call(1, "dbo.usp_ShipOrder", 96, 77, "OrderService"),
    ];

    // SQL Server 2022, a login missing one of the narrow permissions.
    private static readonly TracePermissionReport CantDrop = TracePermissions.Evaluate(
        new(2, "app", "app", "SalesDb", true, AlterAny: false, CreateAny: true, EnableAny: true, DisableAny: true, DropAny: false, ViewState: false, ViewPerformanceState: true));

    // A server whose trace starts as Extended Events, and polls the calls given, once each.
    private static FakeRepository Repo(List<string>? calls = null, TraceSessionStatus? started = null)
    {
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([Calls]);
        return new FakeRepository
        {
            StartTraceAsync         = options => { calls?.Add($"start {options.MinDurationMs} ms"); return Task.FromResult(started ?? Running); },
            StopTraceAsync          = () => { calls?.Add("stop"); return Task.FromResult(TraceSessionStatus.Stopped("SqlVitals_SpTrace")); },
            GetTraceStatusAsync     = () => Task.FromResult(started ?? Running),
            PollTraceEventsAsync    = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []),
            CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted),
            GetObjectQueryPlanAsync = name => Task.FromResult<string?>($"<plan of {name}/>"),
        };
    }

    private (SpTraceViewModel Model, FakeShellStatus Shell) Connected(FakeRepository repo)
    {
        var model = new SpTraceViewModel(repo, repo, _dialogs);
        var shell = new FakeShellStatus();
        model.Connect("SpTrace", shell, new RefreshScheduler(_time, _ui));
        return (model, shell);
    }

    private void Tick(int seconds)
    {
        _time.Advance(TimeSpan.FromSeconds(seconds));
        _ui.RunPosted();
    }

    private static void Tick(MultiFilterChoices box, params string[] values) => MultiFilterChoicesTests.Tick(box, values);

    [Fact]
    public async Task Opened_ReadsThePermissions_AndStartsNothing()
    {
        var calls = new List<string>();
        var (model, shell) = Connected(Repo(calls));

        await model.OnNavigatedToAsync();

        Assert.Empty(calls);
        Assert.True(model.ToggleTraceCommand.CanExecute(null));
        Assert.Equal("Not capturing", model.Verdict!.Headline);
        Assert.Equal("● Start", model.TraceButtonText);
        Assert.Equal("No calls captured yet.", model.NoCalls);
        Assert.False(model.IsPolling);
        Assert.Equal("Read Load", shell.Reports[^1]);
        Tick(30);
        Assert.Empty(calls);   // nothing timed while stopped
    }

    [Fact]
    public async Task Start_CapturesWithTheMinDuration_ThenTheTimerPollsTheCalls_NewestFirst()
    {
        var calls = new List<string>();
        var (model, shell) = Connected(Repo(calls));
        await model.OnNavigatedToAsync();
        model.MinDurationText = "25";

        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.Equal(["start 25 ms"], calls);
        Assert.True(model.IsTracing);
        Assert.Equal("■ Stop", model.TraceButtonText);
        Assert.True(model.IsPolling);
        Assert.Equal(TimeSpan.FromSeconds(2), model.PollInterval);
        Assert.Equal("Context", shell.Reports[^1]);

        Tick(2);
        // sp_reset_connection is hidden by default.
        Assert.Equal(["dbo.usp_ShipOrder", "dbo.usp_BillOrder", "dbo.usp_PriceBasket", "dbo.usp_GetOrderHistory"],
                     model.Calls.Select(c => c.Event.ObjectName));
        Assert.Equal("Showing 4 of 5", model.FilterCount);
        Assert.Equal(["BillingDb", "SalesDb"], model.Database.Items.Select(i => i.Value));
        Assert.Equal("Capturing: 5 calls so far", model.Verdict!.Headline);
        Assert.Equal("Read Timed", shell.Reports[^1]);

        // Another interval: the next poll waits for it.
        model.IntervalIndex = 4;   // 10 s
        Assert.Equal(TimeSpan.FromSeconds(10), model.PollInterval);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task Stop_DropsTheSession_AndThePollingStops()
    {
        var calls = new List<string>();
        var (model, _) = Connected(Repo(calls));
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);

        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.Equal(["start 0 ms", "stop"], calls);
        Assert.False(model.IsTracing);
        Assert.False(model.IsPolling);
        Assert.Empty(_dialogs.Shown);
    }

    [Fact]
    public async Task AMissingPermission_IsNamed_WithItsGrant_AndCheckAgainMakesStartAvailable()
    {
        var calls = new List<string>();
        var repo  = Repo(calls);
        repo.CheckTracePermissionsAsync = () => Task.FromResult(CantDrop);
        var (model, _) = Connected(repo);
        Assert.True(model.ToggleTraceCommand.CanExecute(null));   // not known yet: Start finds out

        await model.OnNavigatedToAsync();

        Assert.False(model.ToggleTraceCommand.CanExecute(null));
        Assert.Equal((VerdictLevel.Warning, "This login can't capture calls"), (model.Verdict!.Level, model.Verdict.Headline));
        Assert.Contains("DROP ANY EVENT SESSION, to drop it", model.Verdict.Why);
        Assert.Equal([SpTraceVerdict.Grant, SpTraceVerdict.CheckAgain], model.Verdict.Actions.Select(a => a.Key));

        await model.ActCommand.ExecuteAsync(model.Verdict.Actions[0]);
        var script = Assert.Single(_dialogs.Scripts);
        Assert.EndsWith("GRANT DROP ANY EVENT SESSION TO [app];", script.Text);
        Assert.Contains("every event session on the server", script.Notice);

        repo.CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted);
        await model.ActCommand.ExecuteAsync(model.Verdict.Actions[1]);
        Assert.True(model.ToggleTraceCommand.CanExecute(null));
        Assert.Equal("Not capturing", model.Verdict.Headline);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task APermissionTakenAwaySinceThePageOpened_IsFoundByStart_WithNoMessageBox()
    {
        var calls = new List<string>();
        var repo  = Repo(calls);
        repo.StartTraceAsync = _ => Task.FromException<TraceSessionStatus>(new TracePermissionException(CantDrop));
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();

        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.False(model.IsTracing);
        Assert.False(model.IsPolling);
        Assert.Equal("This login can't capture calls", model.Verdict!.Headline);
        Assert.False(model.ToggleTraceCommand.CanExecute(null));
        Assert.Empty(_dialogs.Shown);
        Assert.Empty(calls);   // nothing was made, so nothing is dropped
    }

    [Fact]
    public async Task AStartThatFails_SaysSo_AndDropsWhatItLeft()
    {
        var calls = new List<string>();
        var repo  = Repo(calls);
        repo.StartTraceAsync = _ => Task.FromException<TraceSessionStatus>(new InvalidOperationException("Login failed."));
        var (model, _) = Connected(repo);

        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.Equal(["Warn: Profiler: Could not start the trace: Login failed."], _dialogs.Shown);
        Assert.Equal(["stop"], calls);
        Assert.False(model.IsTracing);
        Assert.False(model.IsPolling);
    }

    [Fact]
    public async Task AStopThatFails_SaysTheSessionMayBeLeft()
    {
        var repo = Repo();
        var (model, _) = Connected(repo);
        await model.ToggleTraceCommand.ExecuteAsync(null);
        repo.StopTraceAsync = () => Task.FromException<TraceSessionStatus>(new InvalidOperationException("Timeout expired."));

        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.Equal(["Warn: Profiler: The trace stopped, but the event session may not have been dropped: Timeout expired."], _dialogs.Shown);
        Assert.False(model.IsPolling);
    }

    [Fact]
    public async Task TheButton_CantStartAgain_WhileAStartRuns()
    {
        var starting = new TaskCompletionSource<TraceSessionStatus>();
        var repo = Repo();
        repo.StartTraceAsync = _ => starting.Task;
        var (model, _) = Connected(repo);

        var start = model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.True(model.IsTracing);
        Assert.False(model.ToggleTraceCommand.CanExecute(null));
        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.Stop, "Stop"));   // the verdict waits too
        starting.SetResult(Running);
        await start;
        Assert.True(model.ToggleTraceCommand.CanExecute(null));
        Assert.True(model.IsPolling);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task Leaving_DropsTheSession_AndStopsPolling()
    {
        var calls = new List<string>();
        var (model, _) = Connected(Repo(calls));
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);

        model.OnNavigatedFrom();

        Assert.Equal(["start 0 ms", "stop"], calls);
        Assert.False(model.IsPolling);
        Assert.False(model.IsTracing);
        Assert.Empty(_dialogs.Shown);   // the page is gone: nothing to say
    }

    [Fact]
    public async Task LeavingWhileAStartRuns_DropsTheSessionOnceItStarts()
    {
        var calls    = new List<string>();
        var starting = new TaskCompletionSource<TraceSessionStatus>();
        var repo     = Repo(calls);
        repo.StartTraceAsync = _ => { calls.Add("start"); return starting.Task; };
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();

        var start = model.ToggleTraceCommand.ExecuteAsync(null);
        model.OnNavigatedFrom();
        Assert.Equal(["start"], calls);   // nothing running yet to drop
        starting.SetResult(Running);
        await start;

        Assert.Equal(["start", "stop"], calls);
        Assert.False(model.IsPolling);
    }

    [Fact]
    public async Task Leaving_CancelsThePermissionsRead_AndSaysNothing()
    {
        var reading = new TaskCompletionSource<TracePermissionReport>();
        var repo = Repo();
        repo.CheckTracePermissionsAsync = () => reading.Task;
        var (model, shell) = Connected(repo);

        var shown = model.OnNavigatedToAsync();
        var token = repo.Tokens[nameof(FakeRepository.CheckTracePermissionsAsync)];
        model.OnNavigatedFrom();

        Assert.True(token.IsCancellationRequested);
        reading.SetCanceled(token);
        await shown;
        Assert.DoesNotContain(shell.Reports, r => r.StartsWith("Error", StringComparison.Ordinal) || r.StartsWith("Read", StringComparison.Ordinal));
        Assert.Equal("Not capturing", model.Verdict!.Headline);
    }

    [Fact]
    public async Task TheFilters_NarrowTheCalls_AndClearFiltersPutsThemBack()
    {
        var (model, _) = Connected(Repo());
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);

        Tick(model.ClientApp, "OrderService");
        Assert.Equal(["dbo.usp_ShipOrder", "dbo.usp_PriceBasket", "dbo.usp_GetOrderHistory"], model.Calls.Select(c => c.Event.ObjectName));
        model.MinDurationFilterText = "90";
        Assert.Equal(["dbo.usp_ShipOrder", "dbo.usp_GetOrderHistory"], model.Calls.Select(c => c.Event.ObjectName));
        model.FilterText = "History";
        Assert.Equal("Showing 1 of 5", model.FilterCount);
        model.SpidText = "999";
        Assert.Equal("No captured calls match the current filters.", model.NoCalls);
        Assert.True(model.ShowsNoCalls);

        model.ClearFiltersCommand.Execute(null);

        Assert.Equal(4, model.Calls.Count);   // sp_reset_connection hidden again, as the page opens
        Assert.True(model.ClientApp.IsAll);
        Assert.Equal("", model.FilterText);
        model.HideResets = false;
        Assert.Equal("5 calls", model.FilterCount);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task AFilterTicked_StaysAChoice_AfterItsCallsAreCleared()
    {
        var (model, _) = Connected(Repo());
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Tick(model.Database, "BillingDb");

        model.ClearCommand.Execute(null);

        Assert.Equal(["BillingDb"], model.Database.Items.Select(i => i.Value));
        Assert.Equal("BillingDb", model.Database.Summary);
        Assert.Equal("No calls captured yet.", model.NoCalls);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task SeveralValuesTicked_AnyMatchesInABox_AndEveryBoxMustMatch()
    {
        var (model, _) = Connected(Repo());
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        model.HideResets = false;

        Tick(model.ClientApp, "BillingService", "OrderService");
        Assert.Equal("5 calls", model.FilterCount);
        Assert.Equal("2 selected", model.ClientApp.Summary);

        Tick(model.Database, "BillingDb");
        Assert.Equal(["dbo.usp_BillOrder"], model.Calls.Select(c => c.Event.ObjectName));
        Assert.Equal("Showing 1 of 5", model.FilterCount);

        model.ClientApp.Items.Single(i => i.Value == "BillingService").IsChecked = false;
        Assert.Equal("No captured calls match the current filters.", model.NoCalls);

        Tick(model.Database, "SalesDb");
        Assert.Equal(4, model.Calls.Count);   // OrderService's, in either database
        Tick(model.Event, "rpc_completed");
        Tick(model.Login, "SVC_ORDERS");
        Tick(model.Host, "APP-WEB03");
        Assert.Equal("Showing 4 of 5", model.FilterCount);

        model.ClearFiltersCommand.Execute(null);

        Assert.All(new[] { model.Database, model.Login, model.ClientApp, model.Host, model.Event }, box => Assert.True(box.IsAll));
        Assert.Equal("Showing 4 of 5", model.FilterCount);   // sp_reset_connection hidden again
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task TheTicks_SurviveTheBufferRollingOver()
    {
        var repo  = Repo();
        var flood = Enumerable.Range(0, SpTraceViewModel.MaxRowsRetained).Select(i => Call(0, $"dbo.usp_Step{i}", 5, 90, "OrderService")).ToList();
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([Calls, flood]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Tick(model.Database, "BillingDb");
        Assert.Single(model.Calls);

        Tick(2);   // 5,000 more: every BillingDb call is dropped

        Assert.DoesNotContain(model.AllCalls, c => c.Event.DatabaseName == "BillingDb");
        Assert.Equal(["BillingDb", "SalesDb"], model.Database.Items.Select(i => i.Value));
        Assert.Equal("BillingDb", model.Database.Summary);
        Assert.Equal("No captured calls match the current filters.", model.NoCalls);
        Assert.Equal($"Showing 0 of {SpTraceViewModel.MaxRowsRetained:N0}", model.FilterCount);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task SqlVitalsOwnCalls_AreHiddenByDefault_AndShownAgainWithoutRestarting()
    {
        var repo  = Repo();
        var calls = new List<string>();
        var own   = new[]
        {
            Call(8, "sys.sp_spaceused", 3, 55, "SqlVitals"),
            Call(6, "sys.sp_spaceused", 4, 56, "sqlvitals collector"),   // either name, in any case
            Call(5, "dbo.usp_Report", 20, 57, "SqlVitals - Prod"),         // the user's own Application Name: not ours
        };
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[.. Calls, .. own]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        repo.StartTraceAsync      = _ => { calls.Add("start"); return Task.FromResult(Running); };
        var (model, _) = Connected(repo);
        Assert.True(model.HideSqlVitals);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);

        Assert.DoesNotContain(model.Calls, c => c.Event.SessionId is 55 or 56);
        Assert.Contains(model.Calls, c => c.Event.SessionId == 57);
        Assert.Equal("Showing 5 of 8", model.FilterCount);   // and sp_reset_connection

        model.HideSqlVitals = false;

        Assert.Contains(model.Calls, c => c.Event.SessionId == 55);
        Assert.Contains(model.Calls, c => c.Event.SessionId == 56);
        Assert.Equal(["start"], calls);   // the same trace
        Assert.Contains("SqlVitals", model.ClientApp.Items.Select(i => i.Value));

        model.ClearFiltersCommand.Execute(null);

        Assert.True(model.HideSqlVitals);
        Assert.Equal("Showing 5 of 8", model.FilterCount);
        model.OnNavigatedFrom();
    }

    [Theory]
    [InlineData("SqlVitals", true)]
    [InlineData("SQLVITALS", true)]
    [InlineData("SqlVitals Collector", true)]
    [InlineData("SqlVitals - Prod", false)]
    [InlineData("Core Microsoft SqlClient Data Provider", false)]
    [InlineData(null, false)]
    public void IsSqlVitals_KnowsOurApplicationNames(string? app, bool ours) =>
        Assert.Equal(ours, SpTraceViewModel.IsSqlVitals(app));

    [Fact]
    public async Task APoll_KeepsTheCallSelected_AndScrollsToTheNewest()
    {
        var repo  = Repo();
        var later = Call(0, "dbo.usp_Refund", 55, 80, "BillingService");
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([Calls, [later]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        SpTraceCall? scrolled = null;
        model.ScrollTo += call => scrolled = call;
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        model.SelectedCall = model.Calls.Single(c => c.Event.ObjectName == "dbo.usp_BillOrder");

        Tick(2);

        Assert.Equal("dbo.usp_BillOrder", model.SelectedCall!.Event.ObjectName);
        Assert.Same(later, model.Calls[0].Sources[0]);
        Assert.NotSame(later, scrolled?.Sources[0]);   // not while a call is selected (#308)
        model.SelectedCall = null;
        model.FilterText = "refund";
        Assert.Same(later, scrolled?.Sources[0]);

        // Auto-scroll off: the grid stays where it is.
        model.AutoScroll = false;
        scrolled = null;
        model.FilterText = "usp";
        Assert.Null(scrolled);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task ShowTheSlowest_ClearsTheFiltersThatHideIt_AndSelectsIt()
    {
        var (model, _) = Connected(Repo());
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        SpTraceCall? shown = null;
        model.ShowRow += call => shown = call;
        model.FilterText = "Basket";

        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.ShowSlowest, "Show the slowest"));

        Assert.Equal("dbo.usp_GetOrderHistory", model.SelectedCall!.Event.ObjectName);
        Assert.Same(model.SelectedCall, shown);
        Assert.Equal("", model.FilterText);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task AFailedRead_SaysSoInTheVerdict_ButAFailedPollOnlyInTheTopBar()
    {
        var repo = Repo();
        repo.CheckTracePermissionsAsync = () => Task.FromException<TracePermissionReport>(new InvalidOperationException("Timeout expired."));
        var (model, shell) = Connected(repo);

        await model.OnNavigatedToAsync();

        Assert.Equal((VerdictLevel.Unknown, "Couldn't read the login's permissions"), (model.Verdict!.Level, model.Verdict.Headline));
        Assert.Equal("Error: Timeout expired. Refresh to try again.", model.Verdict.Why);
        Assert.Equal("Error Load: Timeout expired.", shell.Reports[^1]);

        // Running: a poll that fails says so in the top bar; the trace and its verdict carry on.
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        repo.PollTraceEventsAsync = () => Task.FromException<IReadOnlyList<SpTraceEvent>>(new InvalidOperationException("Timeout expired."));
        Tick(2);
        Assert.Equal("Error Timed: Timeout expired.", shell.Reports[^1]);
        Assert.Equal("Capturing: 5 calls so far", model.Verdict!.Headline);
        Assert.True(model.IsPolling);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task TheDrawersPlan_IsTheProceduresCachedPlan()
    {
        var (model, _) = Connected(Repo());

        Assert.Equal("<plan of dbo.usp_BillOrder/>", await model.PlanOfAsync("dbo.usp_BillOrder"));
    }

    // #288: the app is closing. The shell drops the session; a start still running drops its own.
    [Fact]
    public async Task ClosingWhileAStartRuns_CancelsNothingOnScreen_AndDropsTheSessionOnceItStarts()
    {
        var calls    = new List<string>();
        var starting = new TaskCompletionSource<TraceSessionStatus>();
        var repo     = Repo(calls);
        repo.StartTraceAsync = _ => { calls.Add("start"); return starting.Task; };
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();

        var start = model.ToggleTraceCommand.ExecuteAsync(null);
        model.PrepareForShutdown();
        starting.SetResult(Running);
        await start;

        Assert.Equal(["start", "stop"], calls);
        Assert.False(model.IsPolling);
        Assert.Empty(_dialogs.Shown);
    }

    [Fact]
    public async Task AStartCancelledByLeaving_SaysNothing_AndDropsWhatItMade()
    {
        var calls    = new List<string>();
        var starting = new TaskCompletionSource<TraceSessionStatus>();
        var repo     = Repo(calls);
        repo.StartTraceAsync = _ => { calls.Add("start"); return starting.Task; };
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();

        var start = model.ToggleTraceCommand.ExecuteAsync(null);
        model.OnNavigatedFrom();
        starting.SetCanceled();   // leaving cancels the start, as the page's lifetime does
        await start;

        Assert.Empty(_dialogs.Shown);
        Assert.Equal(["start", "stop"], calls);
        Assert.False(model.IsTracing);
        Assert.False(model.IsPolling);
    }

    [Fact]
    public async Task SqlVitalsOwnCalls_WhileHidden_AreLeftOutOfTheVerdict_AndTheSlowest()
    {
        var repo  = Repo();
        var ours  = Call(3, "sys.sp_spaceused", 9_000, 55, "SqlVitals");
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Calls[0], ours]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Tick(model.ClientApp, "OrderService");

        Assert.Equal("Capturing: 1 call so far", model.Verdict!.Headline);
        Assert.Contains("dbo.usp_GetOrderHistory", model.Verdict.Why);
        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.ShowSlowest, "Show the slowest"));
        Assert.Same(Calls[0], model.SelectedCall?.Sources[0]);
        Assert.Equal("OrderService", model.ClientApp.Summary);   // shown already: the ticks stay

        // Shown: the verdict counts them, and the slowest is SqlVitals's own.
        model.HideSqlVitals = false;
        Assert.Equal("Capturing: 2 calls so far", model.Verdict!.Headline);
        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.ShowSlowest, "Show the slowest"));
        Assert.Same(ours, model.SelectedCall?.Sources[0]);
        Assert.False(model.HideSqlVitals);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task TheSlowest_HiddenByTheDefaultFilters_IsShownToo()
    {
        var repo  = Repo();
        var reset = Call(3, "sys.sp_reset_connection", 9_000, 64, "OrderService");
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Calls[0], Calls[1], reset]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Assert.DoesNotContain(reset, model.Calls.Select(c => c.Sources[0]));

        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.ShowSlowest, "Show the slowest"));

        Assert.Same(reset, model.SelectedCall?.Sources[0]);
        Assert.Contains(reset, model.Calls.Select(c => c.Sources[0]));
        Assert.False(model.HideResets);
        model.OnNavigatedFrom();
    }

    // One request of OrderService's: the client calls dbo.usp_PlaceOrder, which calls usp_PriceBasket,
    // which calls usp_GetTaxRate. Each ends before its caller; seq counts up as they end.
    private const string Request = "5A4D5C9E-1B2C-4D3E-8F90-0A1B2C3D4E5F";

    private static SpTraceEvent Nested(string ev, string proc, double startMs, double durationMs, int seq) =>
        new(Now.AddMilliseconds(Math.Floor(startMs + durationMs)), ev, proc, ev == "module_end" ? "P" : null, "SalesDb",
            (long)durationMs, 1, 10, 0, 0, 1, 61, "svc_orders", "OrderService", "APP-WEB03", null, $"{Request}-{seq}")
        {
            DurationUs = (long)(durationMs * 1000),
        };

    private static readonly SpTraceEvent Tax    = Nested("module_end", "usp_GetTaxRate", 5, 10, 1);
    private static readonly SpTraceEvent Price  = Nested("module_end", "usp_PriceBasket", 3, 15, 2);
    private static readonly SpTraceEvent Place  = Nested("module_end", "usp_PlaceOrder", 0.1, 20, 3);
    private static readonly SpTraceEvent Client = Nested("rpc_completed", "dbo.usp_PlaceOrder", 0, 20.3, 4);

    private static SpTraceCall Row(SpTraceViewModel model, SpTraceEvent call) => model.AllCalls.Single(c => c.Sources.Any(s => ReferenceEquals(s, call)));

    [Fact]
    public async Task EachCall_SaysWhatCalledIt_AndItsLevel()
    {
        var repo  = Repo();
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Tax, Price, Place, Client]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);

        Assert.Equal(("usp_PriceBasket", 3), (Row(model, Tax).CalledBy, Row(model, Tax).Level));
        Assert.Equal(("dbo.usp_PlaceOrder", 2), (Row(model, Price).CalledBy, Row(model, Price).Level));
        Assert.Equal(("(client)", 1), (Row(model, Place).CalledBy, Row(model, Place).Level));
        Assert.Equal(("(client)", 1), (Row(model, Client).CalledBy, Row(model, Client).Level));
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task ACallReadBeforeItsCaller_GetsItOnTheNextPoll_OnTheSameRow()
    {
        var repo  = Repo();
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Tax, Price], [Place, Client]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        var price = Row(model, Price);
        model.SelectedCall = price;
        Assert.Null(price.CalledBy);   // usp_PlaceOrder hasn't ended yet
        var changed = new List<string?>();
        price.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Tick(2);

        Assert.Same(price, Row(model, Price));
        Assert.Equal(("dbo.usp_PlaceOrder", 2), (price.CalledBy, price.Level));
        Assert.Equal([string.Empty], changed);   // every property, once
        Assert.Same(price, model.SelectedCall);
        model.OnNavigatedFrom();
    }

    // #308: the client's event has the figures and the result, and comes in last.
    [Fact]
    public async Task ACallWhoseClientEventComesLater_IsTheSameRow_WithItsFiguresAndResult()
    {
        var repo   = Repo();
        var module = Place with { CpuTimeMs = null, LogicalReads = null, Writes = null };
        var polls  = new Queue<IReadOnlyList<SpTraceEvent>>([[module], [Client with { Result = "Error" }]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        var row = Assert.Single(model.Calls);
        model.SelectedCall = row;
        Assert.Null(row.Event.LogicalReads);

        Tick(2);

        Assert.Same(row, Assert.Single(model.Calls));
        Assert.Same(row, model.SelectedCall);
        Assert.Equal((10L, "Error"), (row.Event.LogicalReads, row.Event.Result));
        Assert.Equal(["Error"], model.Result.Items.Select(i => i.Value));
        Assert.Contains("1 failed.", model.Verdict!.Why);
        model.OnNavigatedFrom();
    }

    [Fact]
    public void TheOldestCallsGo_WithTheirEvents()
    {
        var list = new SpTraceCallList(maxRows: 3);
        list.Add([Tax, Price]);
        list.Add([Calls[0], Calls[1], Calls[2]]);   // Tax and Price go

        list.Add([Place, Client]);

        Assert.Equal(3, list.Rows.Count);
        Assert.Equal(["dbo.usp_PriceBasket", "dbo.usp_BillOrder", "dbo.usp_PlaceOrder"], list.Rows.Select(r => r.Event.ObjectName));
        list.Clear();
        Assert.Empty(list.Rows);
    }

    [Fact]
    public async Task TopLevelOnly_HidesTheNestedCalls_AndClearFiltersTurnsItOff()
    {
        var repo  = Repo();
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Tax, Price, Place, Client, Calls[0]]]);
        repo.PollTraceEventsAsync = () => Task.FromResult(polls.Count > 0 ? polls.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Assert.False(model.TopLevelOnly);
        Assert.Equal(4, model.Calls.Count);

        model.TopLevelOnly = true;

        // The client's two calls, once each: usp_PlaceOrder's module_end is in its row (#308).
        Assert.Equal(new[] { "dbo.usp_PlaceOrder", "dbo.usp_GetOrderHistory" }.Order(StringComparer.Ordinal),
                     model.Calls.Select(c => c.Event.ObjectName).Order(StringComparer.Ordinal));
        Assert.Equal("Showing 2 of 4", model.FilterCount);

        model.ClearFiltersCommand.Execute(null);

        Assert.False(model.TopLevelOnly);
        Assert.Equal(4, model.Calls.Count);
        model.OnNavigatedFrom();
    }

    // ── Privacy ──────────────────────────────────────────────────────────

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
                Lines.Add(formatter(state, exception) + exception);
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task AValueCaptured_ReachesOnlyTheGrid()
    {
        const string sentinel = "patient-7713-private";
        var logs = new CapturingLogs();
        AppLog.Factory.AddProvider(logs);
        var repo  = Repo();
        var polls = new Queue<IReadOnlyList<SpTraceEvent>>([[Calls[0] with { Statement = $"EXEC dbo.usp_GetOrderHistory @Name = N'{sentinel}'" }]]);
        repo.PollTraceEventsAsync = () => polls.Count > 0 ? Task.FromResult(polls.Dequeue())
            : Task.FromException<IReadOnlyList<SpTraceEvent>>(new InvalidOperationException("The server said no."));
        var (model, shell) = Connected(repo);
        await model.OnNavigatedToAsync();
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        Assert.Contains(sentinel, Assert.Single(model.Calls).Event.ParametersText, StringComparison.Ordinal);   // the test is about something

        // A poll that then fails, a stop that fails, and leaving, with the value on screen.
        Tick(2);
        repo.StopTraceAsync = () => Task.FromException<TraceSessionStatus>(new InvalidOperationException("The server said no."));
        var said = new List<string?> { model.Verdict!.Headline, model.Verdict.Why, model.SaveState()?.ToString() };
        model.OnNavigatedFrom();
        said.AddRange(shell.Reports);
        said.AddRange(shell.Readings);
        said.AddRange(_dialogs.Shown);

        Assert.All(said, text => Assert.DoesNotContain(sentinel, text ?? "", StringComparison.OrdinalIgnoreCase));
        lock (logs.Lines)
        {
            Assert.Contains(logs.Lines, l => l.Contains("Profiler", StringComparison.Ordinal));
            Assert.All(logs.Lines, l => Assert.DoesNotContain(sentinel, l, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void TheCapturedCalls_HaveNoWayToTheHistoryTheCacheOrTheExport()
    {
        var needs = typeof(SpTraceViewModel).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType.Name).ToList();
        Assert.DoesNotContain(needs, name => new[] { "History", "Cache", "Activity", "Log", "Notif", "Chat" }.Any(w => name.Contains(w, StringComparison.Ordinal) && name != nameof(IDialogService)));

        // Only the trace's own code knows a captured call.
        var root = System.IO.Path.GetDirectoryName(DesktopSource.Dir)!;
        var knows = new[] { "Engine", "Desktop" }
            .SelectMany(d => System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(root, d), "*.cs", System.IO.SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => System.IO.File.ReadAllText(f) is var code && (code.Contains("SpTraceEvent", StringComparison.Ordinal)
                                                                   || code.Contains("PollTraceEventsAsync", StringComparison.Ordinal)))
            .Select(f => System.IO.Path.GetFileName(f)).Order(StringComparer.Ordinal);
        Assert.Equal(["ISpTraceRepository.cs", "LifetimeRepository.cs", "QueriesVerdicts.cs", "RowDetails.cs", "SpTrace.cs", "SpTraceCall.cs", "SpTraceCallList.cs", "SpTraceRepository.cs",
                      "SpTraceViewModel.cs", "SpTraceXmlParser.cs", "TraceCalls.cs", "TraceSessionSql.cs", "WaitStatsRepository.cs"], knows);
    }

    // ── What the review of #308 found ────────────────────────────────────

    private static SpTraceEvent Ran(string ev, string? proc, double startMs, double durationMs, int sequence, string request, string? sql = null) =>
        new(Now.AddMilliseconds(Math.Floor(startMs + durationMs)), ev, proc, "P", "SalesDb", (long)durationMs, null, null, null, null, null, 61, "svc", "App", "HOST",
            sql ?? $"EXEC {proc}", $"{request}-{sequence}") { DurationUs = (long)(durationMs * 1000), Result = ev == SpTraceEvent.Module ? null : "OK" };

    private static SpTraceEvent Raised(double atMs, int sequence, string request, bool caught = false) =>
        Ran(SpTraceEvent.ErrorReported, null, atMs, 0, sequence, request) with { ErrorNumber = 50000 + sequence, Error = "boom", IsCaught = caught, Result = null };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALongCall_IsStillFailed_ByAnErrorWhoseRowWent(bool cleared)
    {
        var request = Guid.NewGuid().ToString();
        var list = new SpTraceCallList(maxRows: 3);
        list.Add([Raised(10, 1, request), Ran(SpTraceEvent.Module, "dbo.Inner", 5, 10, 2, request)]);
        Assert.Equal("Error", Assert.Single(list.Rows).Event.Result);

        if (cleared)
            list.Clear();
        else
            list.Add([.. Calls.Take(4)]);
        Assert.DoesNotContain(list.Rows, r => r.Event.ObjectName == "dbo.Inner");
        list.Add([Ran(SpTraceEvent.Module, "dbo.Outer", 0, 5000, 3, request), Ran(SpTraceEvent.Rpc, "dbo.Outer", 0, 5000, 4, request)]);

        Assert.DoesNotContain(list.Rows, r => r.Event.ObjectName == "dbo.Inner");
        Assert.Equal(("Error", 50001), list.Rows.Where(r => r.Event.ObjectName == "dbo.Outer").Select(r => (r.Event.Result!, r.Event.ErrorNumber!.Value)).Single());
    }

    [Fact]
    public void ARequestThatKeepsRaisingErrors_CostsNoMoreAsItGoesOn()
    {
        var request = Guid.NewGuid().ToString();
        var list = new SpTraceCallList(maxRows: 1000);
        var sequence = 0;
        var at = 0.0;
        TimeSpan Poll()
        {
            var events = new List<SpTraceEvent>();
            for (var i = 0; i < 500; i++, at += 10)
            {
                events.Add(Raised(at + 2, ++sequence, request, caught: true));
                events.Add(Raised(at + 2, ++sequence, request));
                events.Add(Ran(SpTraceEvent.Module, "dbo.Inner", at, 5, ++sequence, request));
            }
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            list.Add(events);
            return System.Diagnostics.Stopwatch.GetElapsedTime(started);
        }

        for (var i = 0; i < 40; i++)
            Poll();

        // Bounded by the rows kept, not by the 20,000 calls and 40,000 errors that came.
        Assert.InRange(list.EventsKept, 1000, 3000);
        Assert.InRange(Poll().TotalMilliseconds, 0, 1000);
        Assert.All(list.Rows, r => Assert.Equal("Error", r.Event.Result));
    }

    [Fact]
    public void ErrorsNoCallHasRaisedYet_AreKeptWithinALimit()
    {
        var request = Guid.NewGuid().ToString();
        var list = new SpTraceCallList(maxRows: 1000);
        for (var i = 0; i < 1000; i++)
            list.Add([Raised(i, i + 1, request)]);
        Assert.InRange(list.EventsKept, 1, 101);

        list.Add([Ran(SpTraceEvent.Rpc, "dbo.Outer", 0, 5000, 2000, request)]);

        Assert.Equal(50001, Assert.Single(list.Rows).Event.ErrorNumber);
    }

    // ── What to capture (#308) ───────────────────────────────────────────

    [Fact]
    public async Task WhatIsTicked_IsWhatStartAsksFor_AndIsLockedWhileItRuns()
    {
        var asked = new List<SpTraceOptions>();
        var repo = Repo();
        repo.StartTraceAsync = options => { asked.Add(options); return Task.FromResult(Running); };
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        Assert.True(model is { CaptureProcedures: true, CaptureQueries: false, CaptureStatements: false, CaptureThisDatabase: true, OffersAllDatabases: true, CanChangeCapture: true });

        (model.CaptureProcedures, model.CaptureQueries, model.CaptureStatements, model.CaptureThisDatabase) = (false, true, true, false);
        Assert.Contains("T-SQL and statements inside procedures, in every database", model.Verdict!.Why, StringComparison.Ordinal);
        await model.ToggleTraceCommand.ExecuteAsync(null);

        Assert.True(Assert.Single(asked) is { Procedures: false, Queries: true, Statements: true, CurrentDatabaseOnly: false });
        Assert.False(model.CanChangeCapture);
        Assert.StartsWith("T-SQL and statements inside procedures, in every database.", model.Verdict!.Why, StringComparison.Ordinal);
        Tick(2);
        Assert.Empty(model.Calls);   // procedure calls: not ticked, whatever the server sent

        await model.ToggleTraceCommand.ExecuteAsync(null);
        Assert.True(model.CanChangeCapture);
    }

    [Fact]
    public async Task WithNothingTicked_StartCantBePressed()
    {
        var (model, _) = Connected(Repo());
        await model.OnNavigatedToAsync();

        model.CaptureProcedures = false;
        Assert.False(model.ToggleTraceCommand.CanExecute(null));
        Assert.Empty(model.Verdict!.Actions);

        model.CaptureStatements = true;
        Assert.True(model.ToggleTraceCommand.CanExecute(null));
    }

    // Azure SQL Database's sessions belong to one database; a plan is looked up in the connection's.
    [Fact]
    public async Task AllDatabases_IsNotOfferedOnAzureSqlDatabase_AndAPlanOnlyInTheConnectionsDatabase()
    {
        var repo = Repo();
        repo.CheckTracePermissionsAsync = () => Task.FromResult(TracePermissionReport.Granted with { AllDatabases = false, Database = "SalesDb" });
        var (model, _) = Connected(repo);
        model.CaptureAllDatabases = true;

        await model.OnNavigatedToAsync();

        Assert.False(model.OffersAllDatabases);
        Assert.True(model.CaptureThisDatabase);
        Assert.True(model.HasPlan(Call(1, "dbo.usp_A", 1, 61, "x", "salesdb")));
        Assert.False(model.HasPlan(Call(1, "dbo.usp_A", 1, 61, "x", "BillingDb")));
        Assert.True(model.HasPlan(Call(1, "sales.usp_A", 1, 61, "x") with { EventName = SpTraceEvent.StatementCompleted }));
        Assert.False(model.HasPlan(Call(1, "usp_A", 1, 61, "x") with { EventName = SpTraceEvent.StatementCompleted }));   // whose schema?
    }

    // ── Reading while it runs (#308) ─────────────────────────────────────

    // Started, with a poll for each batch of calls.
    private async Task<SpTraceViewModel> Started(params SpTraceEvent[][] polls)
    {
        var queue = new Queue<IReadOnlyList<SpTraceEvent>>(polls);
        var repo = Repo();
        repo.PollTraceEventsAsync = () => Task.FromResult(queue.Count > 0 ? queue.Dequeue() : []);
        var (model, _) = Connected(repo);
        await model.OnNavigatedToAsync();
        Assert.False(model.CanPause);
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Tick(2);
        return model;
    }

    [Fact]
    public async Task Paused_TheListIsStill_TheReadingGoesOn_AndResumeShowsWhatCameIn()
    {
        var model = await Started(Calls, [Call(0, "dbo.usp_New", 7, 80, "OrderService"), Call(0, "dbo.Own", 7, 81, "SqlVitals")], [Call(0, "dbo.usp_Newer", 8, 80, "BillingService")]);
        Assert.Equal((true, "Pause"), (model.CanPause, model.PauseText));

        model.IsPaused = true;
        Assert.Equal("Resume (0 waiting)", model.PauseText);
        var shown = model.Calls.ToList();
        Tick(2);
        Tick(2);
        Assert.Equal(shown, model.Calls);
        Assert.Equal("Resume (2 waiting)", model.PauseText);   // not SqlVitals's own, which is hidden

        model.FilterText = "newer";
        Assert.Equal("Resume (1 waiting)", model.PauseText);
        model.FilterText = "";

        model.IsPaused = false;
        Assert.Equal("Pause", model.PauseText);
        Assert.Equal(["dbo.usp_New", "dbo.usp_Newer"], model.Calls.Take(2).Select(c => c.Event.ObjectName).Order());
        Assert.Equal(shown, model.Calls.Skip(2));
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task WhatWaited_IsStillThereAfterStop_AndGoneAfterClear()
    {
        var model = await Started(Calls, [Call(0, "dbo.usp_New", 7, 80, "OrderService")]);
        model.IsPaused = true;
        Tick(2);
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Assert.Equal((true, "Resume (1 waiting)"), (model.CanPause, model.PauseText));

        model.ClearCommand.Execute(null);
        Assert.Equal("Resume (0 waiting)", model.PauseText);
        model.IsPaused = false;
        Assert.Empty(model.Calls);
        Assert.False(model.CanPause);
    }

    [Fact]
    public async Task AutoScroll_WaitsWhileACallIsSelected()
    {
        var model = await Started(Calls, [Call(0, "dbo.usp_New", 7, 80, "OrderService")], [Call(-1, "dbo.usp_Newer", 8, 80, "OrderService")]);
        var scrolled = new List<string?>();
        model.ScrollTo += call => scrolled.Add(call.Event.ObjectName);

        model.SelectedCall = model.Calls[2];
        Tick(2);
        Assert.Empty(scrolled);

        model.SelectedCall = null;
        Tick(2);
        Assert.Equal(["dbo.usp_Newer"], scrolled.TakeLast(1));
        model.OnNavigatedFrom();
    }

    [Theory]
    [InlineData("usp_bill", 1)]                 // Procedure
    [InlineData("1,840", 1)]                    // Dur, as shown
    [InlineData("1840", 1)]                     // and as a number
    [InlineData("OrderService 96", 1)]          // every word, in any column
    [InlineData("\"@CustomerId=1042\"", 4)]     // Parameters / SQL
    [InlineData("\"@CustomerId = 1042\"", 4)]   // the statement
    [InlineData("nothing", 0)]
    public async Task FilterRows_LooksInEveryColumn(string typed, int rows)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            var model = await Started(Calls);
            model.FilterText = typed;
            Assert.Equal(rows, model.Calls.Count);
            model.OnNavigatedFrom();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public async Task ARowThatChanges_IsFilteredByWhatItShowsNow()
    {
        var request = Guid.NewGuid().ToString();
        var model = await Started([Ran(SpTraceEvent.Module, "Inner", 5, 10, 1, request)], [Ran(SpTraceEvent.Rpc, "dbo.Outer", 0, 50, 2, request)]);
        model.FilterText = "outer";
        Assert.Empty(model.Calls);

        Tick(2);   // its caller ended: Called by says Outer
        Assert.Equal(2, model.Calls.Count);
        model.OnNavigatedFrom();
    }

    // 10,000 rows, 1,000 more a poll, a filter typed: the window's thread does it in well under the
    // time between two polls. The limit is loose, for a busy build machine.
    [Fact]
    public async Task TenThousandRows_TakeAPollWithoutHoldingUpTheWindow()
    {
        static SpTraceEvent[] Many(int from, int count) => [.. Enumerable.Range(from, count).Select(i => Call(0, $"dbo.usp_{i % 50}", i, i % 90, $"App{i % 7}") with { EventTime = Now.AddMilliseconds(i) })];
        SpTraceEvent[][] polls = [Many(0, 10_000), .. Enumerable.Range(0, 5).Select(p => Many(10_000 + p * 1000, 1000))];
        Assert.All(polls.SelectMany(p => p), e => Assert.NotNull(e.Text));   // parsed off the window's thread, by the repository
        var model = await Started(polls);
        Assert.Equal(10_000, model.AllCalls.Count);
        model.FilterText = "usp";

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
            Tick(2);

        Assert.Equal((10_000, 14_999L), (model.Calls.Count, model.Calls[0].Event.DurationMs));
        Assert.True(clock.ElapsedMilliseconds / 5 < 1000, $"{clock.ElapsedMilliseconds / 5} ms a poll");
        model.OnNavigatedFrom();
    }

    // ── What the review of part 4 found ──────────────────────────────────

    [Fact]
    public async Task ClearingTheFilters_WhilePaused_CountsWhatWaitsAgain()
    {
        var model = await Started(Calls, [Call(0, "dbo.usp_New", 7, 80, "BillingService")]);
        Tick(model.ClientApp, "OrderService");
        model.IsPaused = true;
        Tick(2);
        Assert.Equal("Resume (0 waiting)", model.PauseText);

        model.ClearFiltersCommand.Execute(null);
        Assert.Equal("Resume (1 waiting)", model.PauseText);
        model.OnNavigatedFrom();
    }

    [Fact]
    public async Task PausedBeforeTheFirstCall_TheVerdictStillSaysWhatWasCaptured()
    {
        var model = await Started([], Calls);
        model.IsPaused = true;
        Tick(2);
        Assert.Equal("Capturing: 5 calls so far", model.Verdict!.Headline);
        Assert.Equal("Paused. Resume shows the calls that came in.", model.NoCalls);
        await model.ToggleTraceCommand.ExecuteAsync(null);
        Assert.Equal("Stopped, with 5 calls captured", model.Verdict!.Headline);

        await model.ActCommand.ExecuteAsync(new VerdictAction(SpTraceVerdict.ShowSlowest, "Show the slowest"));
        Assert.False(model.IsPaused);
        Assert.Equal("dbo.usp_GetOrderHistory", model.SelectedCall!.Event.ObjectName);
    }
}
