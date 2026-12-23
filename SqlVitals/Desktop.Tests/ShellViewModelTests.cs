using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Services.Wpf;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Shell;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Loading;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Service;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The main window's logic on its own (#191): no window and no page, the window's side faked
/// (<see cref="FakePageHost"/>). Two saved servers, PROD-A (the active one) and PROD-B; opening a
/// server's page switches to it, Back and Forward go through the visits, a page the server hasn't
/// got opens its Overview, only the page on screen owns the top bar, and the quick switcher opens
/// what it finds.
/// </summary>
public sealed class ShellViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeUiDispatcher _ui = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeDialogService _dialogs = new();
    private readonly FakePageHost _host = new();
    private readonly Repositories _repositories = new();
    private readonly ConnectionSettings _a = Conn("prod-a", "PROD-A");
    private readonly ConnectionSettings _b = Conn("prod-b", "PROD-B");

    private ConnectionSettingsService _settings = null!;
    private PageFactory _pages = null!;
    private ShellViewModel? _shell;

    private static ConnectionSettings Conn(string server, string name) => new()
    {
        Server         = server,
        Name           = name,
        Database       = "Sales",
        Authentication = SqlAuthMode.Windows,
    };

    public void Dispose()
    {
        _shell?.Shutdown(Engine.Monitoring.WatchStop.AppExit);
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // The collector service on this PC; null for one with nothing in it.
    private FakeCollectorControl? _collector;

    // The shell over the saved connections, the first active, started and showing its first page.
    private ShellViewModel Started(params ConnectionSettings[] connections)
    {
        Directory.CreateDirectory(_dir);
        _settings = new ConnectionSettingsService(_dir);
        foreach (var conn in connections)
            _settings.Upsert(conn);
        if (connections.Length > 0)
            _settings.SetActive(connections[0].Id);

        var monitoring = new MonitoringManager(new HistoryWriter(Path.Combine(_dir, "history.db"), (_, _) => { }),
                                               (_, _) => new FakeRepository { Unreachable = true });
        _pages = new PageFactory(this);
        _shell = new ShellViewModel(_pages, _dialogs, _settings, monitoring,
                                    new ChatNotificationService(new HttpWebhookSender(), "DBA-PC01", _ => { }),
                                    _repositories, new CollectorLink(_collector ?? new FakeCollectorControl(_dir), _settings, _ui, TimeProvider.System),
                                    new DirectWatchStarter(monitoring), _ui, _time, new RefreshScheduler(_time, _ui));
        _shell.Attach(_host);
        _shell.Start(windowWidth: 1320);
        UiThread.Wait(_shell.OpenFirstPageAsync());
        return _shell;
    }

    private string Breadcrumb => _shell!.TopBar.BreadcrumbText;

    // What every page made from now on waits for before it has read; null reads at once.
    private TaskCompletionSource? _gate;

    // The clock moves on, and what fell due on it runs.
    private void Step(TimeSpan time)
    {
        _time.Advance(time);
        _ui.RunPosted();
    }

    private void Step(double seconds) => Step(TimeSpan.FromSeconds(seconds));

    private StubPage Page => (StubPage)_shell!.CurrentPage!;

    // ── Servers ──────────────────────────────────────────────────────────

    [Fact]
    public void ItStarts_OnHome_WithMoreThanOneServer_TheServersByName() => OnDispatcher.Run(() =>
    {
        var shell = Started(_b, _a);

        Assert.Equal(["PROD-A", "PROD-B"], shell.Servers.Select(s => s.DisplayName));
        Assert.Equal("Home", shell.Current!.Tag);
        Assert.Equal("All servers", Breadcrumb);
        Assert.Null(shell.Sidebar.Server);
        Assert.Equal("Home", shell.Sidebar.Current);
        Assert.Equal(1, Page.Loads);
        Assert.Equal(["Restore Home", "Scroll Home"], _host.Calls);
        Assert.Equal(_b.Id, shell.ActiveConnectionId);
        Assert.True(shell.TopBar.CanRefresh);
        Assert.Equal(string.Empty, shell.TopBar.Message);
    });

    [Fact]
    public void OpeningAnotherServersPage_SwitchesToIt_AndItsWorkspaceShows() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);

        UiThread.Wait(shell.OpenPageAsync("Processes", _b.Id));

        Assert.Equal(_b.Id, shell.ActiveConnectionId);
        Assert.Equal(_b.Id, _settings.Load().ActiveConnectionId);
        Assert.Equal("Processes", shell.Current!.Tag);
        Assert.Equal(_b.Id, shell.WorkspaceServer);
        Assert.Same(shell.Servers.Single(s => s.Settings.Id == _b.Id), shell.Sidebar.Server);
        Assert.Equal("Processes", shell.Sidebar.Current);
        Assert.Contains("PROD-B", Breadcrumb, StringComparison.Ordinal);
        // The page reads PROD-B: the repository was built for it.
        Assert.Equal(_b.Id, _pages.Made[^1].ConnectionId);
        Assert.Equal("Server=prod-b", _repositories.Created[^1]);
    });

    [Fact]
    public void TheServerMenu_OpensTheSamePageOnAnotherServer_AndBackSwitchesBack() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Waits", _a.Id));

        shell.TopBar.SwitchServer(_b.Id, current: _a.Id);
        UiThread.WaitUntil(() => shell.ActiveConnectionId == _b.Id && shell.Current?.ConnectionId == _b.Id);
        Assert.Equal("Waits", shell.Current!.Tag);
        Assert.Equal("Back to Waits · PROD-A (Alt+Left)", shell.TopBar.BackToolTip);

        UiThread.Wait(shell.GoAsync(back: true));
        Assert.Equal(_a.Id, shell.ActiveConnectionId);
        Assert.Equal(new Route("Waits", ConnectionId: _a.Id), shell.Current);
    });

    [Fact]
    public void TheSidebarsServerMenu_OpensTheSamePageOnAnotherServer_AsTheBreadcrumbsDoes() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Waits", _a.Id));
        Assert.Equal(shell.Servers, shell.Sidebar.Servers);

        shell.Sidebar.SwitchServer(_b.Id);
        UiThread.WaitUntil(() => shell.ActiveConnectionId == _b.Id && shell.Current?.ConnectionId == _b.Id);
        Assert.Equal("Waits", shell.Current!.Tag);
        Assert.Equal(_b.Id, shell.Sidebar.Server!.Settings.Id);
    });

    [Fact]
    public void TheRecentRow_IsTheOpenServersLastScreens_OtherThanTheOneOnShow() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Processes", _a.Id));
        Assert.Empty(shell.Sidebar.Recent);

        UiThread.Wait(shell.OpenPageAsync("Waits", _a.Id));
        UiThread.Wait(shell.OpenPageAsync("Memory", _a.Id));
        UiThread.Wait(shell.OpenPageAsync("Backups", _a.Id));
        UiThread.Wait(shell.OpenPageAsync("IndexHealth", _a.Id));
        Assert.Equal(["Backups", "Memory", "Waits"], shell.Sidebar.Recent);

        // Code review: only screens the server still has, as the quick switcher lists them. PROD-A
        // turns out to be an Azure SQL Database on its next switch: no Backups chip.
        _repositories.Azure.Add("prod-a");
        UiThread.Wait(shell.OpenPageAsync("Processes", _b.Id));
        UiThread.Wait(shell.OpenPageAsync("Waits", _a.Id));
        Assert.Contains("Backups", shell.Sidebar.Unavailable.Keys);
        Assert.Equal(["IndexHealth", "Memory", "Processes"], shell.Sidebar.Recent);
        _repositories.Azure.Remove("prod-a");

        // Another server's workspace has its own; a page about every server has none.
        UiThread.Wait(shell.OpenPageAsync("TempDb", _b.Id));
        Assert.Equal(["Processes"], shell.Sidebar.Recent);
        UiThread.Wait(shell.OpenPageAsync("Alerts"));
        Assert.Empty(shell.Sidebar.Recent);
    });

    // ── Back and Forward ─────────────────────────────────────────────────

    [Fact]
    public void BackAndForward_GoThroughTheVisits_AndSayWhereTheyGo() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        UiThread.Wait(shell.OpenPageAsync("Waits"));
        Assert.Equal("Processes · PROD-A", shell.TopBar.BackTo);
        Assert.Null(shell.TopBar.ForwardTo);
        Assert.False(shell.TopBar.ForwardCommand.CanExecute(null));

        UiThread.Wait(shell.GoAsync(back: true));
        Assert.Equal("Processes", shell.Current!.Tag);
        Assert.Equal("All servers", shell.TopBar.BackTo);
        Assert.Equal("Waits · PROD-A", shell.TopBar.ForwardTo);

        UiThread.Wait(shell.GoAsync(back: true));
        Assert.Equal("Home", shell.Current!.Tag);
        Assert.Null(shell.TopBar.BackTo);
        Assert.False(shell.TopBar.BackCommand.CanExecute(null));

        // The top bar's Forward goes the same way.
        shell.TopBar.ForwardCommand.Execute(null);
        UiThread.WaitUntil(() => shell.Current?.Tag == "Processes");
        Assert.True(shell.TopBar.BackCommand.CanExecute(null));
    });

    [Fact]
    public void ALinkToTableStatistics_OpensAfresh_OnTheSameConnection_AndBackPutsItBack() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        var link = new FocusFilter(FocusKind.Table, Table: new Engine.TableStatistics.TableStatisticsTarget("Sales", "dbo", "Orders"));

        UiThread.Wait(shell.OpenLinkAsync("TableStats", link, "Stale Statistics"));
        Assert.Equal(_a.Id, shell.ActiveServer);
        Page.Kept = "another table";

        UiThread.Wait(shell.OpenPageAsync("Waits"));
        _host.Calls.Clear();
        UiThread.Wait(shell.OpenLinkAsync("TableStats", link, "Stale Statistics"));

        Assert.Null(Page.Restored);
        Assert.Contains("Forget TableStats", _host.Calls);
        Assert.Equal(_a.Id, shell.ActiveServer);
        Assert.Equal(link, _host.Focus[^1]?.Filter);

        Page.Kept = "where it was left";
        UiThread.Wait(shell.OpenPageAsync("Waits"));
        UiThread.Wait(shell.GoAsync(back: true));
        Assert.Equal("where it was left", Page.Restored);
    });

    [Fact]
    public void LeavingAPage_KeepsHowItWasLookedAt_AndOpeningItAgainPutsItBack() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        Page.Kept = "the Waiting tab";
        _host.Calls.Clear();

        UiThread.Wait(shell.OpenPageAsync("Waits"));
        Assert.Equal("Keep Processes", _host.Calls[0]);

        UiThread.Wait(shell.GoAsync(back: true));
        Assert.Equal("the Waiting tab", Page.Restored);
        Assert.Equal(["Restore Processes", "Scroll Processes"], _host.Calls.TakeLast(2));
    });

    // ── The server's edition (#141) ──────────────────────────────────────

    [Fact]
    public void APageAzureSqlDatabaseHasNot_OpensTheServersOverview_AndItsButtonSaysWhy() => OnDispatcher.Run(() =>
    {
        _repositories.Azure.Add("prod-b");
        var shell = Started(_a, _b);
        Assert.Empty(shell.Sidebar.Unavailable);

        UiThread.Wait(shell.OpenPageAsync("AgentJobs", _b.Id));

        Assert.Equal(Workspace.Overview(_b.Id), shell.Current);
        Assert.Equal(ShellViewModel.PagesAzureSqlLacks.Keys.Order(), shell.Sidebar.Unavailable.Keys.Order());
        Assert.StartsWith("Not available on Azure SQL Database, which has no SQL Server Agent", shell.Sidebar.Unavailable["AgentJobs"], StringComparison.Ordinal);

        // Back on PROD-A, which has them all.
        UiThread.Wait(shell.OpenPageAsync("AgentJobs", _a.Id));
        Assert.Equal("AgentJobs", shell.Current!.Tag);
        Assert.Empty(shell.Sidebar.Unavailable);
    });

    // Code review: a new empty set on every navigation made the sidebar restyle its buttons each time.
    [Fact]
    public void TheSidebarHearsOfThePagesAServerLacks_OnlyWhenThatChanges() => OnDispatcher.Run(() =>
    {
        _repositories.Azure.Add("prod-b");
        var shell = Started(_a, _b);
        var raised = 0;
        shell.Sidebar.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(SidebarViewModel.Unavailable) ? 1 : 0;

        UiThread.Wait(shell.OpenPageAsync("Processes", _a.Id));
        UiThread.Wait(shell.OpenPageAsync("Waits", _a.Id));
        Assert.Equal(0, raised);

        UiThread.Wait(shell.OpenPageAsync("Waits", _b.Id));
        UiThread.Wait(shell.OpenPageAsync("Processes", _b.Id));
        Assert.Equal(1, raised);
    });

    // Code review: the constructor built a repository Start threw away, and one that Shutdown would
    // have stopped a trace on, waiting up to 20 s, had the shell never started.
    [Fact]
    public void BeforeAWindowAttachesAndStartsIt_TheShellReadsNothing_AndShutsDownWithout() => OnDispatcher.Run(() =>
    {
        Directory.CreateDirectory(_dir);
        _settings = new ConnectionSettingsService(_dir);
        var monitoring = new MonitoringManager(new HistoryWriter(Path.Combine(_dir, "history.db"), (_, _) => { }),
                                               (_, _) => new FakeRepository { Unreachable = true });
        var shell = new ShellViewModel(new PageFactory(this), _dialogs, _settings, monitoring,
                                       new ChatNotificationService(new HttpWebhookSender(), "DBA-PC01", _ => { }),
                                       _repositories, new CollectorLink(new FakeCollectorControl(_dir), _settings, _ui, TimeProvider.System),
                                       new DirectWatchStarter(monitoring), _ui, _time, new RefreshScheduler(_time, _ui));

        Assert.False(shell.IsAttached);
        Assert.Throws<InvalidOperationException>(() => shell.Repo);
        shell.Shutdown(Engine.Monitoring.WatchStop.AppExit);
        Assert.Empty(_repositories.Created);

        shell.Attach(_host);
        Assert.True(shell.IsAttached);
    });

    // ── The collector service ────────────────────────────────────────────

    // Code review: it was given only when a snooze changed, so one set before the service watched
    // the server, or while the app was closed, never reached it.
    [Fact]
    public void AServiceThatWatchesAServer_IsGivenItsSnoozes_WithoutOneChanging() => OnDispatcher.Run(() =>
    {
        var folder = Path.Combine(_dir, "collector");
        Directory.CreateDirectory(folder);
        _collector = new FakeCollectorControl(folder) { State = CollectorServiceState.Running };
        var service = new CollectorSettings();
        service.Servers.Add(new CollectorServer { Id = _a.Id, Server = _a.Server, Database = "Sales", Name = _a.Name });
        _collector.Save(service);
        using (var history = new HistoryStore(CollectorPaths.HistoryFile(folder)))
        {
            history.Open();
            history.Write([new HealthScoreRecord(new HistoryConnection(_a.Id, _a.Name, _a.Server, "Sales"), DateTime.UtcNow.AddMinutes(-1), 81, true)]);
        }
        var saved = new ConnectionSettingsService(_dir);
        saved.Upsert(_a);
        saved.Snooze(new AlertSnooze(Guid.NewGuid(), _a.Id, HealthIndicator.Cpu, null, null, false, DateTime.UtcNow), ActivitySources.AlertsPage);

        Started(_a);
        UiThread.WaitUntil(() => _collector.Read().Settings.QuietAlerts.Snoozes.Count > 0);

        Assert.Equal(_a.Id, Assert.Single(_collector.Read().Settings.QuietAlerts.Snoozes).ConnectionId);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    });

    // ── Closing with an SP Trace running (#288) ──────────────────────────

    // What dropping the trace's session does on PROD-A; how often it was asked.
    private int _drops;

    private ShellViewModel StartedWithDrop(Func<Task<TraceSessionStatus>> drop)
    {
        _repositories.Setup = (_, repo) => repo.StopTraceAsync = () => { Interlocked.Increment(ref _drops); return drop(); };
        return Started(_a);
    }

    private static Task<TraceSessionStatus> Dropped => Task.FromResult(TraceSessionStatus.Stopped("trace"));

    [Fact]
    public void Closing_WithNoTrace_OrAServerThatAnswersAtOnce_WaitsForNothing() => OnDispatcher.Run(() =>
    {
        var shell = StartedWithDrop(() => Dropped);
        shell.TraceStopUnsaid = TimeSpan.FromSeconds(30);   // however busy the PC running the tests
        var title = shell.Title;

        var stopping = shell.StopTraceForExitAsync();

        Assert.True(stopping.IsCompletedSuccessfully);
        Assert.Equal(string.Empty, shell.TopBar.Message);
        Assert.Equal(title, shell.Title);
        shell.Shutdown(Engine.Monitoring.WatchStop.AppExit);
        _shell = null;   // Dispose doesn't close it again
        Assert.Equal(1, _drops);
    });

    [Fact]
    public void Closing_WhileTheServerIsSlow_SaysSoWithinASecond_AndCompletesOnceTheSessionIsDropped() => OnDispatcher.Run(() =>
    {
        var dropped = new TaskCompletionSource<TraceSessionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shell = StartedWithDrop(() => dropped.Task);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var stopping = shell.StopTraceForExitAsync();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{clock.Elapsed}");
        Assert.False(stopping.IsCompleted);
        Assert.Equal("Stopping the SP Trace on PROD-A, then SqlVitals closes…", shell.TopBar.Message);
        Assert.False(shell.TopBar.MessageIsError);
        Assert.Equal("SqlVitals: stopping the SP Trace…", shell.Title);
        Assert.Same(stopping, shell.StopTraceForExitAsync());   // closing again while it waits

        _time.Advance(TimeSpan.FromSeconds(8));                 // several seconds to connect
        Assert.False(stopping.IsCompleted);
        dropped.SetResult(TraceSessionStatus.Stopped("trace"));
        UiThread.Wait(stopping);
        Assert.Equal(1, _drops);
    });

    [Fact]
    public void Closing_WhenTheDropFails_ClosesAnyway() => OnDispatcher.Run(() =>
    {
        var shell = StartedWithDrop(() => Task.FromException<TraceSessionStatus>(new InvalidOperationException("No server.")));
        shell.TraceStopUnsaid = TimeSpan.FromSeconds(30);

        Assert.True(shell.StopTraceForExitAsync().IsCompletedSuccessfully);
        shell.Shutdown(Engine.Monitoring.WatchStop.AppExit);
        _shell = null;   // Dispose doesn't close it again
        Assert.Equal(1, _drops);
    });

    [Fact]
    public void Closing_WhenTheDropNeverEnds_ClosesAfterTwentySeconds() => OnDispatcher.Run(() =>
    {
        var shell = StartedWithDrop(() => new TaskCompletionSource<TraceSessionStatus>().Task);

        var stopping = shell.StopTraceForExitAsync();
        _time.Advance(ShellViewModel.TraceStopTime - TimeSpan.FromSeconds(1));
        Assert.False(stopping.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        UiThread.Wait(stopping);

        Assert.True(stopping.IsCompletedSuccessfully);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        shell.Shutdown(Engine.Monitoring.WatchStop.AppExit);
        _shell = null;   // Dispose doesn't close it again
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"waited again: {clock.Elapsed}");
    });

    [Fact]
    public void WindowsSigningOut_IsNotHeldUp_ByADropThatNeverEnds() => OnDispatcher.Run(() =>
    {
        var shell = StartedWithDrop(() => new TaskCompletionSource<TraceSessionStatus>().Task);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        shell.Shutdown(Engine.Monitoring.WatchStop.WindowsSignOut);   // Windows doesn't let the window wait first
        _shell = null;   // Dispose doesn't close it again

        Assert.Equal(1, _drops);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4));
    });

    [Fact]
    public void Closing_WaitsForTheDropOnTheServerLeftToo() => OnDispatcher.Run(() =>
    {
        var dropped = new TaskCompletionSource<TraceSessionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _repositories.Setup = (server, repo) => repo.StopTraceAsync = () => server == "prod-a" ? dropped.Task : Dropped;
        var shell = Started(_a, _b);
        UiThread.Wait(shell.SwitchToAsync(_b.Id, "test"));

        var stopping = shell.StopTraceForExitAsync();
        Assert.False(stopping.IsCompleted);
        dropped.SetResult(TraceSessionStatus.Stopped("trace"));
        UiThread.Wait(stopping);
    });

    [Fact]
    public void Connecting_DropsWhatWasLeftOnTheServer_OnEachServerOpened() => OnDispatcher.Run(() =>
    {
        var looked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _repositories.Setup = (server, repo) => repo.DropLeftoverTracesAsync = () =>
        {
            looked.Enqueue(server);
            return server == "prod-a" ? Task.FromException<int>(new InvalidOperationException("Not allowed.")) : Task.FromResult(1);
        };

        var shell = Started(_a, _b);
        Assert.True(SpinWait.SpinUntil(() => looked.Count == 1, TimeSpan.FromSeconds(5)));
        UiThread.Wait(shell.SwitchToAsync(_b.Id, "test"));
        Assert.True(SpinWait.SpinUntil(() => looked.Count == 2, TimeSpan.FromSeconds(5)));

        Assert.Equal(["prod-a", "prod-b"], looked);
        Assert.Equal(string.Empty, shell.TopBar.Message);   // one that may not is a line in the log
        Assert.Empty(_dialogs.Shown);
    });

    // Code review: with the server unreachable as SqlVitals opened, nothing looked again.
    [Fact]
    public void Connecting_ThatFailsAtFirst_LooksForLeftoversOnceAPageHasRead() => OnDispatcher.Run(() =>
    {
        var looked = 0;
        var up = false;
        var down = new InvalidOperationException("No server.");
        _repositories.Setup = (_, repo) =>
        {
            repo.IsAzureSqlDatabaseAsync = () => Task.FromException<bool>(down);
            repo.DropLeftoverTracesAsync = () =>
            {
                var answers = up;
                Interlocked.Increment(ref looked);
                return answers ? Task.FromResult(1) : Task.FromException<int>(down);
            };
        };

        // The page opened has read, so it is tried, and fails.
        var shell = Started(_a);
        UiThread.WaitUntil(() => looked >= 1);
        var failed = looked;
        up = true;
        UiThread.WaitUntil(() => { shell.ShowRead(Page, PageRead.Timed); return looked > failed; });

        // Done: later reads don't ask again.
        var done = looked;
        for (var i = 0; i < 20; i++)
        {
            shell.ShowRead(Page, PageRead.Timed);
            UiThread.Wait(Task.Delay(5));
        }
        Assert.Equal(done, looked);
    });

    // ── What the page on screen reports ──────────────────────────────────

    [Fact]
    public void OnlyThePageOnScreen_OwnsTheTopBar_AndOnlyItsFirstLoadFailingAsksAboutIt() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        var left = Page;
        UiThread.Wait(shell.OpenPageAsync("Waits"));

        shell.ShowError(left, Failure("boom"), PageRead.Load);
        Assert.Equal(string.Empty, shell.TopBar.Message);
        Assert.Empty(_dialogs.Shown);

        shell.ShowError(Page, Failure("Timeout expired"), PageRead.Timed);
        Assert.True(shell.TopBar.MessageIsError);
        Assert.Contains("Timeout expired", shell.TopBar.Message, StringComparison.Ordinal);
        Assert.Empty(_dialogs.Shown);

        shell.ShowError(Page, Failure("Login failed"), PageRead.Load);
        Assert.StartsWith("Warn: Data Error: Error tag:", Assert.Single(_dialogs.Shown), StringComparison.Ordinal);

        // A timed read that works keeps nothing of the error.
        shell.ShowRead(Page, PageRead.Timed);
        Assert.Equal(string.Empty, shell.TopBar.Message);
    });

    [Fact]
    public void Refresh_ReadsThePageAgain_AndIsOffWhileItReads() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        var page = Page;
        page.Gate = new TaskCompletionSource();

        shell.TopBar.RefreshCommand.Execute(null);
        Assert.False(shell.TopBar.CanRefresh);
        // The loading bar says it is refreshing (#117), once it has taken long enough to say.
        Assert.Equal(string.Empty, shell.TopBar.Message);
        Assert.False(shell.LoadingBar.IsShown);
        Step(LoadingIndicator.ShowAfter);
        Assert.True(shell.LoadingBar.IsShown);
        Assert.Equal("Refreshing Processes…", shell.LoadingBar.Text);
        Assert.True(shell.LoadingBar.CanStop);
        Assert.True(shell.LoadingBar.DimsPage);

        page.Gate.SetResult();
        UiThread.WaitUntil(() => shell.TopBar.CanRefresh);
        Assert.Equal(2, page.Loads);
        Assert.Equal(string.Empty, shell.TopBar.Message);
        Assert.Equal(PageKind.Snapshot, shell.TopBar.Freshness!.Kind);
        Assert.NotNull(shell.TopBar.Freshness.Taken);
        Assert.Equal("Processes loaded", shell.LoadingBar.Announcement);
        // Shown, it stays its shortest time, without Stop, and the new rows aren't dimmed.
        Assert.False(shell.LoadingBar.CanStop);
        Assert.False(shell.LoadingBar.DimsPage);
        Step(LoadingIndicator.ShownAtLeast);
        Assert.False(shell.LoadingBar.IsShown);
    });

    // ── The loading bar (#117) ───────────────────────────────────────────

    [Fact]
    public void AnotherPageOpened_DuringASlowLoad_TakesTheBar_AndTheOldLoadEndingChangesNothing() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        _gate = new TaskCompletionSource();
        var opening = shell.OpenPageAsync("Backups");
        Step(TimeSpan.FromSeconds(4));
        Assert.Equal("Loading Backups… 4 s", shell.LoadingBar.Text);
        Assert.Equal("Loading Backups", shell.LoadingBar.Announcement);
        var backups = Page;

        _gate = null;
        UiThread.Wait(shell.OpenPageAsync("Waits"));
        UiThread.Wait(opening);
        // Backups was cancelled and its bar went at once; Waits read straight away and showed none.
        Assert.True(backups.Cancelled);
        Assert.False(shell.LoadingBar.IsShown);

        var waits = Page;
        waits.Gate = new TaskCompletionSource();
        var refreshing = waits.RefreshAsync();
        Step(LoadingIndicator.ShowAfter);
        Assert.Equal("Refreshing Waits…", shell.LoadingBar.Text);
        // A late report from the page left doesn't touch it.
        shell.ShowRead(backups, PageRead.Load);
        Assert.Equal("Refreshing Waits…", shell.LoadingBar.Text);
        waits.Gate.SetResult();
        UiThread.Wait(refreshing);
    });

    [Fact]
    public void After10Seconds_TheBarSaysWhenEachQueryGivesUp_FromTheSettings() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        _gate = new TaskCompletionSource();
        var opening = shell.OpenPageAsync("Backups");

        Step(TimeSpan.FromSeconds(12));
        Assert.Equal("Loading Backups… 12 s · each query gives up after 30 s (Settings → Command timeout)", shell.LoadingBar.Text);
        _gate.SetResult();
        UiThread.Wait(opening);
    });

    [Fact]
    public void Stop_CancelsTheRead_KeepsThePage_SaysSo_AndPausesALivePage() => OnDispatcher.Run(() =>
    {
        _host.Context = new FakePageContext { Kind = PageKind.Live, CanPause = true };
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        var page = Page;
        page.Gate = new TaskCompletionSource();

        var refreshing = page.RefreshAsync();
        Step(TimeSpan.FromSeconds(14));
        shell.LoadingBar.StopCommand.Execute(null);
        UiThread.Wait(refreshing);

        Assert.True(page.Cancelled);
        Assert.Same(page, shell.CurrentPage);
        Assert.Equal("Stopped after 14 s. Refresh to read again.", shell.TopBar.Message);
        Assert.False(shell.TopBar.MessageIsError);
        Assert.Empty(_dialogs.Shown);
        Assert.True(_host.Context.IsPaused);
        Assert.True(shell.TopBar.IsPaused);
        Assert.Equal(PageLoadState.Ready, page.LoadState);
    });

    // Code review: Stop on a part of the page paused the whole live page.
    [Fact]
    public void Stop_OnAPartReadOnItsOwn_StopsOnlyThat_AndTheLivePageCarriesOn() => OnDispatcher.Run(() =>
    {
        _host.Context = new FakePageContext { Kind = PageKind.Live, CanPause = true };
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("Processes"));
        var stopped = 0;
        using var part = Page.Part("Reading the queries waiting on Lock", () => stopped++);

        Step(2);
        Assert.Equal("Reading the queries waiting on Lock…", shell.LoadingBar.Text);
        shell.LoadingBar.StopCommand.Execute(null);
        part.Dispose();

        Assert.Equal(1, stopped);
        Assert.Equal("Stopped after 2 s. Refresh to read again.", shell.TopBar.Message);
        Assert.False(_host.Context.IsPaused);
    });

    [Fact]
    public void ConnectingWithEntraMfa_AsksForTheSignIn_WithoutALimit() => OnDispatcher.Run(() =>
    {
        var mfa = Conn("prod-c", "PROD-C");
        mfa.Authentication = SqlAuthMode.EntraMfa;
        mfa.UserName = "dba@example.com";
        var shell = Started(_a, mfa);
        _repositories.EditionGate = new TaskCompletionSource();

        var opening = shell.OpenPageAsync("Processes", mfa.Id);
        Step(12);
        Assert.Equal("Connecting to PROD-C… 12 s · complete the Microsoft sign-in if prompted", shell.LoadingBar.Text);

        _repositories.EditionGate.SetResult();
        UiThread.Wait(opening);
    });

    [Fact]
    public void SwitchingServer_SaysItIsConnecting_UntilTheServerAnswers() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        _repositories.EditionGate = new TaskCompletionSource();

        var opening = shell.OpenPageAsync("Processes", _b.Id);
        Step(TimeSpan.FromSeconds(11));
        Assert.Equal("Connecting to PROD-B… 11 s · gives up after 30 s", shell.LoadingBar.Text);
        Assert.False(shell.LoadingBar.CanStop);

        _repositories.EditionGate.SetResult();
        UiThread.Wait(opening);
        Assert.Equal("Processes", shell.Current!.Tag);
        Assert.False(shell.LoadingBar.IsShown);
    });

    [Fact]
    public void Pause_IsTheLivePagesOwn() => OnDispatcher.Run(() =>
    {
        _host.Context = new FakePageContext { Kind = PageKind.Live, CanPause = true };
        var shell = Started(_a);
        UiThread.Wait(shell.OpenPageAsync("LiveMetrics"));
        Assert.True(shell.TopBar.ShowsPause);

        shell.TopBar.PauseCommand.Execute(null);

        Assert.True(_host.Context.IsPaused);
        Assert.True(shell.TopBar.IsPaused);
        Assert.True(shell.TopBar.ShowsRefresh);
    });

    // ── Focus mode and the sidebar ───────────────────────────────────────

    [Fact]
    public void FocusMode_HidesTheSidebar_AndPinningItFromTheSlidInMenuEndsIt() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);

        shell.TopBar.ToggleFocusCommand.Execute(null);
        Assert.True(shell.InFocus);
        Assert.True(shell.TopBar.InFocus);
        Assert.Equal(SidebarMode.Hidden, shell.Sidebar.Shown);
        Assert.Equal("Show the menu", shell.TopBar.SidebarName);

        shell.Sidebar.Cycle();   // Ctrl+B: over the page
        Assert.True(shell.Sidebar.IsSlidOver);
        Assert.Equal("Close the menu", shell.TopBar.SidebarName);

        shell.Sidebar.Choose(SidebarMode.Pinned);
        Assert.False(shell.InFocus);
        Assert.Equal(SidebarMode.Pinned, shell.Sidebar.Shown);
        Assert.Equal(SidebarMode.Pinned, _settings.Load().SidebarMode);
    });

    [Fact]
    public void TheSidebarsCycle_IsSaved_AndTheMenuButtonSaysWhatComesNext() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        Assert.Equal("Collapse the menu", shell.TopBar.SidebarName);

        shell.TopBar.ToggleSidebarCommand.Execute(null);
        Assert.Equal(SidebarMode.Collapsed, _settings.Load().SidebarMode);
        Assert.Equal("Hide the menu", shell.TopBar.SidebarName);

        shell.TopBar.ToggleSidebarCommand.Execute(null);
        Assert.Equal(SidebarMode.Hidden, _settings.Load().SidebarMode);
        // Hidden, ☰ slides it in over the page rather than pinning it.
        shell.TopBar.ToggleSidebarCommand.Execute(null);
        Assert.True(shell.Sidebar.IsSlidOver);
        Assert.True(shell.Sidebar.SlideByKeyboard);
        Assert.Equal(SidebarMode.Hidden, _settings.Load().SidebarMode);
    });

    [Fact]
    public void ThePagesInTheSidebar_OpenOnTheServerWhoseWorkspaceIsOpen() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Overview", _b.Id));

        shell.Sidebar.OpenPage("Deadlocks");

        UiThread.WaitUntil(() => shell.Current?.Tag == "Deadlocks");
        Assert.Equal(_b.Id, shell.Current!.ConnectionId);
        Assert.Equal(_b.Id, shell.ActiveConnectionId);
    });

    // ── The quick switcher (#144) ────────────────────────────────────────

    [Fact]
    public void TheQuickSwitcher_FindsTheOpenServersPages_AndOpensThePickedOne() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a, _b);
        UiThread.Wait(shell.OpenPageAsync("Processes", _a.Id));
        var opening = 0;
        var intoPage = 0;
        shell.SwitcherOpening        += () => opening++;
        shell.FocusIntoPageRequested += () => intoPage++;

        shell.TopBar.JumpCommand.Execute(null);
        Assert.True(shell.Switcher.IsOpen);
        Assert.Equal(1, opening);
        // Inside a server's workspace with another saved: a server's name keeps the page.
        Assert.True(shell.Switcher.KeepsPage);

        shell.Switcher.Query = "tempdb";
        Assert.Equal("TempDB", shell.Switcher.Selected!.Text);
        Assert.True(shell.Switcher.Pick(shell.Switcher.Selected, intoPage: true));

        UiThread.WaitUntil(() => shell.Current?.Tag == "TempDb");
        Assert.False(shell.Switcher.IsOpen);
        Assert.Equal(_a.Id, shell.Current!.ConnectionId);
        Assert.Equal(1, intoPage);
        Assert.Equal("Processes · PROD-A", shell.TopBar.BackTo);
    });

    // ── The first page ───────────────────────────────────────────────────

    [Fact]
    public void WithNothingSaved_TheFirstPageIsTheFirstRunFlow() => OnDispatcher.Run(() =>
    {
        var shell = Started();

        Assert.Equal("Settings", shell.Current!.Tag);
        Assert.Equal(SettingsLocation.FirstRunFlow, _pages.Made[^1].Route.Settings);
    });

    [Fact]
    public void TheNavigator_OpensPagesThroughTheShell_AndAnUnknownTagIsABug() => OnDispatcher.Run(() =>
    {
        var shell = Started(_a);
        var navigator = new ShellNavigator(() => shell);

        UiThread.Wait(navigator.GoToAsync("Processes"));
        Assert.Equal("Processes", shell.Current!.Tag);
        UiThread.Wait(navigator.BackAsync());
        Assert.Equal("Overview", shell.Current!.Tag);

        Assert.Throws<ArgumentException>(() => { _ = navigator.GoToAsync("NoSuchPage"); });
        // Without a window, nothing happens.
        UiThread.Wait(new ShellNavigator(() => null).GoToAsync("Processes"));
    });

    // ── Fakes ────────────────────────────────────────────────────────────

    private static WaitStatsException Failure(string message) =>
        new("ProcessRepository", "GetProcessesAsync", new InvalidOperationException(message));

    /// <summary>A page's view model that counts its loads, keeps what it is told to, and can be held.</summary>
    private sealed class StubPage : PageViewModel
    {
        public int Loads;
        public object? Kept, Restored;
        public TaskCompletionSource? Gate;
        public bool Cancelled;

        protected override async Task LoadAsync(CancellationToken cancel)
        {
            Loads++;
            if (Gate is not { } gate)
                return;
            try
            {
                await gate.Task.WaitAsync(cancel);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }

        /// <summary>A part of the page read on its own, as Query Store's tabs are.</summary>
        public IReading Part(string doing, Action stop) => ShowReading(doing, doing + " read", stop);

        public override object? SaveState() => Kept;

        public override void RestoreState(object state) => Restored = state;
    }

    /// <summary>
    /// Makes a stub view model for every tag, reporting to the shell as the app's do. The shell never
    /// touches the view, so no page is made.
    /// </summary>
    private sealed class PageFactory(ShellViewModelTests test) : IPageFactory
    {
        public List<PageArgs> Made { get; } = [];

        public IReadOnlyCollection<string> Tags => [.. PageCatalog.Types.Keys];

        public PageInstance Create(string tag, PageArgs args)
        {
            Made.Add(args);
            var model = new StubPage { Gate = test._gate };
            model.Connect(tag, new WpfShellStatus(() => test._shell, NullLogger<WpfShellStatus>.Instance),
                          new RefreshScheduler(TimeProvider.System, test._ui));
            return new PageInstance(null!, model);
        }
    }

    /// <summary>A repository per server; the servers named in <see cref="Azure"/> are Azure SQL Databases.</summary>
    private sealed class Repositories : IRepositoryFactory
    {
        public HashSet<string> Azure { get; } = [];

        /// <summary>What the edition check waits for, as connecting to a slow server would; null answers at once.</summary>
        public TaskCompletionSource? EditionGate { get; set; }

        /// <summary>Set on each repository made, with its server's name (#288).</summary>
        public Action<string, FakeRepository>? Setup { get; set; }

        /// <summary>The connection string of each repository made, in order.</summary>
        public List<string> Created { get; } = [];

        public SqlTarget TargetFor(ConnectionSettings? connection, int commandTimeoutSeconds) =>
            new(connection is null ? string.Empty : $"Server={connection.Server}");

        public IWaitStatsRepository Create(SqlTarget target)
        {
            Created.Add(target.ConnectionString);
            var server = target.ConnectionString.Replace("Server=", string.Empty, StringComparison.Ordinal);
            var repo = new FakeRepository
            {
                IsAzureSqlDatabaseAsync = async () =>
                {
                    if (EditionGate is { } gate)
                        await gate.Task;
                    return Azure.Contains(server);
                },
                StopTraceAsync          = () => Task.FromResult(TraceSessionStatus.Stopped("trace")),
                DropLeftoverTracesAsync = () => Task.FromResult(0),
            };
            Setup?.Invoke(server, repo);
            return repo;
        }
    }
}
