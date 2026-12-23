using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Desktop.ViewModels.Settings;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Home;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Service;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Snoozes and maintenance windows in the app (#296): saved and logged, held back from what
/// notifies but not from the window, given to the collector service, and what the Alerts page,
/// the Overview, Home and Settings show and offer. What decides is tested in the Engine
/// (<c>AlertGateTests</c>, <c>MaintenanceWindowTests</c>).
/// </summary>
public sealed class QuietAlertsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<(string, string)> _calls = new();
    // A Wednesday afternoon, on a PC in UTC.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 14, 0, 0, TimeSpan.Zero));
    private readonly ConnectionSettingsService _settings;
    private readonly ConnectionSettings _hot  = new() { Server = "hot",  Name = "Hot",  Authentication = SqlAuthMode.Windows };
    private readonly ConnectionSettings _calm = new() { Server = "calm", Name = "Calm", Authentication = SqlAuthMode.Windows };

    public QuietAlertsTests()
    {
        _settings = new ConnectionSettingsService(_dir);
        _settings.Upsert(_hot);
        _settings.Upsert(_calm);
        _settings.SetActive(_hot.Id);
        _settings.SetAlertSettings(1);
        _settings.SetStartMonitoringAutomatically(true);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a history file still closing */ }
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private AlertSnooze Snooze(ConnectionSettings conn, HealthIndicator indicator = HealthIndicator.Cpu, double? hours = 1, bool critical = true) =>
        new(Guid.NewGuid(), conn.Id, indicator, null, hours is { } h ? Now.AddHours(h) : null, critical, Now);

    // Running from 13:00 to 17:00 today.
    private MaintenanceWindow Window(params Guid[] servers) =>
        new(Guid.NewGuid(), "Patching", servers.Length == 0 ? null : servers, DateOnly.FromDateTime(Now), [], TimeSpan.FromHours(13), TimeSpan.FromHours(4));

    private Alert Cpu(HealthLevel level = HealthLevel.Warning) => new(Guid.NewGuid(), _hot.Id, HealthIndicator.Cpu, level, Now.AddMinutes(-5), null, 85, 80, "CPU 85%");

    // ── Settings ─────────────────────────────────────────────────────────

    [Fact]
    public void Settings_KeepThem_AndLogEachChangeWithWhereItWasMade()
    {
        var rows = new List<ActivityEntry>();
        _settings.Changed += rows.AddRange;
        var snooze = Snooze(_hot);
        var window = Window(_calm.Id);

        _settings.Snooze(snooze, ActivitySources.AlertsPage);
        _settings.SaveMaintenanceWindow(window);
        _settings.SetNotifyAnyway(new HashSet<HealthIndicator> { HealthIndicator.DiskFree });

        var quiet = new ConnectionSettingsService(_dir).Load().Quiet;
        Assert.Equal(snooze, Assert.Single(quiet.Snoozes));
        Assert.Equal((window.Id, "Patching", window.Date, window.Start, window.Length),
                     (quiet.Windows[0].Id, quiet.Windows[0].Name, quiet.Windows[0].Date, quiet.Windows[0].Start, quiet.Windows[0].Length));
        Assert.Equal([_calm.Id], quiet.Windows[0].ConnectionIds!);
        Assert.Equal([HealthIndicator.DiskFree], quiet.NotifyAnyway);

        Assert.All(rows, r => Assert.True(QuietActivity.Is(r.Setting)));
        Assert.Equal([ActivitySources.AlertsPage, ActivitySources.Settings, ActivitySources.Settings], rows.Select(r => r.Source));
        Assert.Contains("Hot", rows[0].Setting);

        rows.Clear();
        _settings.RemoveSnoozes([snooze.Id], ActivitySources.SnoozeOver);
        _settings.RemoveSnoozes([snooze.Id], ActivitySources.SnoozeOver);   // nothing left to change
        Assert.Equal(ActivitySources.SnoozeOver, Assert.Single(rows).Source);
    }

    [Fact]
    public void ASettingsFileFromBefore_HasNone_AndARemovedConnectionTakesItsOwnAlong()
    {
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "settings.dat")))!["Quiet"]);
        Assert.True(_settings.Load().Quiet.IsEmpty);

        _settings.Snooze(Snooze(_hot), ActivitySources.AlertsPage);
        _settings.SaveMaintenanceWindow(Window(_hot.Id));
        _settings.Remove(_hot.Id);

        // Not turned into a window for every server.
        Assert.True(_settings.Load().Quiet.IsEmpty);
    }

    // ── Monitoring ───────────────────────────────────────────────────────

    private MonitoringManager Monitoring() =>
        new(new HistoryWriter(Path.Combine(_dir, "history.db"), (_, _) => { }),
            (conn, _) => conn.Server == "hot" ? MonitoringManagerTests.Hot(conn.Server, _calls) : MonitoringManagerTests.Counting(conn.Server, _calls), time: _time);

    [Fact]
    public void Snoozed_TheWindowIsTold_WhatNotifiesIsnt_UntilItIsWoken() => OnDispatcher.Run(() =>
    {
        _settings.Snooze(Snooze(_hot), ActivitySources.AlertsPage);
        using var monitoring = Monitoring();
        var (window, notified) = (new List<AlertChange>(), new List<AlertChange>());
        monitoring.AlertsChanged += (_, changes) => window.AddRange(changes);
        monitoring.AlertsRaised  += (_, changes) => notified.AddRange(changes);
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);

        UiThread.Wait(monitoring.Get(_hot.Id)!.CollectNowAsync());

        Assert.Equal(AlertChangeKind.Started, Assert.Single(window).Kind);
        Assert.Empty(notified);
        Assert.Single(monitoring.ActiveAlerts);   // recorded and counted all the same

        _settings.RemoveSnoozes(_settings.Load().Quiet.Snoozes.Select(s => s.Id).ToList(), ActivitySources.AlertsPage);
        monitoring.ApplyQuiet(_settings.Load());
        Assert.Equal((AlertChangeKind.StillActive, window[0].Alert.Id), (Assert.Single(notified).Kind, notified[0].Alert.Id));
        monitoring.CheckQuiet();
        Assert.Single(notified);
    });

    [Fact]
    public void InMaintenance_AlertsAreMarked_AndOneStillActiveAtTheEndIsNotified() => OnDispatcher.Run(() =>
    {
        _settings.SaveMaintenanceWindow(Window());
        using var monitoring = Monitoring();
        var notified = new List<AlertChange>();
        monitoring.AlertsRaised += (_, changes) => notified.AddRange(changes);
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);

        // A session set up before a window is saved marks its alerts by the new one too.
        UiThread.Wait(monitoring.Get(_hot.Id)!.CollectNowAsync());
        Assert.Empty(notified);
        Assert.Equal("in maintenance until 17:00", monitoring.MaintenanceNote(_hot.Id));

        _time.Advance(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(1));
        monitoring.CheckQuiet();
        Assert.Equal(AlertChangeKind.StillActive, Assert.Single(notified).Kind);
        Assert.Null(monitoring.MaintenanceNote(_hot.Id));
    });

    [Fact]
    public void ASnoozeThatRanOut_IsToldOnce_SoItCanBeTakenOut() => OnDispatcher.Run(() =>
    {
        var snooze = Snooze(_hot);
        _settings.Snooze(snooze, ActivitySources.AlertsPage);
        using var monitoring = Monitoring();
        var ended = new List<Guid>();
        monitoring.SnoozesEnded += ended.AddRange;
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);
        Assert.Empty(ended);

        _time.Advance(TimeSpan.FromHours(1));
        monitoring.CheckQuiet();
        monitoring.CheckQuiet();

        Assert.Equal([snooze.Id], ended);
    });

    [Fact]
    public void SettingsThatCouldntBeRead_DontWakeWhatWasSnoozed() => OnDispatcher.Run(() =>
    {
        _settings.Snooze(Snooze(_hot), ActivitySources.AlertsPage);
        using var monitoring = Monitoring();
        var notified = new List<AlertChange>();
        monitoring.AlertsRaised += (_, changes) => notified.AddRange(changes);
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);
        UiThread.Wait(monitoring.Get(_hot.Id)!.CollectNowAsync());

        monitoring.ApplyQuiet(new ConnectionStore { ReadFailed = true });

        Assert.Empty(notified);
    });

    // ── The collector service ────────────────────────────────────────────

    [Fact]
    public async Task TheCollectorService_IsGivenWhatIsAboutItsServers_AndKeepsItsOwn()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "collector"));
        var control = new FakeCollectorControl(Path.Combine(_dir, "collector"));
        var link    = new CollectorLink(control, _settings, new FakeUiDispatcher(), _time);
        _settings.Snooze(Snooze(_hot), ActivitySources.AlertsPage);
        _settings.Snooze(Snooze(_calm), ActivitySources.AlertsPage);
        var own = Window() with { Name = "Its own" };

        // Handed over with the server.
        var service = new CollectorSettings { QuietAlerts = QuietSettings.None.With(own) };
        control.Save(CollectorHandover.HandOver(service, _settings.Load(), _hot));
        Assert.Equal(_hot.Id, Assert.Single(control.Read().Settings.QuietAlerts.Snoozes).ConnectionId);

        // Then followed: a window for all of the app's servers is for the one it watches.
        _settings.SaveMaintenanceWindow(Window());
        _settings.RemoveSnoozes(_settings.Load().Quiet.Snoozes.Select(s => s.Id).ToList(), ActivitySources.AlertsPage);
        await link.ApplyQuietAsync();

        var given = control.Read().Settings.QuietAlerts;
        Assert.Empty(given.Snoozes);
        Assert.Equal(["Its own", "Patching"], given.Windows.Select(w => w.Name));
        Assert.Null(given.Windows[0].ConnectionIds);
        Assert.Equal([_hot.Id], given.Windows[1].ConnectionIds!);
        Assert.Equal(CollectorHandover.From, given.Windows[1].From);

        // The service's own checks stay beside the app's, which go when they are unticked.
        control.Save(Changed(control.Read().Settings, s => s.QuietAlerts = s.QuietAlerts with { NotifyAnyway = new HashSet<HealthIndicator> { HealthIndicator.DiskFree } }));
        _settings.SetNotifyAnyway(new HashSet<HealthIndicator> { HealthIndicator.FailedJobs });
        await link.ApplyQuietAsync();
        Assert.Equal([HealthIndicator.DiskFree, HealthIndicator.FailedJobs], control.Read().Settings.QuietAlerts.AllNotifiedAnyway.Order());
        _settings.SetNotifyAnyway(new HashSet<HealthIndicator>());
        await link.ApplyQuietAsync();
        Assert.Equal([HealthIndicator.DiskFree], control.Read().Settings.QuietAlerts.AllNotifiedAnyway);

        // Nothing changed: the service's file isn't written again.
        var file    = CollectorPaths.SettingsFile(control.DataDirectory);
        var written = File.GetLastWriteTimeUtc(file);
        await link.ApplyQuietAsync();
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));

        // The app doesn't have the server any more: what it gave goes, though the service still watches it.
        _settings.Remove(_hot.Id);
        await link.ApplyQuietAsync();
        Assert.Equal("Its own", Assert.Single(control.Read().Settings.QuietAlerts.Windows).Name);

        static CollectorSettings Changed(CollectorSettings settings, Action<CollectorSettings> change)
        {
            change(settings);
            return settings;
        }
    }

    [Fact]
    public void OneOfTwoWindowsWithTheSameName_Removed_IsAChange()
    {
        var first = Window(_hot.Id);
        _settings.SaveMaintenanceWindow(first);
        _settings.SaveMaintenanceWindow(Window(_calm.Id));
        var told = 0;
        _settings.Changed += _ => told++;

        _settings.RemoveMaintenanceWindow(first.Id);

        Assert.Equal(1, told);
    }

    [Fact]
    public void ARemovedConnection_HasItsHeldBackAlertDropped_NotNotified() => OnDispatcher.Run(() =>
    {
        _settings.Snooze(Snooze(_hot), ActivitySources.AlertsPage);
        using var monitoring = Monitoring();
        var notified = new List<AlertChange>();
        monitoring.AlertsRaised += (_, changes) => notified.AddRange(changes);
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);
        UiThread.Wait(monitoring.Get(_hot.Id)!.CollectNowAsync());

        _settings.Remove(_hot.Id);
        monitoring.ApplyQuiet(_settings.Load());

        Assert.Empty(notified);
    });

    // ── The snooze menu ──────────────────────────────────────────────────

    private readonly FakeAlertFeed _feed = new();
    private readonly List<Exception> _failed = [];

    private SnoozeMenu Menu() => new(_feed, _settings, _time, ActivitySources.AlertsPage, _failed.Add);

    [Fact]
    public void AWarning_CanBeSnoozedWithoutCritical_OrWithIt()
    {
        var alert   = Cpu();
        var menu    = Menu();
        var choices = menu.For(alert);

        Assert.Equal(["1 hour", "4 hours", "Until tomorrow morning (08:00)", "Until it ends", null, "Even if it turns critical"], choices.Select(c => c?.Header));
        choices[1]!.Choose!();
        var saved = Assert.Single(_settings.Load().Quiet.Snoozes);
        Assert.Equal((_hot.Id, HealthIndicator.Cpu, (Guid?)alert.Id, (DateTime?)Now.AddHours(4), false),
                     (saved.ConnectionId, saved.Indicator, saved.AlertId, saved.UntilUtc, saved.IncludeCritical));
        Assert.Equal("Snoozed until 18:00", menu.Text(alert, _settings.Load().Quiet));
        // Critical all the same, as the menu said: it can be snoozed again.
        Assert.Equal(SnoozeMenu.Offer, menu.Text(alert with { Severity = HealthLevel.Critical }, _settings.Load().Quiet));

        // In place of the one it has.
        menu.For(alert)[^1]!.More![3].Choose!();
        saved = Assert.Single(_settings.Load().Quiet.Snoozes);
        Assert.True(saved.IncludeCritical);
        Assert.Null(saved.UntilUtc);
        Assert.Equal("Snoozed until it ends", menu.Text(alert, _settings.Load().Quiet));

        var wake = menu.For(alert)[0]!;
        Assert.Equal("Wake now", wake.Header);
        wake.Choose!();
        Assert.Empty(_settings.Load().Quiet.Snoozes);
        Assert.Empty(_failed);
    }

    [Fact]
    public void ACriticalAlert_IsSnoozedWithCritical_AndOneNotifiedElsewhereCantBe()
    {
        var alert = Cpu(HealthLevel.Critical);
        var choices = Menu().For(alert);
        Assert.Equal(4, choices.Count);
        choices[0]!.Choose!();
        Assert.True(Assert.Single(_settings.Load().Quiet.Snoozes).IncludeCritical);

        // What is set here doesn't reach a collector on another PC: nothing is said to be snoozed.
        _feed.NoSnooze = "The collector on OPS01 notifies its alerts.";
        var only = Assert.Single(Menu().For(alert))!;
        Assert.False(only.IsEnabled);
        Assert.Equal(_feed.NoSnooze, only.ToolTip);
        Assert.Equal(SnoozeMenu.Offer, Menu().Text(alert, _settings.Load().Quiet));
    }

    // ── The pages ────────────────────────────────────────────────────────

    [Fact]
    public async Task TheAlertsPage_SaysWhatIsQuiet_AndFollowsASnooze()
    {
        var active = Cpu();
        var past   = Cpu() with { Id = Guid.NewGuid(), EndedUtc = Now.AddMinutes(-1), EndReason = AlertEndReason.Recovered, DuringMaintenance = true };
        _feed.Active.Add(active);
        _feed.Stored.Add(new(past, "Hot"));
        var ui    = new FakeUiDispatcher();
        var model = new AlertsViewModel(_feed, _settings, new FakeNavigator(), ui, time: _time);
        model.Connect("Alerts", new FakeShellStatus(), new RefreshScheduler(_time, ui));
        await model.OnNavigatedToAsync();

        Assert.Equal(["Snooze…", "During maintenance"], model.Alerts.Select(a => a.SnoozeText));
        Assert.Empty(model.SnoozeChoicesFor(model.Alerts[1]));

        model.SnoozeChoicesFor(model.Alerts[0])[0]!.Choose!();
        var reads = _feed.Reads.Count;
        ui.RunPosted();
        Assert.Equal("Snoozed until 15:00", model.Alerts[0].SnoozeText);
        // The history isn't read for it: the end of an alert just saved may not be there yet.
        Assert.Equal(reads, _feed.Reads.Count);
    }

    [Fact]
    public void Home_MarksAQuietServer_AndTheOverviewSaysSo() => OnDispatcher.Run(() =>
    {
        _settings.Snooze(Snooze(_hot, HealthIndicator.Blocking, hours: null, critical: false), ActivitySources.AlertsPage);
        using var monitoring = Monitoring();
        monitoring.Sync(_settings.Load(), ActivitySources.AutomaticAtStartup);
        UiThread.Wait(monitoring.Get(_hot.Id)!.CollectNowAsync());
        var ui   = new FakeUiDispatcher();
        var home = new HomeViewModel(monitoring, _settings, new DirectWatchStarter(monitoring), ui, _time);
        home.Connect("Home", new FakeShellStatus(), new RefreshScheduler(_time, ui));
        UiThread.Wait(home.OnNavigatedToAsync());

        var hot = home.Tiles.Single(t => t.Tile.Id == _hot.Id);
        Assert.Equal(("SNOOZED", "Snoozed: Blocking until it ends, unless critical."), (hot.Tile.QuietLabel, hot.Tile.QuietToolTip));
        Assert.EndsWith(", the active connection, snoozed", hot.Tile.AutomationName);
        // Not monitored, so silent anyway.
        Assert.False(home.Tiles.Single(t => t.Tile.Id == _calm.Id).ShowsQuiet);

        _settings.SaveMaintenanceWindow(Window());
        monitoring.ApplyQuiet(_settings.Load());
        ui.RunPosted();
        hot = home.Tiles.Single(t => t.Tile.Id == _hot.Id);
        Assert.Equal("MAINTENANCE", hot.Tile.QuietLabel);
        Assert.StartsWith("In maintenance until 17:00 (Patching): alerts are recorded, not notified.", hot.Tile.QuietToolTip);

        var overview = new OverviewViewModel(_hot.Id, monitoring, _settings, SinceLastLooked.Window(Now.AddHours(-2), Now), new DirectWatchStarter(monitoring),
                                             ui, new FakeClipboard(), time: _time);
        Assert.Equal("In maintenance until 17:00 (Patching): alerts are recorded, not notified.", overview.MaintenanceText);
        var row = Assert.Single(overview.AlertsShown);
        Assert.Equal("In maintenance until 17:00", row.SnoozeText);
        Assert.Equal("1 hour", overview.SnoozeChoicesFor(row)[0]!.Header);

        // Over by the clock, without a sample.
        for (var i = 0; i < 8; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(30));
            ui.RunPosted();
        }
        Assert.Equal("SNOOZED", home.Tiles.Single(t => t.Tile.Id == _hot.Id).Tile.QuietLabel);
    });

    // ── Settings → Alerts & chat ─────────────────────────────────────────

    private sealed class NoSender : IWebhookSender
    {
        public Task<WebhookResult> SendAsync(Uri url, string json, ChatService service, CancellationToken cancel = default) => throw new InvalidOperationException();
        public Task<WebhookResult> PingAsync(Uri url, CancellationToken cancel = default) => throw new InvalidOperationException();
    }

    private MaintenanceSectionViewModel Section(FakeDialogService? dialogs = null) =>
        new(new SettingsContext(_settings, Monitoring(), new ChatNotificationService(new NoSender(), "DBA-PC01", _ => { }), _ => Task.CompletedTask,
                                dialogs ?? new FakeDialogService()) { Ui = new FakeUiDispatcher(), Theme = new FakeThemeService(), Time = _time },
            _settings.Load());

    [Fact]
    public void AWindow_IsAdded_Edited_AndRemoved_AndWhatIsWrongWithItSaid()
    {
        var dialogs = new FakeDialogService();
        var section = Section(dialogs);
        section.AddWindowCommand.Execute(null);
        var form = section.Form!;

        void Refused(string why)
        {
            section.SaveWindowCommand.Execute(null);
            Assert.Same(form, section.Form);
            Assert.Contains(why, form.Message.Text);
        }
        Refused("Enter a name");
        form.Name = " Patching ";
        Refused("Choose at least one day");
        form.Days.Single(d => d.Day == DayOfWeek.Saturday).Chosen = true;
        form.OnlyChosen = true;
        Refused("Choose a server");
        form.Connections.Single(c => c.Name == "Hot").Chosen = true;
        form.StartText = "25:00";
        Refused("Enter the start as a time of day");
        form.StartText = "22:00";
        section.SaveWindowCommand.Execute(null);

        Assert.Null(section.Form);
        var row = Assert.Single(section.Windows);
        Assert.Equal(("Patching", $"{MaintenanceWindow.ShortDay(DayOfWeek.Saturday)} 22:00 for 4 h · Hot", false), (row.Name, row.Detail, row.IsRunning));
        Assert.StartsWith("Next: ", row.Status);

        // Another with its name would be one with it in the log and the messages.
        section.AddWindowCommand.Execute(null);
        form = section.Form!;
        form.Name = "patching";
        form.Days[0].Chosen = true;
        Refused("already a window called patching");

        // Once, on a day that has passed, then today.
        row.Edit.Execute(null);
        form = section.Form!;
        form.Once = true;
        form.Date = Now.Date.AddDays(-2);
        Refused("already passed");
        form.Date = Now.Date;
        form.StartText = "9:30";
        form.Length = TimeSpan.FromHours(6);
        section.SaveWindowCommand.Execute(null);
        row = Assert.Single(section.Windows);
        Assert.Equal(("Running until 15:30", true), (row.Status, row.IsRunning));

        dialogs.ConfirmAnswer = true;
        row.Remove.Execute(null);
        Assert.Empty(section.Windows);
        Assert.Empty(_settings.Load().Quiet.Windows);
    }

    [Fact]
    public void TheChecksNotifiedAnyway_AreSavedAsTheyAreTicked_AndASnoozeIsWoken()
    {
        _settings.Snooze(Snooze(_hot, critical: false), ActivitySources.AlertsPage);
        var section = Section();

        var changes = 0;
        _settings.Changed += _ => changes++;
        section.NotifyAnyway.Single(i => i.Indicator == HealthIndicator.DiskFree).Chosen = true;
        Assert.Equal([HealthIndicator.DiskFree], _settings.Load().Quiet.NotifyAnyway);
        Assert.Equal(1, changes);   // showing what was saved doesn't save it again

        var row = Assert.Single(section.Snoozes);
        Assert.Equal(("CPU on Hot", "until 15:00, unless it turns critical"), (row.Name, row.Detail));
        row.Wake.Execute(null);
        Assert.False(section.HasSnoozes);
        Assert.Empty(_settings.Load().Quiet.Snoozes);
    }
}
