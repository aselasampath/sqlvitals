using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// The view model of a page (#183): its verdict on the <see cref="PageShell"/> template (#146), and
/// its lifecycle. The page factory makes it the page's <c>DataContext</c> and runs it: it loads when
/// the page is opened (<see cref="OnNavigatedToAsync"/>), reads again on Refresh or its
/// <see cref="RefreshInterval"/>, never twice at once, and cancels what it was reading when the page
/// is left (<see cref="OnNavigatedFrom"/>). A failure is reported once, to the top bar
/// (<see cref="IShellStatus"/>) and in the verdict.
/// </summary>
/// <remarks>
/// Each page's view model derives from it, one file each under <c>ViewModels/Pages</c> (#181); every
/// page reads through its view model since #189.
/// </remarks>
public abstract partial class PageViewModel : ObservableObject, IRefreshable
{
    /// <summary>What the page says first; null until it has read something to judge.</summary>
    [ObservableProperty]
    private PageVerdict? _verdict;

    /// <summary>The last error as one line, or null when it read. The loading bar says it is reading (#117).</summary>
    [ObservableProperty]
    private string? _status;

    /// <summary>
    /// Whether it has read anything yet (#117): its empty grids say "Loading…" during its first read,
    /// and its verdict that a stopped one read nothing. The page factory hands it to the page.
    /// </summary>
    [ObservableProperty]
    private PageLoadState _loadState;

    /// <summary>Reading now: Refresh waits for it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isBusy;

    /// <summary>The timed refresh is paused (the top bar's Pause); Refresh still reads.</summary>
    [ObservableProperty]
    private bool _isPaused;

    /// <summary>
    /// When the timed refresh reads next, for a page that shows it (<see cref="ShowsCountdown"/>):
    /// "12s", "1:05", or "--" while nothing is timed. A page's countdown binds to it (#169).
    /// </summary>
    [ObservableProperty]
    private string _countdown = NoCountdown;

    private const string NoCountdown = "--";

    /// <summary>The countdown while the page reads (#117): its timed reads show no loading bar.</summary>
    internal const string ReadingNow = "⟳";

    private IShellStatus? _shell;
    private IRefreshScheduler? _scheduler;
    private TimeSpan? _refreshInterval;
    private IRefreshSchedule? _schedule;
    private IRefreshSchedule? _countdownTick;
    private bool _showsCountdown;
    private IRefreshSchedule? _soon;
    private readonly List<(TimeSpan Every, Action Tick)> _viewTicks = [];
    private readonly List<IRefreshSchedule> _viewSchedules = [];
    private CancellationTokenSource? _run;
    private PageLifetime? _lifetime;
    private Task _reading = Task.CompletedTask;
    private bool _shown;

    // The read in progress: why it reads, what the loading bar shows of it (#117), and whether the
    // bar's Stop was pressed on it. It has read once (or failed to): its first read is over.
    private PageRead _runRead;
    private IReading _barRead = NoReading.Instance;
    private CancellationTokenSource? _stopped;
    private bool _hasRead;

    // The cache (#257): whether the page always reads live, and whether the read running is live.
    private IPageCachePolicy? _cache;
    private bool _runLive;
    private bool _sourceTicks;
    // The last read that finished used the cache; Refresh pressed during a read waits for it, and
    // reads live once afterwards, shared by every press meanwhile.
    private bool _lastReadUsedCache;
    private Task? _liveAfter;
    // Reading again in the background what the last read showed past its maximum age (#260).
    private CancellationTokenSource? _expiredRun;

    protected PageViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        DataSource = new PageSource(() => SourceClock.GetUtcNow()) { GetLiveCommand = RefreshCommand };
        DataSource.AlwaysLiveChanged += OnAlwaysLiveChanged;
    }

    /// <summary>
    /// Where what the page shows came from (#257): its source chip in the page's header. Hidden
    /// until a read uses something that can be cached.
    /// </summary>
    public PageSource DataSource { get; }

    /// <summary>The clock the chip's ages are counted on; a test sets its own.</summary>
    internal TimeProvider SourceClock { get; set; } = TimeProvider.System;

    /// <summary>Reads again, as the top bar's Refresh and F5 do. While a read runs, it waits for that one instead.</summary>
    public IAsyncRelayCommand RefreshCommand { get; }

    /// <summary>The page's tag in <see cref="PageCatalog"/>, for the log.</summary>
    public string Tag { get; private set; } = string.Empty;

    /// <summary>
    /// Hands the view model what runs its lifecycle; the page factory calls it as it makes the page.
    /// Until then (a page built on its own in a test) nothing is reported and nothing is timed.
    /// </summary>
    /// <param name="lifetime">The page's reads end with it (#167): ended when the page is left.</param>
    /// <param name="cache">Whether the page always shows live data (#257); null, it never does.</param>
    /// <param name="connection">The connection's name, for the source chip's tooltip.</param>
    internal void Connect(string tag, IShellStatus shell, IRefreshScheduler scheduler, PageLifetime? lifetime = null,
                          IPageCachePolicy? cache = null, string? connection = null)
    {
        Tag        = tag;
        _shell     = shell;
        _scheduler = scheduler;
        _lifetime  = lifetime;
        _cache     = cache;
        DataSource.Connection = connection;
        DataSource.ShowAlwaysLive(cache?.IsAlwaysLive(tag) == true);
    }

    // "Always show live data on this page" ticked or cleared in the chip's menu: saved, and ticked reads live now.
    private void OnAlwaysLiveChanged(bool alwaysLive)
    {
        try
        {
            _cache?.SetAlwaysLive(Tag, alwaysLive);
        }
        catch (Exception ex)
        {
            AppLog.Error($"{Tag}: could not save Always show live data", ex);
        }
        if (alwaysLive)
            _ = RefreshAsync();
    }

    /// <summary>
    /// How often the page reads on its own while it is shown and not paused; null for a page that
    /// reads only when opened and on Refresh. Changing it restarts the wait.
    /// </summary>
    protected TimeSpan? RefreshInterval
    {
        get => _refreshInterval;
        set
        {
            _refreshInterval = value;
            Reschedule();
        }
    }

    /// <summary>
    /// The page shows how long until its next timed read: <see cref="Countdown"/> then follows it
    /// every second while the timer runs.
    /// </summary>
    protected bool ShowsCountdown
    {
        get => _showsCountdown;
        set
        {
            _showsCountdown = value;
            Reschedule();
        }
    }

    /// <summary>Reads what the page shows. <paramref name="cancel"/> is cancelled when the page is left.</summary>
    protected abstract Task LoadAsync(CancellationToken cancel);

    /// <summary>
    /// Reads what the page shows, knowing why: a page whose timed read is narrower than its
    /// Refresh (#169) overrides this. <see cref="LoadAsync(CancellationToken)"/> otherwise.
    /// </summary>
    protected virtual Task LoadAsync(PageRead read, CancellationToken cancel) => LoadAsync(cancel);

    /// <summary>The page is on screen: it loads, then its timed refresh starts.</summary>
    public async Task OnNavigatedToAsync()
    {
        _shown = true;
        _lifetime?.Begin();
        StartViewTicks();
        OnShowing();
        await ReadAsync(PageRead.Load);
        Reschedule();
    }

    /// <summary>
    /// The page was left: what it was reading is cancelled, on the server too (#167), and its timer
    /// stops. Reads its code-behind started end with it.
    /// </summary>
    public void OnNavigatedFrom()
    {
        _shown = false;
        _run?.Cancel();
        CancelExpiredRead();
        _lifetime?.End();
        _soon?.Dispose();
        _soon = null;
        StartViewTicks();
        Reschedule();
        OnLeaving();
    }

    /// <summary>Cancels the page's reads, as leaving it does, while it stays on screen: the app is closing (#288).</summary>
    protected void EndReads()
    {
        _run?.Cancel();
        CancelExpiredRead();
        _lifetime?.End();
    }

    /// <summary>
    /// The page was left: a read of the page's own that isn't <see cref="LoadAsync(CancellationToken)"/>
    /// (the history of the row selected) is cancelled here.
    /// </summary>
    protected virtual void OnLeaving() { }

    /// <summary>
    /// The page is about to be shown, before it loads: what it follows only while shown (the
    /// monitoring's alerts) starts here, and stops in <see cref="OnLeaving"/>.
    /// </summary>
    protected virtual void OnShowing() { }

    /// <summary>
    /// Reads again, as the top bar's Refresh and F5 do, and the source chip (#257): from the server,
    /// bypassing the cache and replacing what it holds. While a read runs, it waits for that one
    /// instead; if that one used the cache, one live read follows, however often it was pressed.
    /// </summary>
    [ReportsItsErrors]
    public Task RefreshAsync() =>
        IsBusy && !_runLive && _cache is not null
            ? _liveAfter ??= LiveIfCachedAfterAsync()
            : ReadAsync(PageRead.Refresh, live: true);

    // Joins the read in progress as Refresh always has (the loading bar shows it from now on),
    // then reads the server if what it showed came from the cache.
    private async Task LiveIfCachedAfterAsync()
    {
        try
        {
            await ReadAsync(PageRead.Refresh);
            while (IsBusy)
                await _reading;
        }
        finally
        {
            _liveAfter = null;
        }
        if (_lastReadUsedCache)
            await ReadAsync(PageRead.Refresh, live: true);
    }

    /// <summary>
    /// What the page reads changed (a filter, a range): reads again, after the read in progress if
    /// there is one, since that one reads the old choice. Refresh would only wait for it.
    /// </summary>
    [ReportsItsErrors]
    public Task RereadAsync() => ReadAfterAsync(PageRead.Refresh);

    /// <summary>
    /// Reads once, <paramref name="delay"/> from now, as a timed read: after a change the page
    /// was told of that is saved moments later (an alert). Asked again meanwhile, the wait starts
    /// over, so a burst of changes reads once. Nothing while the page isn't shown.
    /// </summary>
    protected void RefreshSoon(TimeSpan delay)
    {
        _soon?.Dispose();
        _soon = _shown && _scheduler is not null ? _scheduler.Every(delay, ReadSoonAsync) : null;
    }

    private Task ReadSoonAsync()
    {
        _soon?.Dispose();
        _soon = null;
        return ReadAfterAsync(PageRead.Timed);
    }

    /// <summary>
    /// Calls <paramref name="tick"/> every <paramref name="every"/> while the page is shown, paused
    /// or not: for what the page draws from the clock (a "next try in" it works out itself), never
    /// to read. A page no longer needs a <c>DispatcherTimer</c> for it (#169).
    /// </summary>
    protected void WhileShownEvery(TimeSpan every, Action tick)
    {
        _viewTicks.Add((every, tick));
        StartViewTicks();
    }

    // The view ticks run while the page is shown.
    private void StartViewTicks()
    {
        foreach (var schedule in _viewSchedules)
            schedule.Dispose();
        _viewSchedules.Clear();
        if (!_shown || _scheduler is null)
            return;
        foreach (var (every, tick) in _viewTicks)
            _viewSchedules.Add(_scheduler.Every(every, () => { tick(); return Task.CompletedTask; }));
    }

    /// <summary>
    /// Awaits what one of the page's events started that isn't a read (a link, a plan), and reports
    /// what it throws as a failed read is: the top bar and the log (#169). An <c>async void</c>
    /// handler awaits it rather than <paramref name="work"/> itself; a cancellation says nothing.
    /// </summary>
    [ReportsItsErrors]
    public async Task ReportErrorsOf(Task work)
    {
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            // Left, or its server switched: nothing to say.
        }
        catch (Exception ex)
        {
            if (_shell is { } shell)
                shell.ReportError(this, Tag, ex, PageRead.Refresh);
            else
                AppLog.Error($"{Tag}: failed", ex);
        }
    }

    /// <summary>
    /// A read beside the page's own failed (a trend's baseline): the top bar and the log say so as
    /// they do for a timed read, without a message box. What is on screen stays.
    /// </summary>
    /// <param name="source">What failed, in the log: "Waits baseline".</param>
    protected void ReportSideError(string source, Exception exception)
    {
        if (_shell is { } shell)
            shell.ReportError(this, source, exception, PageRead.Timed);
        else
            AppLog.Error($"{source}: failed", exception);
    }

    /// <summary>
    /// What the page shows moved on without a read of its own (a monitoring sample arrived): the
    /// top bar's "As of" is now, as after a timed read.
    /// </summary>
    protected void ReportUpdated() => _shell?.ReportRead(this, PageRead.Timed);

    // A read that must see a change made during the one in progress: waits for it, then reads.
    private async Task ReadAfterAsync(PageRead read, bool live = false)
    {
        while (IsBusy)
            await _reading;
        await ReadAsync(read, live);
    }

    /// <summary>
    /// What the page shows of its rows, or its kind or pause, changed (<see cref="Pages.IPageContext"/>,
    /// <see cref="Pages.IFocusPage"/>): the top bar and the focus banner follow (#186).
    /// </summary>
    protected void ReportContextChanged() => _shell?.ReportContextChanged(this);

    /// <summary>
    /// Pauses or resumes the timed refresh; resuming waits a whole interval again. Resuming a page
    /// already running, or one that can't (<see cref="CanResume"/>), changes nothing.
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (!paused && (!IsPaused || !CanResume))
            return;
        IsPaused = paused;
        Reschedule();
    }

    /// <summary>The timed refresh may be resumed now: a trend showing a past range can't be (#188).</summary>
    protected virtual bool CanResume => true;

    /// <summary>
    /// What the page keeps when it is left, to be put back when its route is opened again (#139):
    /// a tab, a filter. Null keeps nothing; the grids' sort and scrolling are kept by the window.
    /// </summary>
    public virtual object? SaveState() => null;

    /// <summary>Puts back what <see cref="SaveState"/> kept, before the page loads.</summary>
    public virtual void RestoreState(object state) { }

    /// <summary>
    /// The longest one of the page's queries may run, for a page whose reads set their own limit
    /// (<see cref="ExtendedQueries"/>): the loading bar says when it gives up (#117). Null when each
    /// has the Command timeout.
    /// </summary>
    protected virtual TimeSpan? LongestQuery => null;

    /// <summary>The limit of the reads that set a longer one of their own: a large Query Store, the plan cache, system_health's files.</summary>
    protected static readonly TimeSpan ExtendedQueries = TimeSpan.FromSeconds(SqlTarget.ExtendedCommandTimeoutSeconds);

    /// <summary>
    /// The loading bar's Stop (#117): what the page is reading stops, on the server too, its other
    /// reads (a tab, its code-behind's) with it. What it shows stays, and nothing is reported as an error.
    /// </summary>
    public void StopReading()
    {
        if (_run is { IsCancellationRequested: false } run)
        {
            _stopped = run;
            run.Cancel();
        }
        if (_shown)
            _lifetime?.Restart();
    }

    /// <summary>
    /// A part of the page read on its own, on request (a tab, the fragmentation with new criteria):
    /// the loading bar says <paramref name="doing"/> while the user waits (#117), and its Stop runs
    /// <paramref name="stop"/>, which cancels that read alone. Not for a part read within the page's
    /// own read, which the bar already shows.
    /// </summary>
    /// <param name="doing">"Checking fragmentation".</param>
    /// <param name="done">Said to a screen reader when it read: "Fragmentation checked".</param>
    /// <returns><see cref="IReading.Done"/> when it read; disposed however it went.</returns>
    protected IReading ShowReading(string doing, string done, Action stop) =>
        _shell?.ReportReading(this, new ReadingRequest(PageRead.Refresh, doing, done, LongestQuery, stop))
        ?? NoReading.Instance;

    /// <summary>The page couldn't read: the verdict says so. A page whose code-behind says so itself does nothing here.</summary>
    protected virtual void ShowLoadError(Exception exception) => ShowError("this page's data", exception);

    /// <summary>
    /// The page couldn't read what it judges: the verdict says so, with the GRANT that fixes a
    /// missing permission (#167). A read cancelled because the page was left says nothing.
    /// </summary>
    /// <param name="what">"the sessions", "the backup history".</param>
    public void ShowError(string what, Exception error)
    {
        if (error is OperationCanceledException)
            return;
        Verdict = PageVerdict.Unreadable(what, ErrorStatus.Format(error), ErrorStatus.Fix(error));
    }

    // One read at a time: asked again while one runs, the caller waits for that one.
    // Live reads the server, bypassing the cache (#257): Refresh, F5 and the source chip.
    private Task ReadAsync(PageRead read, bool live = false)
    {
        if (IsBusy)
        {
            // Refresh while a timed read runs waits for it: the loading bar shows it from now on.
            if (read != PageRead.Timed && _runRead == PageRead.Timed)
            {
                _runRead = read;
                _barRead = ReportReading(read);
            }
            return _reading;
        }
        var reading = RunAsync(read, live);
        if (!reading.IsCompleted)
            _reading = reading;
        return reading;
    }

    // The loading bar shows an opened page's read and a Refresh, never a timed one (#117).
    private IReading ReportReading(PageRead read) =>
        read == PageRead.Timed || _shell is null
            ? NoReading.Instance
            : _shell.ReportReading(this, new ReadingRequest(read, LongestQuery: LongestQuery, Stop: StopReading));

    private async Task RunAsync(PageRead read, bool live)
    {
        // This read reads it all again: what a background read of expired results would show is about to be replaced.
        CancelExpiredRead();
        using var run = new CancellationTokenSource();
        _run     = run;
        _runRead = read;
        IsBusy   = true;
        _barRead = ReportReading(read);
        // A timed read after a failed first one says nothing: it shows no loading bar either.
        if (!_hasRead && read != PageRead.Timed)
            LoadState = PageLoadState.Loading;
        ShowCountdown();

        // What the read uses is told to its scope by the caching repositories (#257). A page set
        // to always show live data never reads the cache; a live read keeps the cached rows on
        // screen, and the chip says it is getting live data.
        var alwaysLive = _cache?.IsAlwaysLive(Tag) == true;
        DataSource.ShowAlwaysLive(alwaysLive);
        _runLive = live || alwaysLive;
        _lastReadUsedCache = false;
        using var scope = CacheScope.Begin(_runLive, RefreshesExpired);
        if (_runLive)
            DataSource.BeginLive();
        var shown = false;
        IReadOnlyList<CacheKind> expired = [];
        try
        {
            await LoadAsync(read, run.Token);
            if (!run.IsCancellationRequested)
            {
                Status    = null;
                _hasRead  = true;
                LoadState = PageLoadState.Ready;
                _lastReadUsedCache = scope.Summary.OldestCachedUtc is not null;
                ShowSource(ShownSource ?? scope.Summary);
                shown = true;
                _barRead.Done();
                _shell?.ReportRead(this, _runRead);
            }
            else if (ReferenceEquals(_stopped, run))
            {
                // Stopped, and a part of it that says nothing when cancelled (a tab) returned: stopped all the same.
                ShowStopped();
            }
            else
            {
                DataSource.LiveStopped();
            }
        }
        catch (Exception) when (ReferenceEquals(_stopped, run))
        {
            // Stopped from the loading bar: what is on screen stays, and the shell says it stopped.
            ShowStopped();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            // Left while reading: nothing on screen is about it any more.
            DataSource.LiveStopped();
        }
        catch (Exception ex) when (run.IsCancellationRequested)
        {
            // Left, or its connection switched, while a read that couldn't be cancelled failed:
            // logged only, since it describes data no longer on screen.
            DataSource.LiveStopped();
            AppLog.Error($"{Tag}: a read the page had left failed", ex);
        }
        catch (Exception ex)
        {
            // Cached rows stay on screen, and the chip says the live read failed (#257).
            DataSource.LiveFailed();
            Status = ErrorStatus.Format(ex);
            // The verdict says why; Refresh reads again, "Loading…" again meanwhile.
            if (!_hasRead)
                LoadState = PageLoadState.Ready;
            ShowLoadError(ex);
            _shell?.ReportError(this, Tag, ex, _runRead);
        }
        finally
        {
            var left = run.IsCancellationRequested && !ReferenceEquals(_stopped, run);
            KeepPartsRead(shown, scope.Summary, left);
            // Shown past its maximum age (#260), however the read ended: stopped or failed after
            // the page put it on screen, the chip says so, and it is read again all the same.
            if (!left)
            {
                expired = scope.Summary.Expired;
                if (!shown && expired.Count > 0)
                    DataSource.Absorb(new CacheReadSummary([.. scope.Summary.Reads.Where(r => r.Expired)]));
            }
            _barRead.Dispose();
            _barRead = NoReading.Instance;
            if (ReferenceEquals(_run, run))
                _run = null;
            if (ReferenceEquals(_stopped, run))
                _stopped = null;
            _runLive = false;
            IsBusy = false;
            ShowCountdown();
        }
        if (expired.Count > 0 && _shown)
            ExpiredRead = ReadExpiredInBackgroundAsync(expired);
    }

    // ── What was shown past its maximum age (#260) ────────────────────────

    /// <summary>
    /// The page reads again in the background, with <see cref="ReadExpiredAsync"/>, what its read
    /// showed past its maximum age (<see cref="CacheKind.RefreshedInBackground"/>). Without it, such
    /// a kind is never shown expired on the page: it is read live as any other.
    /// </summary>
    protected virtual bool RefreshesExpired => false;

    /// <summary>
    /// Reads <paramref name="expired"/> again from the server and puts what it read on screen,
    /// keeping the selection and filters. Runs after the page's read, while the chip says it is
    /// getting live data; cancelled by the next read, by leaving, or by <paramref name="cancel"/>.
    /// </summary>
    protected virtual Task ReadExpiredAsync(IReadOnlyList<CacheKind> expired, CancellationToken cancel) => Task.CompletedTask;

    /// <summary>The background read of expired results in progress or last run; for tests to wait on.</summary>
    internal Task ExpiredRead { get; private set; } = Task.CompletedTask;

    private async Task ReadExpiredInBackgroundAsync(IReadOnlyList<CacheKind> expired)
    {
        using var run = new CancellationTokenSource();
        _expiredRun = run;
        // Cached rows stay on screen, and the chip says live data is on its way until it arrives.
        DataSource.BeginLive();
        try
        {
            CacheReadSummary used;
            using (var scope = CacheScope.Begin(live: true))
            {
                await ReadExpiredAsync(expired, run.Token);
                used = scope.Summary;
            }
            if (!ReferenceEquals(_expiredRun, run))
                return;
            _expiredRun = null;
            // The page stopped it itself (another choice made meanwhile): nothing new to say.
            if (used.Reads.Count == 0)
                DataSource.LiveStopped();
            var pending = _pendingPart;
            _pendingPart = null;
            DataSource.ShowPart(pending is null ? used : CacheReadSummary.Merge(pending, used));
            TickSource();
        }
        catch (Exception) when (!ReferenceEquals(_expiredRun, run))
        {
            // Another read, or leaving, stopped it: whoever did says what is on screen.
        }
        catch (OperationCanceledException)
        {
            _expiredRun = null;
            DataSource.LiveStopped();
            ShowPendingPart();
        }
        catch (Exception ex)
        {
            // The cached rows stay, and the chip warns that the live read failed.
            _expiredRun = null;
            DataSource.LiveFailed();
            if (_pendingPart is { } pending)
            {
                _pendingPart = null;
                DataSource.Absorb(pending);
            }
            ReportSideError($"{Tag}: reading expired cached data again", ex);
        }
        finally
        {
            if (ReferenceEquals(_expiredRun, run))
                _expiredRun = null;
        }
    }

    // Stops a background read of expired results: the chip goes back to what it said before it,
    // and takes in the parts read on their own meanwhile, which are on screen.
    private void CancelExpiredRead()
    {
        if (_expiredRun is not { } run)
            return;
        _expiredRun = null;
        run.Cancel();
        DataSource.LiveStopped();
        ShowPendingPart();
    }

    private void ShowPendingPart()
    {
        if (_pendingPart is not { } pending)
            return;
        _pendingPart = null;
        DataSource.ShowPart(pending);
        TickSource();
    }

    /// <summary>
    /// The page puts each part on screen as it reads it (#258: Index Health's tabs), so a read that
    /// fails or is stopped partway has still replaced what it read: the chip takes those parts in.
    /// Off, a failed read leaves the chip on the read before, as a page that shows nothing until
    /// it has read everything needs.
    /// </summary>
    protected virtual bool ShowsEachPartAsItIsRead => false;

    // A part read on its own while the page read (#258), held until that read ends.
    private CacheReadSummary? _pendingPart;

    // The read ended: what a read that didn't finish put on screen, and a part read on its own
    // meanwhile that the read didn't read again, are told to the chip.
    private void KeepPartsRead(bool shown, CacheReadSummary read, bool left)
    {
        // A part shown on its own while the read ran (#259), and the read showed nothing: the chip
        // says what is on screen, unless it warns that a live read failed.
        if (_sourceAgain && !shown && DataSource.State is not (PageSourceState.GettingLive or PageSourceState.LiveReadFailed)
            && ShownSource is { } again)
        {
            DataSource.Show(again);
            TickSource();
        }
        _sourceAgain = false;

        var pending = _pendingPart;
        _pendingPart = null;
        if (!shown && !left && ShowsEachPartAsItIsRead)
            DataSource.Absorb(read);
        if (pending is null)
            return;
        if (!shown)
            DataSource.Absorb(pending);
        else if (pending.Reads.Any(p => read.Reads.All(r => r.Kind != p.Kind)))
            DataSource.ShowPart(new CacheReadSummary([.. pending.Reads.Where(p => read.Reads.All(r => r.Kind != p.Kind))]));
        TickSource();
    }

    // Stop from the loading bar ended the read: a first one has read nothing.
    private void ShowStopped()
    {
        DataSource.LiveStopped();
        if (!_hasRead)
            LoadState = PageLoadState.Stopped;
    }

    // The chip follows what the read used (#257); once shown, its age moves on with the clock.
    private void ShowSource(CacheReadSummary summary)
    {
        DataSource.Show(summary);
        TickSource();
    }

    private void TickSource()
    {
        if (DataSource.IsVisible && !_sourceTicks)
        {
            _sourceTicks = true;
            WhileShownEvery(SourceTick, DataSource.Tick);
        }
    }

    /// <summary>
    /// A part of the page was read on its own, outside the page's read (#258): the chip takes in
    /// what it used, in place of what the page's last read said of the same kinds. While the page
    /// reads, it waits for that read to end: dropped if the read read the part again, told then if not.
    /// </summary>
    protected void ShowPartSource(CacheReadSummary part)
    {
        // While expired results are read again (#260), the chip says so until they arrive.
        if (IsBusy || _expiredRun is not null)
        {
            _pendingPart = _pendingPart is null ? part : CacheReadSummary.Merge(_pendingPart, part);
            return;
        }
        DataSource.ShowPart(part);
        TickSource();
    }

    /// <summary>
    /// What the chip says, for a page that shows one part at a time (#259: Query Store's tabs): what
    /// the part on screen used, in place of what the page's read used. Null for the read's.
    /// </summary>
    protected virtual CacheReadSummary? ShownSource => null;

    /// <summary>
    /// The part on screen changed, or was read on its own (#259): the chip says <see cref="ShownSource"/>.
    /// While the page reads, its end does.
    /// </summary>
    protected void ShowSourceAgain()
    {
        if (IsBusy)
        {
            _sourceAgain = true;
            return;
        }
        if (ShownSource is not { } shown)
            return;
        DataSource.Show(shown);
        TickSource();
    }

    // ShowSourceAgain was asked while the page read: done when the read ends, if it didn't show its own.
    private bool _sourceAgain;

    /// <summary>How often a page's ages move on: the chip's, and one a page shows beside a part.</summary>
    protected static readonly TimeSpan SourceTick = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When the result of <paramref name="kind"/> that the read in progress took from the cache
    /// was read from the server (UTC), for a page that says its age (#261: "Checked 20 min ago");
    /// null when it was read live, or outside a read.
    /// </summary>
    protected static DateTime? CachedAt(CacheKind kind) =>
        CacheScope.Current?.Summary.Reads.LastOrDefault(r => r.Kind == kind && r.FromCache)?.AsOfUtc;

    // The timer runs while the page is shown, has an interval and isn't paused; so does its countdown.
    private void Reschedule()
    {
        _schedule?.Dispose();
        _countdownTick?.Dispose();
        _schedule = _shown && !IsPaused && _refreshInterval is { } interval && _scheduler is not null
            ? _scheduler.Every(interval, () => ReadAsync(PageRead.Timed))
            : null;
        _countdownTick = _schedule is not null && _showsCountdown && _refreshInterval > Second
            ? _scheduler!.Every(Second, ShowCountdownAsync)
            : null;
        ShowCountdown();
    }

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private Task ShowCountdownAsync()
    {
        ShowCountdown();
        return Task.CompletedTask;
    }

    // "12s" to the next timed read, ⟳ while one runs (#117), "--" while nothing is timed.
    private void ShowCountdown() =>
        Countdown = _schedule is not { } schedule ? NoCountdown
                  : IsBusy && _countdownTick is not null ? ReadingNow
                  : CountdownText(schedule.Remaining);

    /// <summary>"12s" under a minute, "1:05" from one; whole seconds, rounded up, so it reaches 0s as it reads.</summary>
    internal static string CountdownText(TimeSpan left)
    {
        var seconds = (int)Math.Ceiling(Math.Max(0, left.TotalSeconds));
        return seconds >= 60 ? $"{seconds / 60}:{seconds % 60:00}" : $"{seconds}s";
    }

    // Concurrent: a press while another page opens isn't held back, as before the actions could await.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Act(VerdictAction action) => OnActionAsync(action);

    /// <summary>Puts the verdict, and what its actions do, on the page's shell, with the source chip (#257).</summary>
    public void Attach(PageShell shell)
    {
        shell.SetBinding(PageShell.VerdictProperty, new Binding(nameof(Verdict)) { Source = this });
        shell.VerdictCommand = ActCommand;
        shell.DataSource = DataSource;
    }

    /// <summary>One of the verdict's actions was pressed: one that opens another page (<see cref="INavigator"/>).</summary>
    protected virtual Task OnActionAsync(VerdictAction action)
    {
        OnAction(action);
        return Task.CompletedTask;
    }

    /// <summary>One of the verdict's actions was pressed: one that stays on the page.</summary>
    protected virtual void OnAction(VerdictAction action) { }
}
