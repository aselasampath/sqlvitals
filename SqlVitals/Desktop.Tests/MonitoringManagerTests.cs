using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// What MonitoringManager sends to a server (#115): with Start monitoring automatically off,
/// nothing, however the app starts or switches; with Start, exactly the connection started.
/// </summary>
public sealed class MonitoringManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));

    // Every repository call any session made, by connection and method name.
    private readonly ConcurrentQueue<(string Server, string Method)> _calls = new();

    private string HistoryPath => Path.Combine(_dir, "history.db");

    private MonitoringManager Create() =>
        new(new HistoryWriter(HistoryPath, (_, _) => { }),
            (conn, _) => Counting(conn.Server, _calls));

    private static ConnectionStore Store(bool automatic, params ConnectionSettings[] connections) => new()
    {
        StartMonitoringAutomatically = automatic,
        Connections                  = connections.ToList(),
        ActiveConnectionId           = connections.FirstOrDefault()?.Id,
    };

    private static ConnectionSettings Conn(string server, bool background = false) => new()
    {
        Server              = server,
        Authentication      = SqlAuthMode.Windows,
        MonitorInBackground = background,
    };

    private IEnumerable<string> CallsTo(string method) => _calls.Where(c => c.Method == method).Select(c => c.Server);

    // Runs the dispatcher long enough for the sessions' 1-second timers to fire.
    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (_, _) => frame.Continue = false,
                                        Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    // Runs the dispatcher until something happened, or fails after a while. The samples come from
    // the thread pool since #171, so a fixed wait would be too short when the machine is busy.
    private static void PumpUntil(Func<bool> happened)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!happened())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for monitoring.");
            Pump(TimeSpan.FromMilliseconds(50));
        }
    }

    [Fact]
    public void Off_StartingAndSwitching_SendNothingToAnyServer()
    {
        var a = Conn("sqlA", background: true);
        var b = Conn("sqlB", background: true);
        var store = Store(false, a, b);

        using (var monitoring = Create())
        {
            monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
            store.ActiveConnectionId = b.Id;                          // switch to B
            monitoring.Sync(store, ActivitySources.ConnectionSelector);
            Pump(TimeSpan.FromSeconds(2.5));

            Assert.Equal(0, monitoring.MonitoredCount);
            Assert.Null(monitoring.Get(a.Id));
            Assert.Null(monitoring.Get(b.Id));
        }

        Assert.Empty(CallsTo(nameof(IWaitStatsRepository.GetLiveMetricsAsync)));
        Assert.Empty(CallsTo(nameof(IWaitStatsRepository.GetHistoryDetailAsync)));
        Assert.Empty(CallsTo(nameof(IWaitStatsRepository.GetProcessesAsync)));
        Assert.Empty(_calls);
    }

    [Fact]
    public void Off_ThenStartOnABackgroundConnection_MonitorsOnlyThatOne()
    {
        var active     = Conn("sqlActive");
        var background = Conn("sqlBackground", background: true);

        using (var monitoring = Create())
        {
            monitoring.Sync(Store(false, active, background), ActivitySources.AutomaticAtStartup);
            monitoring.Start(background.Id, ActivitySources.ConnectionSelector);
            PumpUntil(() => CallsTo(nameof(IWaitStatsRepository.GetLiveMetricsAsync)).Contains("sqlBackground"));

            Assert.True(monitoring.IsMonitoring(background.Id));
            Assert.False(monitoring.IsMonitoring(active.Id));
        }

        Assert.Contains("sqlBackground", CallsTo(nameof(IWaitStatsRepository.GetLiveMetricsAsync)));
        Assert.DoesNotContain("sqlActive", _calls.Select(c => c.Server));
    }

    [Fact]
    public void On_MonitorsTheActiveAndBackgroundOnes_AndStopEndsIt()
    {
        var active     = Conn("sqlActive");
        var background = Conn("sqlBackground", background: true);
        var other      = Conn("sqlOther");

        using var monitoring = Create();
        monitoring.Sync(Store(true, active, background, other), ActivitySources.AutomaticAtStartup);

        Assert.Equal(2, monitoring.MonitoredCount);
        Assert.False(monitoring.IsMonitoring(other.Id));

        monitoring.Stop(active.Id, ActivitySources.LiveMetrics);

        Assert.False(monitoring.IsMonitoring(active.Id));
        Assert.StartsWith("Stopped by you at", monitoring.NotMonitoredReason(active.Id));
        Assert.Equal(1, monitoring.MonitoredCount);
    }

    [Fact]
    public void TurningTheSettingOff_StopsEverything_AndOnStartsThemAgain()
    {
        var active = Conn("sqlActive");
        var other  = Conn("sqlOther");
        var store  = Store(true, active, other);

        using var monitoring = Create();
        monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
        monitoring.Start(other.Id, ActivitySources.ConnectionSelector);
        Assert.Equal(2, monitoring.MonitoredCount);

        store.StartMonitoringAutomatically = false;
        monitoring.Sync(store, ActivitySources.Settings);
        Assert.Equal(0, monitoring.MonitoredCount);   // the one started by hand too

        store.StartMonitoringAutomatically = true;
        monitoring.Sync(store, ActivitySources.Settings);
        Assert.True(monitoring.IsMonitoring(active.Id));
        Assert.False(monitoring.IsMonitoring(other.Id));
    }

    [Fact]
    public void StartAllAndStopAll_ActOnTheActiveAndBackgroundConnections()
    {
        var active     = Conn("sqlActive");
        var background = Conn("sqlBackground", background: true);
        var other      = Conn("sqlOther");

        using var monitoring = Create();
        monitoring.Sync(Store(false, active, background, other), ActivitySources.AutomaticAtStartup);

        monitoring.StartAll(ActivitySources.TrayMenu);
        Assert.True(monitoring.IsMonitoring(active.Id));
        Assert.True(monitoring.IsMonitoring(background.Id));
        Assert.False(monitoring.IsMonitoring(other.Id));

        monitoring.StopAll(ActivitySources.TrayMenu);
        Assert.Equal(0, monitoring.MonitoredCount);
    }

    [Fact]
    public void AConnectionWithoutItsPassword_CantBeStarted()
    {
        var conn = new ConnectionSettings { Server = "sqlA", UserName = "monitor" };   // SQL login, no password

        using var monitoring = Create();
        monitoring.Sync(Store(false, conn), ActivitySources.AutomaticAtStartup);
        monitoring.Start(conn.Id, ActivitySources.ConnectionSelector);

        Assert.False(monitoring.CanStart(conn.Id));
        Assert.False(monitoring.IsMonitoring(conn.Id));
        Assert.Contains("password isn't saved", monitoring.NotMonitoredReason(conn.Id));
    }

    [Fact]
    public void StartsAndStops_AreLoggedWithTheirSource_BetweenAppStartedAndAppExited()
    {
        var active = Conn("sqlActive");
        active.Name = "Prod";

        using (var monitoring = Create())
        {
            monitoring.Sync(Store(false, active), ActivitySources.AutomaticAtStartup);
            monitoring.Start(active.Id, ActivitySources.LiveMetrics);
            monitoring.Stop(active.Id, ActivitySources.ConnectionSelector);
            monitoring.Start(active.Id, ActivitySources.TrayMenu);
        }

        var rows = new HistoryReader(HistoryPath).ReadActivity(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1))
                                                 .Reverse().Select(r => r.Entry).ToList();

        Assert.Equal(
            new[]
            {
                (ActivityEvents.AppStarted,        ActivitySources.AutomaticAtStartup),
                (ActivityEvents.MonitoringStarted, ActivitySources.LiveMetrics),
                (ActivityEvents.MonitoringStopped, ActivitySources.ConnectionSelector),
                (ActivityEvents.MonitoringStarted, ActivitySources.TrayMenu),
                (ActivityEvents.MonitoringStopped, ActivitySources.AppExit),
                (ActivityEvents.AppExited,         ActivitySources.AppExit),
            },
            rows.Select(r => (r.Event, r.Source)));
        Assert.All(rows.Where(r => r.Event.StartsWith("Monitoring", StringComparison.Ordinal)), r => Assert.Equal(("Prod", (Guid?)active.Id), (r.ConnectionName, r.ConnectionId)));
        Assert.All(rows, r => Assert.Equal(Environment.MachineName, r.Machine));
        Assert.All(rows, r => Assert.EndsWith(Environment.UserName, r.WindowsUser));
    }

    // A server at 99 % CPU: with Alert samples at 1, its first sample raises a critical alert.
    private MonitoringManager CreateHot() =>
        new(new HistoryWriter(HistoryPath, (_, _) => { }),
            (conn, _) => Hot(conn.Server, _calls));

    private static ConnectionStore HotStore(ConnectionSettings conn)
    {
        var store = Store(true, conn);
        store.AlertSamples = 1;
        return store;
    }

    [Fact]
    public void AnAlert_IsRaisedToServices_AsWellAsToTheWindow()
    {
        var conn = Conn("sqlHot");
        var toWindow   = new List<(Guid, IReadOnlyList<AlertChange>)>();
        var toServices = new List<(Guid, IReadOnlyList<AlertChange>)>();

        using var monitoring = CreateHot();
        monitoring.AlertsChanged += (id, changes) => toWindow.Add((id, changes));
        monitoring.AlertsRaised  += (id, changes) => toServices.Add((id, changes));
        monitoring.Sync(HotStore(conn), ActivitySources.AutomaticAtStartup);
        PumpUntil(() => toWindow.Count > 0);

        var (id, changes) = Assert.Single(toServices);
        Assert.Equal(conn.Id, id);
        var change = Assert.Single(changes);
        Assert.Equal((AlertChangeKind.Started, HealthIndicator.Cpu, HealthLevel.Critical),
                     (change.Kind, change.Alert.Indicator, change.Alert.Severity));
        Assert.Equal(changes, Assert.Single(toWindow).Item2);
    }

    [Fact]
    public void ASubscriberThatThrows_DoesntStopTheOthers_OrMonitoring()
    {
        var conn = Conn("sqlHot");
        var heard = new List<string>();

        using var monitoring = CreateHot();
        monitoring.AlertsRaised  += (_, _) => throw new InvalidOperationException("a chat bug");
        monitoring.AlertsRaised  += (_, _) => heard.Add("service");
        monitoring.AlertsChanged += (_, _) => heard.Add("window");
        monitoring.Sync(HotStore(conn), ActivitySources.AutomaticAtStartup);
        PumpUntil(() => heard.Count >= 2);

        Assert.Equal(["service", "window"], heard);
        Assert.NotEqual(HealthLevel.Unavailable, monitoring.Get(conn.Id)!.Health);
        Assert.Single(monitoring.ActiveAlerts);
    }

    [Fact]
    public void OnExit_TheEndsReachServices_NotTheClosingWindow_ThenAllStopped()
    {
        var conn = Conn("sqlHot");
        var heard = new List<string>();

        var monitoring = CreateHot();
        monitoring.AlertsChanged += (_, changes) => heard.Add($"window {changes[0].Kind}");
        monitoring.AlertsRaised  += (_, changes) => heard.Add($"service {changes[0].Kind} {changes[0].Alert.EndReason}");
        monitoring.AllStopped    += () => heard.Add("all stopped");
        monitoring.Sync(HotStore(conn), ActivitySources.AutomaticAtStartup);
        PumpUntil(() => heard.Count >= 2);

        monitoring.Dispose();

        Assert.Equal(["service Started ", "window Started", "service Ended MonitoringStopped", "all stopped"], heard);
    }

    [Fact]
    public void OnExit_AChatChannelIsToldMonitoringStopped()
    {
        var conn   = Conn("sqlHot");
        var sender = new RecordingSender();
        var store  = HotStore(conn);
        store.ChatChannels = [new ChatChannel { Name = "DBA team", WebhookUrl = "https://hooks.slack.com/services/T0001/B0002/abcdEFGH" }];

        var monitoring = CreateHot();
        using var chat = new ChatNotificationService(sender, "DBA-PC01", _ => { }, time: new SteppingTime());
        chat.Apply(store);
        monitoring.AlertsRaised    += chat.OnAlertsRaised;
        monitoring.AllStopped      += chat.OnAllStopped;
        monitoring.WatchingChanged += chat.OnWatchingChanged;
        monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
        PumpUntil(() => monitoring.ActiveAlerts.Count > 0);
        // Pump drives this thread's dispatcher and the chat queue finishes on the thread pool, so the
        // wait can't deadlock; an await would leave the dispatcher thread.
#pragma warning disable xUnit1031
        chat.WhenIdleAsync().Wait(TimeSpan.FromSeconds(10));
#pragma warning restore xUnit1031

        chat.BeginExit();
        monitoring.Dispose();
        chat.Shutdown(TimeSpan.FromSeconds(5));

        Assert.Equal(3, sender.Json.Count);
        Assert.Contains("SqlVitals on DBA-PC01 started watching sqlHot.", sender.Json.First());
        Assert.Contains("Critical: CPU on", sender.Json.ElementAt(1));
        Assert.Contains("SqlVitals on DBA-PC01 stopped watching sqlHot because the app was closed.", sender.Json.Last());
        Assert.Contains("sqlHot had 1 alert still active: CPU.", sender.Json.Last());
    }

    // ── What's watched (#170) ─────────────────────────────────────────────────

    private (MonitoringManager Monitoring, List<WatchChange> Heard) Watched()
    {
        var monitoring = Create();
        var heard = new List<WatchChange>();
        monitoring.WatchingChanged += heard.Add;
        return (monitoring, heard);
    }

    [Fact]
    public void StartingAndStopping_SayWhatIsWatched_AndWhy()
    {
        var a = Conn("sqlA", background: true);
        var b = Conn("sqlB", background: true);
        var store = Store(true, a, b);
        var (monitoring, heard) = Watched();
        using (monitoring)
        {
            monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
            monitoring.Stop(a.Id, ActivitySources.LiveMetrics);
            store.StartMonitoringAutomatically = false;
            monitoring.Sync(store, ActivitySources.Settings);
        }

        Assert.Equal(3, heard.Count);
        Assert.Equal(["sqlA", "sqlB"], heard[0].Started.Select(s => s.Name));
        Assert.All(heard[0].Started, s => Assert.Null(s.LastWatchedUtc)); // a new history
        Assert.Equal([(a.Id, WatchStop.StoppedByUser)], heard[1].Stopped.Select(s => (s.Id, s.Why)));
        Assert.Equal([(b.Id, WatchStop.AutomaticOff)], heard[2].Stopped.Select(s => (s.Id, s.Why)));
    }

    [Fact]
    public void SwitchingAwayFromAConnectionNotInTheBackground_StopsWatchingIt()
    {
        var a = Conn("sqlA");
        var b = Conn("sqlB");
        var store = Store(true, a, b);
        var (monitoring, heard) = Watched();
        using (monitoring)
        {
            monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
            store.ActiveConnectionId = b.Id;
            monitoring.Sync(store, ActivitySources.ServerMenu);
        }

        Assert.Equal([(a.Id, WatchStop.BackgroundOff)], heard[1].Stopped.Select(s => (s.Id, s.Why)));
        Assert.Equal([b.Id], heard[1].Started.Select(s => s.Id));
    }

    [Fact]
    public void StartingAgain_SaysWhenItWasLastWatched()
    {
        var a = Conn("sqlA");
        var (monitoring, heard) = Watched();
        using (monitoring)
        {
            monitoring.Sync(Store(true, a), ActivitySources.AutomaticAtStartup);
            var before = DateTime.UtcNow;
            monitoring.Stop(a.Id, ActivitySources.LiveMetrics);
            var after = DateTime.UtcNow;
            monitoring.Start(a.Id, ActivitySources.LiveMetrics);

            var again = Assert.Single(heard[2].Started);
            Assert.InRange(again.LastWatchedUtc!.Value, before, after);
        }
    }

    [Fact]
    public void AfterARestart_TheGapComesFromTheHistory()
    {
        var a = Conn("sqlA");
        using (var first = Create())
        {
            first.Sync(Store(true, a), ActivitySources.AutomaticAtStartup);
            PumpUntil(() => first.Get(a.Id)?.Score is not null); // one sample, so one score in the history
        }

        var (monitoring, heard) = Watched();
        using (monitoring)
            monitoring.Sync(Store(true, a), ActivitySources.AutomaticAtStartup);

        var again = Assert.Single(heard[0].Started);
        Assert.NotNull(again.LastWatchedUtc);
        Assert.InRange(DateTime.UtcNow - again.LastWatchedUtc.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void EditingAWatchedConnection_RestartsIt_WithoutStoppingWatching()
    {
        var a = Conn("sqlA");
        var store = Store(true, a);
        var (monitoring, heard) = Watched();
        using (monitoring)
        {
            monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
            a.Server = "sqlA2";
            monitoring.Sync(store, ActivitySources.Settings);
        }

        Assert.Empty(heard[1].Started);
        Assert.Empty(heard[1].Stopped);
        Assert.Equal([a.Id], heard[1].Restarted);
    }

    [Fact]
    public void RemovingAWatchedConnection_SaysSo_WithItsName()
    {
        var a = Conn("sqlA", background: true);
        var b = Conn("sqlB", background: true);
        var store = Store(true, a, b);
        var (monitoring, heard) = Watched();
        using (monitoring)
        {
            monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
            store.Connections.Remove(b);
            monitoring.Sync(store, ActivitySources.Settings);
        }

        Assert.Equal([(b.Id, "sqlB", WatchStop.ConnectionRemoved)], heard[1].Stopped.Select(s => (s.Id, s.Name, s.Why)));
    }

    [Fact]
    public void ASyncThatChangesNothing_SaysNothing_AndExitIsLeftToAllStopped()
    {
        var a = Conn("sqlA");
        var store = Store(true, a);
        var (monitoring, heard) = Watched();
        monitoring.Sync(store, ActivitySources.AutomaticAtStartup);
        monitoring.Sync(store, ActivitySources.Settings);
        monitoring.Dispose();

        Assert.Single(heard);
    }

    private sealed class RecordingSender : IWebhookSender
    {
        public readonly ConcurrentQueue<string> Json = new();

        public Task<WebhookResult> SendAsync(Uri url, string json, ChatService service, CancellationToken cancel = default)
        {
            Json.Enqueue(json);
            return Task.FromResult(new WebhookResult(WebhookOutcome.Posted, 200, "ok", TimeSpan.Zero));
        }

        public Task<WebhookResult> PingAsync(Uri url, CancellationToken cancel = default) =>
            Task.FromResult(new WebhookResult(WebhookOutcome.Posted, 200, null, TimeSpan.Zero));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>A server that can't be reached: every call recorded, by connection and method, and failed.</summary>
    internal static FakeRepository Counting(string server, ConcurrentQueue<(string, string)> calls) =>
        new() { Unreachable = true, Called = method => calls.Enqueue((server, method)) };

    /// <summary>
    /// Waits for a session's disk, backup and job checks (#174), read in the background after its
    /// first sample, to reach its score: until then they are Unknown and the score is shared over six.
    /// </summary>
    internal static void WaitForServerChecks(MonitoringSession session) =>
        UiThread.WaitUntil(() => session.Score?.Checks.Any(c => c.Indicator == HealthIndicator.DiskFree && !c.IsUnknown) == true);

    /// <summary>As <see cref="Counting"/>, but live metrics come back, at 99 % CPU.</summary>
    internal static FakeRepository Hot(string server, ConcurrentQueue<(string, string)> calls) => new()
    {
        Unreachable = true,
        Called      = method => calls.Enqueue((server, method)),
        GetLiveMetricsAsync = () => Task.FromResult(new LiveMetricSnapshot(DateTime.UtcNow, 100, 0, 0, 10, 0, 0, SqlCpuUtilizationPct: 99,
                                                                           PageLifeExpectancy: 5_000, MemoryGrantsPending: 0, BufferCacheHitRatio: 99,
                                                                           0, 0, 0, 0, 0, 0, 0,
                                                                           // It reports its log and TempDB, so all seven checks are scored (#173).
                                                                           LogUsedPct: 5, LogUsedDatabase: "Sales", TempDbUsedPct: 10)),
        // And its disk, backups and jobs, so all nine are (#174).
        GetServerChecksAsync = FakeRepository.HealthyChecks,
    };
}
