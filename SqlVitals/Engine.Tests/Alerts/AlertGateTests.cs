using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Tests.Alerts;

/// <summary>What is notified while alerts are snoozed or a server is in maintenance (#296), on a clock the tests move.</summary>
public sealed class AlertGateTests
{
    private static readonly Guid Sales = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Hr    = Guid.Parse("00000000-0000-4000-8000-0000000000a2");
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;

    // A Monday.
    private DateTime _now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly AlertGate _gate = new(Zone);

    private Alert Alert(HealthLevel severity = HealthLevel.Warning, HealthIndicator indicator = HealthIndicator.Blocking, Guid? server = null) =>
        new(Guid.NewGuid(), server ?? Sales, indicator, severity, _now, null, 5, 1, "Blocked");

    private AlertSnooze Snooze(TimeSpan? length, bool critical = false, HealthIndicator indicator = HealthIndicator.Blocking, Guid? alert = null) =>
        new(Guid.NewGuid(), Sales, indicator, alert, _now + length, critical, _now);

    private MaintenanceWindow Window(int hours, Guid? server = null) =>
        new(Guid.NewGuid(), $"Patching {hours} h", server is { } id ? [id] : null, DateOnly.FromDateTime(_now), [], _now.TimeOfDay, TimeSpan.FromHours(hours));

    private static readonly QuietSettings None = QuietSettings.None;

    private IReadOnlyList<AlertChange> Apply(QuietSettings settings) => _gate.Apply(settings, _now);

    private IReadOnlyList<AlertChangeKind> Raise(Alert alert, AlertChangeKind kind) =>
        _gate.Filter(alert.ConnectionId, [new AlertChange(alert, kind)], _now).Select(c => c.Kind).ToList();

    private static Alert Ended(Alert alert, AlertEndReason why = AlertEndReason.Recovered) =>
        alert with { EndedUtc = alert.StartedUtc.AddMinutes(5), EndReason = why };

    private IReadOnlyList<AlertChange> After(double hours)
    {
        _now += TimeSpan.FromHours(hours);
        return _gate.Due(_now);
    }

    // ── Snooze ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(SnoozeLength.OneHour, "2026-12-21T10:00", "2026-12-21T11:00")]
    [InlineData(SnoozeLength.FourHours, "2026-12-21T22:00", "2026-12-22T02:00")]
    [InlineData(SnoozeLength.TomorrowMorning, "2026-12-21T10:00", "2026-12-22T07:00")]
    [InlineData(SnoozeLength.TomorrowMorning, "2026-12-21T23:30", "2026-12-22T07:00")]   // 00:30 there: this morning
    [InlineData(SnoozeLength.TomorrowMorning, "2026-12-22T04:00", "2026-12-23T07:00")]   // 05:00 there: tomorrow's
    [InlineData(SnoozeLength.TomorrowMorning, "2026-03-28T12:00", "2026-03-29T06:00")]   // the clocks go forward that night
    [InlineData(SnoozeLength.UntilItEnds, "2026-12-21T10:00", null)]
    public void EachLength_EndsWhenItSays(SnoozeLength length, string now, string? until)
    {
        static DateTime Utc(string text) => DateTime.SpecifyKind(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

        Assert.Equal(until is null ? null : Utc(until),
                     SnoozeLengths.Until(length, Utc(now), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")));
    }

    [Fact]
    public void ASnooze_IsForThatCheckOnThatServer()
    {
        Apply(None.With(Snooze(TimeSpan.FromHours(1))));

        Assert.Empty(Raise(Alert(), AlertChangeKind.Started));
        Assert.Equal([AlertChangeKind.Started], Raise(Alert(indicator: HealthIndicator.Cpu), AlertChangeKind.Started));
        Assert.Equal([AlertChangeKind.Started], Raise(Alert(server: Hr), AlertChangeKind.Started));
    }

    [Fact]
    public void AWarningThatTurnsCritical_IsNotified_UnlessCriticalIsSnoozedToo()
    {
        var alert = Alert();
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(Snooze(TimeSpan.FromHours(1))));

        Assert.Equal([AlertChangeKind.Escalated], Raise(alert with { Severity = HealthLevel.Critical }, AlertChangeKind.Escalated));
        // It was notified: the snooze's end doesn't say it again.
        Assert.Empty(After(1));
        Raise(Ended(alert), AlertChangeKind.Ended);

        var other = Alert();
        Raise(other, AlertChangeKind.Started);
        Apply(None.With(Snooze(TimeSpan.FromHours(1), critical: true)));
        Assert.Empty(Raise(other with { Severity = HealthLevel.Critical }, AlertChangeKind.Escalated));
        var due = Assert.Single(After(1));
        Assert.Equal((AlertChangeKind.StillActive, HealthLevel.Critical), (due.Kind, due.Alert.Severity));
    }

    [Fact]
    public void StillActiveWhenTheSnoozeEnds_IsNotifiedAgain_Once()
    {
        var alert = Alert();
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(Snooze(TimeSpan.FromHours(1))));

        Assert.Empty(After(0.99));
        Raise(alert with { Value = 9 }, AlertChangeKind.Worsened);
        var again = Assert.Single(After(0.02));
        Assert.Equal(AlertChangeKind.StillActive, again.Kind);
        Assert.Equal(9, again.Alert.Value);
        Assert.Empty(After(0.02));
        Assert.Single(_gate.TakeEnded());
        Assert.Empty(_gate.TakeEnded());
    }

    [Fact]
    public void RecoveredDuringTheSnooze_IsToldAsEnded_AndNothingWhenTheSnoozeEnds()
    {
        var alert = Alert();
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(Snooze(TimeSpan.FromHours(4))));

        Assert.Equal([AlertChangeKind.Ended], Raise(Ended(alert), AlertChangeKind.Ended));
        // The next one on that check is quiet too, until the snooze ends.
        Assert.Empty(Raise(Alert(), AlertChangeKind.Started));
        Assert.Single(After(4));
    }

    [Fact]
    public void WokenEarly_NotifiesOnlyWhatWasHeldBack()
    {
        var told = Alert();
        Raise(told, AlertChangeKind.Started);
        Apply(None.With(Snooze(TimeSpan.FromHours(4))));
        Assert.Empty(Apply(None));                                          // the user knows about it

        Apply(None.With(Snooze(TimeSpan.FromHours(4), indicator: HealthIndicator.Cpu)));
        var held = Alert(indicator: HealthIndicator.Cpu);
        Raise(held, AlertChangeKind.Started);
        Assert.Equal(held.Id, Assert.Single(Apply(None)).Alert.Id);
    }

    [Fact]
    public void UntilItEnds_IsOverWithTheAlert_AndTheNextOneIsNotified()
    {
        var alert  = Alert();
        var snooze = Snooze(null);
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(snooze));
        Assert.Empty(After(100));

        Raise(Ended(alert), AlertChangeKind.Ended);

        Assert.Equal([snooze.Id], _gate.TakeEnded());
        Assert.Empty(_gate.Settings.Snoozes);
        Assert.Equal([AlertChangeKind.Started], Raise(Alert(), AlertChangeKind.Started));
    }

    [Fact]
    public void UntilItEnds_OutlivesMonitoringStopping()
    {
        var alert = Alert();
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(Snooze(null)));

        Raise(Ended(alert, AlertEndReason.MonitoringStopped), AlertChangeKind.Ended);

        Assert.Empty(_gate.TakeEnded());
        Assert.Empty(Raise(Alert(), AlertChangeKind.Started));              // raised again by a new tracker
    }

    // ── Restart ───────────────────────────────────────────────────────────

    [Fact]
    public void AfterARestart_WhatIsStillHappeningStaysQuiet_ThenIsNotified()
    {
        var saved = QuietData.From(None.With(Snooze(TimeSpan.FromHours(4), critical: true)).With(Window(1, Sales)))!;
        var json  = System.Text.Json.JsonSerializer.Serialize(saved);
        var read  = QuietData.Read(System.Text.Json.JsonSerializer.Deserialize<QuietData>(json), new HashSet<Guid> { Sales });

        Apply(read);
        Assert.Empty(Raise(Alert(HealthLevel.Critical), AlertChangeKind.Started));
        Assert.Empty(After(3.9));
        Assert.Equal(AlertChangeKind.StillActive, Assert.Single(After(0.1)).Kind);
    }

    [Fact]
    public void UntilItEnds_IsOver_WhenTheProblemEndedWhileNothingWatched()
    {
        var snooze = Snooze(null);
        Apply(None.With(snooze));

        _gate.Sampled(Sales, Score(HealthLevel.Unknown), [], samples: 2);   // no figure says nothing
        _gate.Sampled(Sales, Score(HealthLevel.Healthy), [], samples: 2);
        _gate.Sampled(Sales, Score(HealthLevel.Warning), [], samples: 2);   // still about: starts again
        _gate.Sampled(Sales, Score(HealthLevel.Healthy), [], samples: 2);
        _gate.Sampled(Sales, Score(HealthLevel.Healthy), [Alert()], samples: 2);
        _gate.Sampled(Hr, Score(HealthLevel.Healthy), [], samples: 2);
        _gate.Sampled(Sales, Score(HealthLevel.Healthy), [], samples: 2);
        Assert.Empty(_gate.TakeEnded());
        _gate.Sampled(Sales, Score(HealthLevel.Healthy), [], samples: 2);
        Assert.Equal([snooze.Id], _gate.TakeEnded());
    }

    private static HealthScore Score(HealthLevel level)
    {
        var value = level switch { HealthLevel.Unknown => (double?)null, HealthLevel.Warning => 80, _ => 10 };
        return HealthScore.From([new HealthReading(HealthIndicator.Blocking, level, value ?? 0, new HealthThreshold(60, 90), null)],
                                DateTime.UtcNow);
    }

    [Fact]
    public void EndedInHistory_FindsTheAlertItWasSetOn_AndOneRaisedAgainSince()
    {
        var alert  = Alert() with { StartedUtc = _now.AddHours(-2) };
        var snooze = Snooze(null, alert: alert.Id);
        var quiet  = None.With(snooze);
        IReadOnlyList<Guid> Over(params Alert[] history) => AlertGate.EndedInHistory(quiet, (_, _) => history);

        Assert.Empty(Over(alert));
        Assert.Empty(Over(alert with { EndedUtc = _now, EndReason = AlertEndReason.MonitoringStopped }));
        // An earlier alert on the check says nothing about this one.
        Assert.Empty(Over(alert with { Id = Guid.NewGuid(), EndedUtc = _now.AddMinutes(-30), EndReason = AlertEndReason.Recovered }));
        Assert.Equal([snooze.Id], Over(alert with { EndedUtc = _now.AddSeconds(-5), EndReason = AlertEndReason.Recovered }));
        Assert.Equal([snooze.Id], Over(alert with { Id = Guid.NewGuid(), StartedUtc = _now.AddMinutes(1), EndedUtc = _now.AddHours(1), EndReason = AlertEndReason.NoData }));
    }

    // ── Maintenance ───────────────────────────────────────────────────────

    [Fact]
    public void DuringAWindow_NothingIsNotified_ThenWhatIsStillActive()
    {
        Apply(None.With(Window(2, Sales)));
        var still = Alert(HealthLevel.Critical);
        var over  = Alert(indicator: HealthIndicator.Cpu);

        Assert.Empty(Raise(still, AlertChangeKind.Started));
        Assert.Empty(Raise(over, AlertChangeKind.Started));
        Assert.Equal([AlertChangeKind.Started], Raise(Alert(server: Hr), AlertChangeKind.Started));
        Raise(Ended(over), AlertChangeKind.Ended);

        Assert.Empty(After(1.9));
        Assert.Equal(still.Id, Assert.Single(After(0.1)).Alert.Id);
        Assert.Empty(After(1));
    }

    [Fact]
    public void AWindowForEveryServer_CoversThemAll()
    {
        Apply(None.With(Window(2)));

        Assert.Empty(Raise(Alert(), AlertChangeKind.Started));
        Assert.Empty(Raise(Alert(server: Hr), AlertChangeKind.Started));
        Assert.Equal(2, After(2).Count);
    }

    [Fact]
    public void AnAlertFromBeforeTheWindow_IsSaidOnceMore_WhenItEnds()
    {
        var alert = Alert();
        Raise(alert, AlertChangeKind.Started);
        Apply(None.With(Window(1)));

        Assert.Equal(AlertChangeKind.StillActive, Assert.Single(After(1)).Kind);
    }

    [Fact]
    public void OverlappingWindowsAndASnooze_NotifyWhenTheLastIsOver()
    {
        Apply(None.With(Window(1)).With(Window(3, Sales)).With(Snooze(TimeSpan.FromHours(2))));
        Raise(Alert(), AlertChangeKind.Started);

        Assert.Empty(After(1.5));
        Assert.Empty(After(1));
        Assert.Single(After(0.5));
    }

    [Fact]
    public void ACheckToNotifyAnyway_IsNotified_ButASnoozeStillQuietsIt()
    {
        var quiet = None.With(Window(2)) with { NotifyAnyway = new HashSet<HealthIndicator> { HealthIndicator.DiskFree } };
        Apply(quiet);

        Assert.Equal([AlertChangeKind.Started], Raise(Alert(indicator: HealthIndicator.DiskFree), AlertChangeKind.Started));
        Assert.Empty(Raise(Alert(indicator: HealthIndicator.Cpu), AlertChangeKind.Started));

        Apply(quiet.With(Snooze(TimeSpan.FromHours(1), critical: true, indicator: HealthIndicator.DiskFree)));
        Assert.Empty(Raise(Alert(indicator: HealthIndicator.DiskFree), AlertChangeKind.Started));
    }

    [Fact]
    public void TheTracker_MarksAlertsRaisedDuringAWindow()
    {
        var quiet   = None.With(Window(1));
        var tracker = new AlertTracker(Sales, samples: 1) { InMaintenance = utc => quiet.Maintenance(Sales, utc, Zone) is not null };
        AlertChange Breach(HealthIndicator check, DateTime at) =>
            Assert.Single(tracker.Evaluate([new HealthReading(check, HealthLevel.Warning, 70, new HealthThreshold(60, 90), null)], at));

        Assert.True(Breach(HealthIndicator.Cpu, _now.AddMinutes(5)).Alert.DuringMaintenance);
        Assert.False(Breach(HealthIndicator.Blocking, _now.AddHours(1)).Alert.DuringMaintenance);
    }

    // ── With a chat channel ───────────────────────────────────────────────

    [Fact]
    public void AChannel_HearsTheEndOfWhatItWasTold_AndNothingOfWhatItWasnt()
    {
        var router  = new ChannelRouter();
        var channel = new ChatChannel { Name = "DBA team", AllConnections = true };
        IReadOnlyList<string> Post(IReadOnlyList<AlertChange> changes) =>
            router.Route(channel, Sales, "Sales-Prod", changes, "PC").Select(m => m.Title).ToList();
        IReadOnlyList<string> Raised(Alert alert, AlertChangeKind kind) => Post(_gate.Filter(Sales, [new AlertChange(alert, kind)], _now));

        var told = Alert();
        Assert.Equal(["🟠 Warning: Blocking on Sales-Prod"], Raised(told, AlertChangeKind.Started));
        Apply(None.With(Window(1)));
        Assert.Equal(["✅ Back to normal: Blocking on Sales-Prod"], Raised(Ended(told), AlertChangeKind.Ended));

        var unheard = Alert(indicator: HealthIndicator.Cpu);
        Assert.Empty(Raised(unheard, AlertChangeKind.Started));
        Assert.Empty(Raised(Ended(unheard), AlertChangeKind.Ended));

        // New to the channel, so posted as new; one it was told about says it's still active.
        var late = Alert(HealthLevel.Critical, HealthIndicator.LogSpace);
        Assert.Empty(Raised(late, AlertChangeKind.Started));
        Assert.StartsWith("🔴 Critical: ", Assert.Single(Post(After(1))));
        Apply(None.With(Snooze(TimeSpan.FromHours(1), critical: true, indicator: HealthIndicator.LogSpace)));
        Assert.StartsWith("🔴 Still active: ", Assert.Single(Post(After(1))));
        Assert.StartsWith("✅ Back to normal: ", Assert.Single(Raised(Ended(late), AlertChangeKind.Ended)));
    }

    // ── What the collector service is given ───────────────────────────────

    [Fact]
    public void GivenToTheService_OnlyItsServers_ByItsIds_ReplacingWhatThisAppGaveBefore()
    {
        var theirs  = Guid.NewGuid();
        var own     = Window(5) with { Name = "Service's own" };
        var another = Window(6, theirs) with { Name = "Another user's", From = @"PC\other" };
        var old     = Window(7, theirs) with { Name = "Removed since", From = @"PC\me" };
        var service = None.With(own).With(another).With(old);
        var app     = None.With(Window(1)).With(Window(2, Hr)).With(Snooze(TimeSpan.FromHours(1)))
                      with { NotifyAnyway = new HashSet<HealthIndicator> { HealthIndicator.DiskFree } };

        var given = app.GivenTo(service, new Dictionary<Guid, Guid> { [Sales] = theirs }, @"PC\me");

        Assert.Equal(["Service's own", "Another user's", "Patching 1 h"], given.Windows.Select(w => w.Name));
        // The app's "all servers" are the ones the service watches for it, not the service's others.
        Assert.Equal([theirs], given.Windows[2].ConnectionIds!);
        Assert.Equal((theirs, @"PC\me"), (Assert.Single(given.Snoozes).ConnectionId, given.Snoozes[0].From));
        Assert.Contains(HealthIndicator.DiskFree, given.AllNotifiedAnyway);
        Assert.Empty(None.GivenTo(given, new Dictionary<Guid, Guid> { [Sales] = theirs }, @"PC\me").Snoozes);

        // The service watches none of this app's servers any more: nothing of the app's is left.
        var none = app.GivenTo(given, new Dictionary<Guid, Guid>(), @"PC\me");
        Assert.Equal(["Service's own", "Another user's"], none.Windows.Select(w => w.Name));
        Assert.Empty(none.Snoozes);
        Assert.Empty(none.AllNotifiedAnyway);
    }

    [Fact]
    public void ChecksNotifiedAnyway_GivenByAnApp_StayBesideTheServicesOwn()
    {
        var service = None.With(Window(5)) with { NotifyAnyway = new HashSet<HealthIndicator> { HealthIndicator.LogSpace } };
        var map     = new Dictionary<Guid, Guid> { [Sales] = Sales };
        var app     = None with { NotifyAnyway = new HashSet<HealthIndicator> { HealthIndicator.DiskFree } };

        var given = QuietData.Read(QuietData.From(app.GivenTo(service, map, @"PC\me")), new HashSet<Guid> { Sales });

        Assert.Equal([HealthIndicator.LogSpace], given.NotifyAnyway);
        Assert.Null(given.For(Sales, HealthIndicator.DiskFree, HealthLevel.Warning, _now, Zone));
        Assert.Null(given.For(Sales, HealthIndicator.LogSpace, HealthLevel.Warning, _now, Zone));
        Assert.NotNull(given.For(Sales, HealthIndicator.Blocking, HealthLevel.Warning, _now, Zone));
        Assert.Equal([HealthIndicator.LogSpace], None.GivenTo(given, map, @"PC\me").AllNotifiedAnyway);
    }

    [Fact]
    public void AServerThatWasRemoved_IsntNotifiedAsStillActive()
    {
        var gone = Alert();
        var kept = Alert(server: Hr);
        Apply(None.With(Window(1)));
        Raise(gone, AlertChangeKind.Started);
        Raise(kept, AlertChangeKind.Started);

        _gate.Keep(new HashSet<Guid> { Hr });

        Assert.Equal(kept.Id, Assert.Single(Apply(None)).Alert.Id);
    }

    [Fact]
    public void WindowsWithOneName_AreToldApart_SoAChangeToOneIsAChange()
    {
        var names = new Dictionary<Guid, string> { [Sales] = "Sales", [Hr] = "Sales" };
        var both  = None.With(Window(2)).With(Window(2, Hr)).With(Snooze(null)).With(Snooze(null) with { ConnectionId = Hr });

        var values = QuietActivity.Values(both, names, Zone).ToList();

        Assert.Equal(values.Count, values.Select(v => v.Name).Distinct().Count());
        Assert.True(QuietActivity.Values(both.WithoutWindow(both.Windows[0].Id), names, Zone).Count() < values.Count);
    }

    [Fact]
    public void TwoWindowsWithOneId_CopiedByHand_GetOneEach_TheSameEveryTime()
    {
        var id   = Guid.NewGuid();
        var data = new QuietData
        {
            Windows = [new() { Id = id, Name = "A", Days = ["Monday"], Start = "22:00", Minutes = 60 },
                       new() { Id = id, Name = "B", Days = ["Monday"], Start = "22:00", Minutes = 60 }],
        };

        var read = QuietData.Read(data, new HashSet<Guid>());

        Assert.Equal(id, read.Windows[0].Id);
        Assert.NotEqual(id, read.Windows[1].Id);
        Assert.Equal(read.Windows[1].Id, QuietData.Read(data, new HashSet<Guid>()).Windows[1].Id);
        Assert.Equal("B", Assert.Single(read.WithoutWindow(id).Windows).Name);
    }

    // ── As saved ──────────────────────────────────────────────────────────

    [Fact]
    public void AWindowThatCantBeRead_IsLeftOut_SaidAndKept()
    {
        var data = new QuietData
        {
            Windows =
            [
                new() { Name = "Good", Days = ["saturday"], Start = "22:00", Minutes = 60 },
                new() { Name = "Bad day", Days = ["Caturday"], Start = "22:00", Minutes = 60 },
                new() { Name = "Bad time", Days = ["Monday"], Start = "10pm", Minutes = 60 },
                new() { Name = "Bad date", Date = "24/12/2026", Start = "22:00", Minutes = 60 },
                new() { Name = "No length", Days = ["Monday"], Start = "22:00" },
            ],
            NotifyAnyway = ["DiskFree", "Nonsense"],
        };
        var problems = new List<string>();
        var unread   = new List<QuietData.WindowData>();

        var read = QuietData.Read(data, new HashSet<Guid> { Sales }, problems, unread);

        Assert.Equal("Good", Assert.Single(read.Windows).Name);
        Assert.Equal(read.Windows[0].Id, QuietData.Read(data, new HashSet<Guid>()).Windows[0].Id);
        Assert.Equal(5, problems.Count);
        Assert.Equal(5, QuietData.From(read, unread)!.Windows!.Count);
    }

    [Fact]
    public void AWindowForAServerThatWasRemoved_GoesWithIt()
    {
        var quiet = None.With(Window(1, Hr)).With(Window(2)).With(Snooze(null));

        var left = quiet.For(new HashSet<Guid> { Hr });

        Assert.Equal(2, left.Windows.Count);
        Assert.Empty(left.Snoozes);
        Assert.Equal("Patching 2 h", Assert.Single(quiet.For(new HashSet<Guid> { Sales }).Windows).Name);
    }
}
