using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Monitoring;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Service;
using SqlVitals.Engine.Tracing;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.ViewModels.Pages;

/// <summary>
/// Profiler, SP Trace until #308 (#149, #188, #237, #238): calls streamed from an Extended Events session
/// (<see cref="ISpTraceRepository"/>), of the kinds ticked before Start. A login that couldn't start, read and drop one can't start a
/// trace: the verdict names what it is missing and has the GRANT for it. Opening the page or Refresh
/// reads only that, and never starts a trace: a trace runs a session on the server, so only Start
/// does, and leaving the page drops it. While it runs, the timer polls it. The verdict says what the capture is doing. Each call says what called it
/// and with which values, one row a call whichever events told of it (#308, <see cref="TraceCalls"/>).
/// </summary>
public sealed partial class SpTraceViewModel : PageViewModel
{
    /// <summary>How many calls are kept; the oldest go first.</summary>
    internal const int MaxRowsRetained = 5000;

    private readonly ISpTraceRepository _trace;
    private readonly IResourceQueryRepository _plans;
    private readonly IDialogService _dialogs;

    // Every call kept, oldest first; the grid shows those the filters let through, newest first.
    private readonly SpTraceCallList _calls = new(MaxRowsRetained);

    // What the login may do; null until it has been read, and Start finds out itself.
    private TracePermissionReport? _permissions;

    private TraceSessionStatus _status = TraceSessionStatus.Stopped("SqlVitals_SpTrace");

    // The filters are being reset or refilled: one filtering after, not one per box.
    private bool _filtersHeld;

    // The page was left: a start that finishes after drops its session again.
    private bool _left;

    // Which read is running: a failed poll is said in the top bar only, as before #188.
    private bool _readingTimed;

    public SpTraceViewModel(ISpTraceRepository trace, IResourceQueryRepository plans, IDialogService dialogs)
    {
        _trace   = trace;
        _plans   = plans;
        _dialogs = dialogs;
        ShowsCountdown = true;

        foreach (var box in FilterBoxes)
            box.PropertyChanged += OnFilterBoxChanged;
        UpdateVerdict();
        ApplyFilter();
    }

    // ── What the top bar shows ────────────────────────────────────────────

    /// <summary>Polling: the trace runs. Stopped, nothing moves.</summary>
    public bool IsPolling => RefreshInterval is not null;

    /// <summary>How often a running trace is polled; null while it is stopped.</summary>
    public TimeSpan? PollInterval => RefreshInterval;

    // ── Start and Stop ────────────────────────────────────────────────────

    /// <summary>A trace runs, or is starting: the button reads Stop, and what to capture is locked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeCapture))]
    [NotifyPropertyChangedFor(nameof(TraceButtonText))]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    private bool _isTracing;

    public string TraceButtonText => IsTracing ? "■ Stop" : "● Start";

    // ── What to capture: read as the trace starts, applied on the server (#308) ──

    /// <summary>What to capture can be changed: not while a trace runs.</summary>
    public bool CanChangeCapture => !IsTracing;

    /// <summary>Procedure calls: called directly, or by an EXEC sent as text.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    private bool _captureProcedures = true;

    /// <summary>SQL sent as text, and parameterised queries.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    private bool _captureQueries;

    /// <summary>Each statement a procedure runs.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    private bool _captureStatements;

    /// <summary>Every database's calls, not only the connection's.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptureThisDatabase))]
    private bool _captureAllDatabases;

    public bool CaptureThisDatabase
    {
        get => !CaptureAllDatabases;
        set => CaptureAllDatabases = !value;
    }

    /// <summary>All is offered: not on Azure SQL Database, whose sessions belong to one database.</summary>
    [ObservableProperty]
    private bool _offersAllDatabases = true;

    // What is ticked, for the next Start; and what the running trace was started with.
    private SpTraceOptions Ticked => SpTraceOptions.Default with
    {
        MinDurationMs       = MinDurationMs,
        CurrentDatabaseOnly = !CaptureAllDatabases,
        Procedures          = CaptureProcedures,
        Queries             = CaptureQueries,
        Statements          = CaptureStatements,
    };

    private SpTraceOptions? _started;

    /// <summary>Only calls at least this slow are captured, in ms; read as the trace starts.</summary>
    [ObservableProperty]
    private string _minDurationText = "0";

    internal int MinDurationMs => int.TryParse(MinDurationText.Trim(), out var ms) && ms >= 0 ? ms : 0;

    /// <summary>
    /// Starts the trace, or stops it: the button. It can't be pressed again while a start runs. A
    /// start that fails says so and drops whatever session it left; a stop that fails says the
    /// session may be left on the server.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggleTrace))]
    private Task ToggleTrace() => IsTracing ? StopAsync() : StartAsync();

    // Stop always can; Start, with something ticked, unless the login is known to be missing a permission.
    private bool CanToggleTrace => IsTracing || Ticked.CapturesAnything && _permissions is not { CanCapture: false };

    private async Task StartAsync()
    {
        IsTracing = true;
        _calls.Capture = Ticked;
        _started = _calls.Capture;
        try
        {
            _status = await _trace.StartTraceAsync(_started);
            if (_left)
            {
                // Left while it started: nothing is on screen to stop it.
                await DropAsync();
                return;
            }
            UpdateVerdict();
            Poll(true);
        }
        catch (TracePermissionException ex)
        {
            // Taken away since the page was opened. Nothing was made on the server.
            IsTracing = false;
            ShowPermissions(ex.Report);
        }
        catch (Exception) when (_left)
        {
            // Left while it started, which cancels the start: nothing is on screen to say so,
            // and whatever session it made is dropped.
            await DropAsync();
        }
        catch (Exception ex)
        {
            _dialogs.Warn($"Could not start the trace: {ex.Message}", "Profiler");
            await StopAsync();
        }
    }

    private async Task StopAsync()
    {
        IsTracing = false;
        Poll(false);
        try
        {
            _status = await _trace.StopTraceAsync();
            UpdateVerdict();
        }
        catch (Exception ex)
        {
            _status = _status with { IsRunning = false };
            UpdateVerdict();
            _dialogs.Warn($"The trace stopped, but the event session may not have been dropped: {ex.Message}", "Profiler");
        }
    }

    /// <summary>
    /// The app is closing (#288): stops polling and cancels a poll or a start in flight, without
    /// waiting on the server. Either holds the repository's gate for a full round trip, which
    /// dropping the event session would wait for. A start that finishes anyway drops its session.
    /// </summary>
    public void PrepareForShutdown()
    {
        _left = true;
        Poll(false);
        EndReads();
    }

    protected override void OnShowing() => _left = false;

    // Left: the session would keep collecting on the server after the page is gone, so it is
    // dropped. Nothing is shown about it: the page is gone, and the next start drops any session
    // left behind by name.
    protected override void OnLeaving()
    {
        _left = true;
        Poll(false);
        IsTracing = false;
        if (_status.IsRunning)
            _ = DropAsync();
    }

    private async Task DropAsync()
    {
        try
        {
            _status = await _trace.StopTraceAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Profiler: dropping the session on leaving failed", ex);
        }
    }

    // ── Polling ───────────────────────────────────────────────────────────

    private static readonly int[] Intervals = [1, 2, 3, 5, 10, 15, 30];

    /// <summary>How often a running trace is polled.</summary>
    public IReadOnlyList<string> IntervalNames { get; } = Intervals.Select(s => $"{s}s").ToList();

    [ObservableProperty]
    private int _intervalIndex = 1;   // 2 s, as the session's MAX_DISPATCH_LATENCY

    internal int IntervalSeconds => Intervals[Math.Clamp(IntervalIndex, 0, Intervals.Length - 1)];

    // Another interval: a running trace's wait starts again; a stopped one uses it from the next Start.
    partial void OnIntervalIndexChanged(int value)
    {
        if (IsPolling)
            Poll(true);
        ReportContextChanged();
    }

    // The timer polls the running trace (LoadAsync, timed), and reports a failed poll to the top
    // bar; the trace keeps running.
    private void Poll(bool on)
    {
        RefreshInterval = on ? TimeSpan.FromSeconds(IntervalSeconds) : null;
        OnPropertyChanged(nameof(IsPolling));
        ReportContextChanged();
    }

    protected override Task LoadAsync(CancellationToken cancel) => LoadAsync(PageRead.Refresh, cancel);

    // Opening the page and Refresh read what the login may do, or poll a running trace; the
    // timer polls. Neither starts a trace.
    protected override Task LoadAsync(PageRead read, CancellationToken cancel)
    {
        _readingTimed = read == PageRead.Timed;
        return _status.IsRunning || _readingTimed ? PollOnceAsync(cancel) : LoadPermissionsAsync(cancel);
    }

    protected override void ShowLoadError(Exception exception)
    {
        if (!_readingTimed)
            ShowError(_status.IsRunning ? "the calls" : "the login's permissions", exception);
    }

    private async Task PollOnceAsync(CancellationToken cancel)
    {
        var fresh = await _trace.PollTraceEventsAsync(cancel);
        if (fresh.Count > 0)
        {
            _calls.Add(fresh);
            RefreshFilterChoices();   // and filters them again
        }
        _status = await _trace.GetTraceStatusAsync(cancel);
        UpdateVerdict();
    }

    private async Task LoadPermissionsAsync(CancellationToken cancel) => ShowPermissions(await _trace.CheckTracePermissionsAsync(cancel));

    private void ShowPermissions(TracePermissionReport permissions)
    {
        _permissions = permissions;
        OffersAllDatabases = permissions.AllDatabases;
        if (!permissions.AllDatabases)
            CaptureAllDatabases = false;
        ToggleTraceCommand.NotifyCanExecuteChanged();
        UpdateVerdict();
    }

    // ── The calls ─────────────────────────────────────────────────────────

    /// <summary>The calls the filters let through, newest first.</summary>
    public GridRows<SpTraceCall> Calls { get; } = [];

    [ObservableProperty]
    private SpTraceCall? _selectedCall;

    /// <summary>The newest call stays in view as calls arrive.</summary>
    [ObservableProperty]
    private bool _autoScroll = true;

    /// <summary>A call to scroll into view: the newest, while <see cref="AutoScroll"/> is on.</summary>
    public event Action<SpTraceCall>? ScrollTo;

    /// <summary>A call to show: the verdict's Show the slowest selected it. The page opens it in the drawer.</summary>
    public event Action<SpTraceCall>? ShowRow;

    /// <summary>The calls were cleared: the drawer says to select one again.</summary>
    public event Action? Cleared;

    /// <summary>"No calls captured yet." or "No captured calls match the current filters."; null while some show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsNoCalls))]
    private string? _noCalls;

    public bool ShowsNoCalls => NoCalls is not null;

    /// <summary>"1,204 calls", or "Showing 12 of 1,204" while the filters hide some.</summary>
    [ObservableProperty]
    private string _filterCount = "";

    /// <summary>Every call kept; for tests.</summary>
    internal IReadOnlyList<SpTraceCall> AllCalls => _calls.Rows;

    [RelayCommand]
    private void Clear()
    {
        _calls.Clear();
        RefreshFilterChoices();   // and filters them again
        Cleared?.Invoke();
        UpdateVerdict();
    }

    // ── The filters: on the calls kept, in the app ────────────────────────

    /// <summary>Procedure name or statement text contains it.</summary>
    [ObservableProperty]
    private string _search = "";

    // Each box ticks any of the values seen (#237): a call matches one of them, and every box.
    public MultiFilterChoices Database { get; } = new();
    public MultiFilterChoices Login { get; } = new();
    public MultiFilterChoices ClientApp { get; } = new();
    public MultiFilterChoices Host { get; } = new();
    public MultiFilterChoices Event { get; } = new();

    /// <summary>OK, Error or Abort (#308); a call whose event doesn't say has none.</summary>
    public MultiFilterChoices Result { get; } = new();

    // Each box, and the value of a call it filters on.
    private (MultiFilterChoices Box, Func<SpTraceEvent, string?> Value)[] FilterFields =>
    [
        (Database, c => c.DatabaseName), (Login, c => c.LoginName), (ClientApp, c => c.ClientAppName),
        (Host, c => c.ClientHostName), (Event, c => c.EventName), (Result, c => c.Result),
    ];

    private IEnumerable<MultiFilterChoices> FilterBoxes => FilterFields.Select(f => f.Box);

    [ObservableProperty]
    private string _spidText = "";

    [ObservableProperty]
    private string _minDurationFilterText = "";

    [ObservableProperty]
    private string _minCpuText = "";

    [ObservableProperty]
    private string _minReadsText = "";

    /// <summary>Connection-pool resets are noise for most investigations: hidden by default.</summary>
    [ObservableProperty]
    private bool _hideResets = true;

    /// <summary>
    /// SqlVitals's own calls while the trace runs (#237): the ring buffer read, page refreshes, the
    /// collector service. Hidden by default; told by their application name, so not those of a
    /// connection given its own Application Name.
    /// </summary>
    [ObservableProperty]
    private bool _hideSqlVitals = true;

    /// <summary>
    /// Only the calls the client made (#238): a nested call's time is in its caller's too, so totals
    /// over the grid aren't counted twice. A call whose level isn't known stays.
    /// </summary>
    [ObservableProperty]
    private bool _topLevelOnly;

    /// <summary>The application names SqlVitals's connections and the collector service's show on the server.</summary>
    internal static bool IsSqlVitals(string? clientAppName) =>
        Same(clientAppName, ConnectionSettings.ApplicationName) || Same(clientAppName, CollectorServer.ApplicationName);

    // Any filter changed: the calls are filtered again.
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Search) or nameof(SpidText) or nameof(MinDurationFilterText) or nameof(MinCpuText)
                           or nameof(MinReadsText) or nameof(HideResets) or nameof(HideSqlVitals)
                           or nameof(TopLevelOnly))
        {
            ApplyFilter();
            if (e.PropertyName == nameof(HideSqlVitals))
                UpdateVerdict();
        }
        else if (e.PropertyName is nameof(CaptureProcedures) or nameof(CaptureQueries) or nameof(CaptureStatements) or nameof(CaptureAllDatabases))
            UpdateVerdict();   // says what is ticked
    }

    private void OnFilterBoxChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MultiFilterChoices.Values))
            ApplyFilter();
    }

    /// <summary>Every filter back to how the page opens: nothing hidden but sp_reset_connection and SqlVitals's own calls.</summary>
    [RelayCommand]
    private void ClearFilters() => HoldingFilters(() =>
    {
        Search                = "";
        SpidText              = "";
        MinDurationFilterText = "";
        MinCpuText            = "";
        MinReadsText          = "";
        HideResets            = true;   // back to the default, not "show everything"
        HideSqlVitals         = true;
        TopLevelOnly          = false;
        foreach (var box in FilterBoxes)
            box.Clear();
    });

    // Changes the filters, then filters once.
    private void HoldingFilters(Action change)
    {
        _filtersHeld = true;
        try
        {
            change();
        }
        finally
        {
            _filtersHeld = false;
        }
        ApplyFilter();
    }

    // Each box's values are those in the calls kept, keeping those ticked even if their calls have
    // since gone.
    private void RefreshFilterChoices() => HoldingFilters(() =>
    {
        foreach (var (box, value) in FilterFields)
            box.Replace(AllCalls.Select(c => value(c.Event)));
    });

    private static long? ReadLong(string text) => long.TryParse(text.Trim(), out var n) && n >= 0 ? n : null;

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void ApplyFilter()
    {
        if (_filtersHeld)
            return;

        var search   = Search.Trim();
        var spid     = ReadLong(SpidText);
        var minDur   = ReadLong(MinDurationFilterText);
        var minCpu   = ReadLong(MinCpuText);
        var minReads = ReadLong(MinReadsText);

        IEnumerable<SpTraceCall> query = AllCalls;
        if (search.Length > 0)
            query = query.Where(c => c.Event.ObjectName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
                                     c.Event.Statement?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
        foreach (var (box, value) in FilterFields.Where(f => !f.Box.IsAll))
            query = query.Where(c => box.Matches(value(c.Event)));
        if (spid is not null)                query = query.Where(c => c.Event.SessionId    == spid);
        if (minDur is not null)              query = query.Where(c => c.Event.DurationMs   >= minDur);
        if (minCpu is not null)              query = query.Where(c => c.Event.CpuTimeMs    >= minCpu);
        if (minReads is not null)            query = query.Where(c => c.Event.LogicalReads >= minReads);
        if (HideResets)
            query = query.Where(c => c.Event.ObjectName?.EndsWith("sp_reset_connection", StringComparison.OrdinalIgnoreCase) != true);
        if (HideSqlVitals)
            query = query.Where(c => !IsSqlVitals(c.Event.ClientAppName));
        if (TopLevelOnly)
            query = query.Where(c => !c.Nesting.IsNested);

        // Newest first: the interesting row on a live trace is the one that just arrived.
        var filtered = query.OrderByDescending(c => c.Event.EventTime).ToList();
        var selected = SelectedCall;
        Calls.Replace(filtered);
        SelectedCall = selected is not null && filtered.Contains(selected) ? selected : null;

        NoCalls     = filtered.Count > 0 ? null : AllCalls.Count == 0 ? "No calls captured yet." : "No captured calls match the current filters.";
        FilterCount = filtered.Count == AllCalls.Count ? $"{AllCalls.Count:N0} calls" : $"Showing {filtered.Count:N0} of {AllCalls.Count:N0}";

        if (AutoScroll && filtered.Count > 0)
            ScrollTo?.Invoke(filtered[0]);
    }

    // ── The details drawer's plan ─────────────────────────────────────────

    /// <summary>
    /// The plan can be asked for: a procedure in the connection's database, where it is looked up by
    /// name. Another database's could be a different procedure of the same name.
    /// </summary>
    public bool HasPlan(SpTraceEvent call) =>
        call is { IsQuery: false, ObjectName.Length: > 0 }
        && (!call.IsStatement || call.ObjectName.Contains('.', StringComparison.Ordinal))   // its event doesn't have the schema
        && (call.DatabaseName is null || _permissions is not { Database.Length: > 0 } known || Same(call.DatabaseName, known.Database));

    /// <summary>The cached plan of the procedure a call ran.</summary>
    public Task<string?> PlanOfAsync(string objectName, CancellationToken cancel = default) =>
        _plans.GetObjectQueryPlanAsync(objectName, cancel);

    // ── The verdict ───────────────────────────────────────────────────────

    private void UpdateVerdict() => Verdict = SpTraceVerdict.From(_status, VerdictCalls, _status.IsRunning && _started is not null ? _started : Ticked, _permissions);

    // The calls the verdict speaks of, and Show the slowest picks from: all of them, but SqlVitals's
    // own while they're hidden (#237), or its ring-buffer read would often be the slowest.
    private IReadOnlyList<SpTraceEvent> VerdictCalls => [.. VerdictRows.Select(c => c.Event)];

    private IEnumerable<SpTraceCall> VerdictRows => AllCalls.Where(c => !HideSqlVitals || !IsSqlVitals(c.Event.ClientAppName));

    protected override Task OnActionAsync(VerdictAction action) => action.Key switch
    {
        SpTraceVerdict.Start when CanToggle(on: true) => ToggleTraceCommand.ExecuteAsync(null),
        SpTraceVerdict.Stop when CanToggle(on: false) => ToggleTraceCommand.ExecuteAsync(null),
        SpTraceVerdict.ShowSlowest                    => ShowSlowest(),
        SpTraceVerdict.CheckAgain                     => RefreshAsync(),
        SpTraceVerdict.Grant                          => ShowGrant(),
        _                                             => Task.CompletedTask,
    };

    // The GRANT for what the login is missing, with what else it allows; the DBA runs it.
    private Task ShowGrant()
    {
        if (_permissions is { GrantScript: { } script, Warning: var warning })
            _dialogs.ShowSqlScript(new SqlScript("Permissions to capture calls", warning ?? "", script, "SqlVitalsCapturePermissions.sql"), modal: true);
        return Task.CompletedTask;
    }

    // The verdict's Start or Stop, as the button: not while a start runs, which the button waits for.
    private bool CanToggle(bool on) => IsTracing != on && !ToggleTraceCommand.IsRunning;

    // The verdict's Show the slowest: selected, in view and in the drawer; the
    // filters cleared first if they hide it.
    private Task ShowSlowest()
    {
        if (VerdictRows.OrderByDescending(c => c.Event.DurationMs).ThenByDescending(c => c.Event.EventTime).FirstOrDefault() is not { } slowest)
            return Task.CompletedTask;
        if (!Calls.Contains(slowest))
            ClearFilters();
        if (!Calls.Contains(slowest))
            HoldingFilters(() => (HideResets, HideSqlVitals) = (false, false));   // the defaults hide it too
        SelectedCall = slowest;
        ShowRow?.Invoke(slowest);
        return Task.CompletedTask;
    }
}
