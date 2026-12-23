using System.Collections;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Indexes;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Scripting;
using SqlVitals.Engine.TableStatistics;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.ViewModels.Pages;

/// <summary>
/// Index Health (#150, #187), from the connection's database: the missing indexes SQL Server asks
/// for, the unused ones, those that duplicate another (#292), how each index is used, and the fragmented ones, each with a script to
/// review (nothing is run). Read once and on Refresh; the fragmentation can be read again on its
/// own with other criteria, cancelling a read of it still running. The verdict names the missing
/// indexes asked for most, and the unused ones. An unused or fragmented row links to its table on
/// Table Statistics (#244).
/// </summary>
/// <remarks>
/// Through the cache (#258), every list may come from an earlier read: the chip says so for the
/// page, and the fragmentation's status says how long ago it was scanned. The fragmentation's own
/// Refresh always scans the server.
/// </remarks>
public sealed partial class IndexHealthViewModel(IIndexRepository repo, IServerRepository server, IDialogService dialogs,
                                                 INavigator navigator, TimeProvider? time = null) : PageViewModel
{
    /// <summary>The tabs: missing, unused, duplicates, usage, fragmentation.</summary>
    internal const int MissingTab = 0, UnusedTab = 1, DuplicatesTab = 2, UsageTab = 3, FragmentationTab = 4;

    internal const double DefaultMinFragPct   = 10;
    internal const long   DefaultMinPageCount = 1000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The tab shown.</summary>
    [ObservableProperty]
    private int _tabIndex = MissingTab;

    // ── Missing, unused and usage ─────────────────────────────────────────

    /// <summary>The missing indexes, the highest impact score first (#285).</summary>
    public GridRows<MissingIndex> Missing { get; } = [];

    /// <summary>The missing index in the drawer; kept across a refresh by its table and columns.</summary>
    [ObservableProperty]
    private MissingIndex? _selectedMissing;

    /// <summary>The unused indexes, the most updated first.</summary>
    public GridRows<UnusedIndex> Unused { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenUnusedTableCommand))]
    private UnusedIndex? _selectedUnused;

    /// <summary>The indexes another makes redundant (#292): exact duplicates first, then the largest.</summary>
    public GridRows<DuplicateIndex> Duplicates { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenDuplicateTableCommand))]
    private DuplicateIndex? _selectedDuplicate;

    /// <summary>Why the duplicates couldn't be read; empty when they were. The other tabs are read regardless.</summary>
    [ObservableProperty]
    private string _duplicatesError = string.Empty;

    /// <summary>How each index is read and written.</summary>
    public GridRows<IndexUsagePattern> Usage { get; } = [];

    [ObservableProperty]
    private IndexUsagePattern? _selectedUsage;

    /// <summary>What the CREATE, DROP and maintenance scripts cover: the rows selected, or those shown.</summary>
    public ScriptScope MissingScope { get; } = new("CREATE");
    public ScriptScope UnusedScope { get; } = new("DROP");
    public ScriptScope DuplicatesScope { get; } = new("DROP");
    public ScriptScope FragmentationScope { get; } = new("Maintenance");

    /// <summary>A missing index to show: the verdict's Show it selected it. The view scrolls to it, past a search, and opens the drawer.</summary>
    public event Action<MissingIndex>? ShowRow;

    protected override async Task LoadAsync(CancellationToken cancel)
    {
        // The top bar's Refresh has nowhere to report a validation problem, so it falls back to
        // the defaults, and writes them back into the boxes so the criteria on screen always match
        // the rows in the grid.
        if (FragmentationCriteria() is not { } criteria)
        {
            MinFragText  = DefaultMinFragPct.ToString(CultureInfo.CurrentCulture);
            MinPagesText = DefaultMinPageCount.ToString(CultureInfo.CurrentCulture);
            criteria     = (DefaultMinFragPct, DefaultMinPageCount);
        }

        // Each part goes on screen as soon as it is read (ShowsEachPartAsItIsRead), so the chip can
        // say what a read that failed partway did replace (#258).
        _judged = false;
        var (missing, unused) = await repo.GetIndexHealthAsync(cancel);
        var missingList = missing.ToList();
        var unusedList  = unused.ToList();
        Verdict = IndexHealthVerdict.From(missingList, unusedList, []);
        _judged = true;

        // A refresh keeps each grid's column sort and filter; the order below is only the default.
        var (keptMissing, keptUnused) = (SelectedMissing, SelectedUnused);
        Missing.Replace(missingList.OrderByDescending(m => m.ImpactScore));
        Unused.Replace(unusedList.OrderByDescending(u => u.UserUpdates));
        SelectedMissing = Missing.FirstOrDefault(m => keptMissing is not null && Key(m) == Key(keptMissing));
        SelectedUnused  = Unused.FirstOrDefault(u => keptUnused is not null && Key(u) == Key(keptUnused));

        // On their own, after the two lists above are shown: a verdict without them until they are read.
        var duplicates = await ReadDuplicatesAsync(cancel);
        Verdict = IndexHealthVerdict.From(missingList, unusedList, duplicates);
        var keptDuplicate = SelectedDuplicate;
        Duplicates.Replace(duplicates ?? []);
        SelectedDuplicate = Duplicates.FirstOrDefault(d => keptDuplicate is not null && Key(d) == Key(keptDuplicate));

        var usage     = await repo.GetIndexUsagePatternsAsync(cancel);
        var keptUsage = SelectedUsage;
        Usage.Replace(usage);
        SelectedUsage = Usage.FirstOrDefault(u => keptUsage is not null && Key(u) == Key(keptUsage));

        await CheckOnlineRebuildAsync(cancel);
        await ReadFragmentationAsync(criteria.MinFrag, criteria.MinPages, cancel);
    }

    // The duplicates (#292); null, and why on their tab, when they can't be read: the rest of the page doesn't need them.
    private async Task<List<DuplicateIndex>?> ReadDuplicatesAsync(CancellationToken cancel)
    {
        try
        {
            var duplicates = (await repo.GetDuplicateIndexesAsync(cancel)).ToList();
            DuplicatesError = string.Empty;
            return duplicates;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cancel.IsCancellationRequested)
        {
            DuplicatesError = $"The indexes couldn't be compared: {ex.Message}";
            return null;
        }
    }

    // Whether this read judged the missing and unused indexes. A failed fragmentation read after
    // that is said in its own status and the top bar, and the verdict stays on what was read.
    private bool _judged;

    protected override void ShowLoadError(Exception exception)
    {
        if (!_judged)
            ShowError("the index statistics", exception);
    }

    private static (string, string, string, string?, string?, string?) Key(MissingIndex m) =>
        (m.DatabaseName, m.SchemaName, m.TableName, m.EqualityColumns, m.InequalityColumns, m.IncludedColumns);

    private static (string, string, string, string) Key(UnusedIndex u) => (u.DatabaseName, u.SchemaName, u.TableName, u.IndexName);

    private static (string, string, string, string) Key(DuplicateIndex d) => (d.DatabaseName, d.SchemaName, d.TableName, d.IndexName);

    private static (string, string, string?) Key(IndexUsagePattern u) => (u.DatabaseName, u.TableName, u.IndexName);

    private static (string, string, string, string?, string) Key(IndexFragmentation f) =>
        (f.DatabaseName, f.SchemaName, f.TableName, f.IndexName, f.IndexType);

    protected override void OnAction(VerdictAction action)
    {
        switch (action.Key)
        {
            case IndexHealthVerdict.ShowMissing: ShowTopMissing();     break;
            case IndexHealthVerdict.ShowUnused:  TabIndex = UnusedTab; break;
            case IndexHealthVerdict.ShowDuplicates: TabIndex = DuplicatesTab; break;
        }
    }

    // The verdict's Show it: the Missing Indexes tab, the most valuable selected and in the drawer.
    private void ShowTopMissing()
    {
        TabIndex = MissingTab;
        if (IndexHealthVerdict.Top(Missing) is not { } top)
            return;
        SelectedMissing = top;
        ShowRow?.Invoke(top);
    }

    // ── To the table's sizes and statistics (#244) ────────────────────────

    private Task OpenTable(string database, string schema, string table) =>
        ReportErrorsOf(navigator.GoToAsync("TableStats", new FocusFilter(FocusKind.Table, Table: new TableStatisticsTarget(database, schema, table)), "Index Health"));

    /// <summary>Opens Table Statistics on an unused index's table: <paramref name="row"/>, or the grid's current row.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenUnusedTable))]
    private Task OpenUnusedTable(UnusedIndex? row) =>
        (row ?? SelectedUnused) is { } index ? OpenTable(index.DatabaseName, index.SchemaName, index.TableName) : Task.CompletedTask;

    private bool CanOpenUnusedTable(UnusedIndex? row) => (row ?? SelectedUnused) is not null;

    /// <summary>Opens Table Statistics on a duplicate index's table: <paramref name="row"/>, or the grid's current row.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenDuplicateTable))]
    private Task OpenDuplicateTable(DuplicateIndex? row) =>
        (row ?? SelectedDuplicate) is { } index ? OpenTable(index.DatabaseName, index.SchemaName, index.TableName) : Task.CompletedTask;

    private bool CanOpenDuplicateTable(DuplicateIndex? row) => (row ?? SelectedDuplicate) is not null;

    /// <summary>Opens Table Statistics on a fragmented index's table: <paramref name="row"/>, or the grid's current row.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenFragmentedTable))]
    private Task OpenFragmentedTable(IndexFragmentation? row) =>
        (row ?? SelectedFragmentation) is { } index ? OpenTable(index.DatabaseName, index.SchemaName, index.TableName) : Task.CompletedTask;

    private bool CanOpenFragmentedTable(IndexFragmentation? row) => (row ?? SelectedFragmentation) is not null;

    // ── The scripts: shown for review, never run ──────────────────────────

    // Selected rows if the user picked some, otherwise every row the filter shows, in the grid's
    // current sort order so the script reads like what's on screen. Null takes them as read.
    private static List<T> Scripted<T>(IEnumerable? shown, IEnumerable<T> rows, ScriptScope scope)
    {
        var selected = scope.Selected.OfType<T>().ToHashSet();
        return (shown?.OfType<T>() ?? rows).Where(i => selected.Count == 0 || selected.Contains(i)).ToList();
    }

    /// <summary>The CREATE INDEX script for the missing indexes selected, or those shown.</summary>
    [RelayCommand]
    private void CreateScript(IEnumerable? shown)
    {
        var suggestions = Scripted(shown, Missing, MissingScope);
        if (suggestions.Count == 0) return;

        int covered     = suggestions.Count(s => s.Match == MissingIndexMatch.Covered);
        int extend      = suggestions.Count(s => s.Match == MissingIndexMatch.Extend);
        int notCompared = suggestions.Count(s => s.Match == MissingIndexMatch.NotCompared);
        var notice =
            $"Review before running. {suggestions.Count - covered:N0} index(es) will be created" +
            (covered > 0 ? $"; {covered:N0} that an existing index covers are commented out" : "") +
            (extend > 0 ? $"; for {extend:N0}, the script names an index to consider widening instead" : "") +
            (notCompared > 0 ? $"; {notCompared:N0} couldn't be compared with the existing indexes" : "") +
            ". Every new index slows writes. SqlVitals does not run this script.";

        var now = _time.GetLocalNow().DateTime;
        dialogs.ShowSqlScript(new SqlScript(
            "Create Missing Indexes",
            notice,
            MissingIndexCreateScript.Build(suggestions, now),
            $"CreateMissingIndexes_{now:yyyyMMdd_HHmm}.sql"), modal: true);
    }

    /// <summary>The DROP INDEX script for the unused indexes selected, or those shown.</summary>
    [RelayCommand]
    private void DropScript(IEnumerable? shown)
    {
        var indexes = Scripted(shown, Unused, UnusedScope);
        if (indexes.Count == 0) return;

        // A clustered index is counted as one, unique or not, as the script says why it is skipped (#284).
        int clusteredCount = indexes.Count(UnusedIndexDropScript.IsClustered);
        int uniqueCount    = indexes.Count(i => i.IsUnique && !UnusedIndexDropScript.IsClustered(i));
        var notice =
            $"Review before running. {indexes.Count - uniqueCount - clusteredCount:N0} index(es) will be dropped" +
            (uniqueCount > 0 ? $"; {uniqueCount:N0} unique index(es) are commented out" : "") +
            (clusteredCount > 0 ? $"; {clusteredCount:N0} clustered index(es) are commented out" : "") +
            ". Usage stats reset on every SQL Server restart — confirm the uptime in the script covers a full business cycle. SqlVitals does not run this script.";

        var now = _time.GetLocalNow().DateTime;
        dialogs.ShowSqlScript(new SqlScript(
            "Drop Unused Indexes",
            notice,
            UnusedIndexDropScript.Build(indexes, now),
            $"DropUnusedIndexes_{now:yyyyMMdd_HHmm}.sql"), modal: true);
    }

    /// <summary>The DROP INDEX script for the duplicate indexes selected, or those shown (#292).</summary>
    [RelayCommand]
    private void DropDuplicatesScript(IEnumerable? shown)
    {
        var indexes = Scripted(shown, Duplicates, DuplicatesScope);
        if (indexes.Count == 0) return;

        int dropped  = indexes.Count(i => i.CanDrop);
        int overlaps = indexes.Count(i => i.Redundancy == IndexRedundancy.Overlapping);
        int unique   = indexes.Count - dropped - overlaps;
        var notice =
            $"Review before running. {dropped:N0} exact duplicate(s) will be dropped" +
            (overlaps > 0 ? $"; {overlaps:N0} overlapping index(es) are commented out for review" : "") +
            (unique > 0 ? $"; {unique:N0} unique index(es) are commented out" : "") +
            ". A query that names a dropped index in a hint fails. SqlVitals does not run this script.";

        var now = _time.GetLocalNow().DateTime;
        dialogs.ShowSqlScript(new SqlScript(
            "Drop Duplicate Indexes",
            notice,
            DuplicateIndexDropScript.Build(indexes, now),
            $"DropDuplicateIndexes_{now:yyyyMMdd_HHmm}.sql"), modal: true);
    }

    /// <summary>The ALTER INDEX script for the fragmented indexes selected, or those shown.</summary>
    [RelayCommand]
    private void MaintenanceScript(IEnumerable? shown)
    {
        if (!TryReadScriptThresholds(out var options, out var error, out var invalid))
        {
            SetFragmentationStatus(error, isError: true);
            InvalidField?.Invoke(invalid);
            return;
        }

        var indexes = Scripted(shown, Fragmentation, FragmentationScope);
        if (indexes.Count == 0) return;

        var summary = IndexMaintenanceScript.Summarize(indexes, options);
        var notice =
            $"Review before running. {summary.Rebuild:N0} index(es) will be rebuilt and {summary.Reorganize:N0} reorganized" +
            (summary.Skipped > 0 ? $"; {summary.Skipped:N0} skipped" : "") +
            (options.OnlineRebuild ? ", rebuilds using ONLINE = ON" : "") +
            ". A rebuild without ONLINE = ON locks the table for the whole operation — run this in a maintenance window. SqlVitals does not run this script.";

        var now = _time.GetLocalNow().DateTime;
        dialogs.ShowSqlScript(new SqlScript(
            "Index Maintenance",
            notice,
            IndexMaintenanceScript.Build(indexes, options, now),
            $"IndexMaintenance_{now:yyyyMMdd_HHmm}.sql"), modal: true);
    }

    // ── Fragmentation ─────────────────────────────────────────────────────

    /// <summary>The fragmented indexes the criteria let through.</summary>
    public GridRows<IndexFragmentation> Fragmentation { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFragmentedTableCommand))]
    private IndexFragmentation? _selectedFragmentation;

    /// <summary>The boxes: the fragmentation read's criteria, and the maintenance script's thresholds.</summary>
    [ObservableProperty]
    private string _minFragText = "10";

    [ObservableProperty]
    private string _minPagesText = "1000";

    [ObservableProperty]
    private string _reorganizeText = "5";

    [ObservableProperty]
    private string _rebuildText = "30";

    /// <summary>Which box holds what can't be used, for the view to focus: one of the <c>…Field</c> names.</summary>
    public event Action<string>? InvalidField;

    internal const string MinFragField = nameof(MinFragText), MinPagesField = nameof(MinPagesText),
                          ReorganizeField = nameof(ReorganizeText), RebuildField = nameof(RebuildText);

    /// <summary>
    /// "12 indexes with ≥ 10% fragmentation and ≥ 1,000 pages · updated 09:41:12", "· scanned 3 h
    /// ago" when the scan came from the cache (#258), or what's wrong. The loading bar says it is checking (#117).
    /// </summary>
    [ObservableProperty]
    private string _fragmentationStatus = string.Empty;

    /// <summary>The status is a problem: in red.</summary>
    [ObservableProperty]
    private bool _fragmentationFailed;

    /// <summary>A read of the fragmentation is running: its Refresh waits.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshFragmentationCommand))]
    private bool _readingFragmentation;

    // ONLINE = ON is an edition feature: offering it where the server rejects it would only produce
    // a script that fails. Asked once per page; a new page is made after a connection switch.
    private bool _onlineChecked;

    /// <summary>The server can rebuild online: the box is offered, and ticked.</summary>
    [ObservableProperty]
    private bool _canRebuildOnline;

    [ObservableProperty]
    private bool _onlineRebuild;

    [ObservableProperty]
    private string _onlineRebuildToolTip = "Checking whether this server's edition supports online index rebuilds…";

    private async Task CheckOnlineRebuildAsync(CancellationToken cancel)
    {
        if (_onlineChecked) return;
        _onlineChecked = true;

        try
        {
            if (await server.SupportsOnlineIndexRebuildAsync(cancel))
            {
                CanRebuildOnline     = true;
                OnlineRebuild        = true;
                OnlineRebuildToolTip = "Rebuild rowstore indexes with WITH (ONLINE = ON) so the table stays available. "
                    + "Slower, and it needs more log and tempdb space.";
            }
            else
            {
                OnlineRebuildToolTip = "This server's edition does not support online index rebuilds — "
                    + "the script would fail. Enterprise, Developer, Azure SQL Database and Managed Instance do.";
            }
        }
        catch
        {
            // The edition check failed (server unreachable, permissions, the page left). Leave the
            // box off: a rebuild without ONLINE runs everywhere, one with it does not.
            _onlineChecked = false;
            OnlineRebuildToolTip = "Could not read the server edition, so online rebuilds are not offered. "
                + "Refresh to try again.";
        }
    }

    /// <summary>Reads the fragmentation again with the criteria in the boxes; Enter in either box does too.</summary>
    [RelayCommand(CanExecute = nameof(CanRefreshFragmentation))]
    private Task RefreshFragmentation()
    {
        if (FragmentationCriteria(report: true) is not { } criteria)
            return Task.CompletedTask;
        return ReadFragmentationOnItsOwnAsync(criteria.MinFrag, criteria.MinPages);
    }

    private bool CanRefreshFragmentation() => !ReadingFragmentation;

    // The page's own read is cancelled when the page is left; a failure is said in the status only.
    // The loading bar says it is checking, and its Stop stops only this read (#117). It scans the
    // server, bypassing the cache (#258): it is this part's Refresh.
    private async Task ReadFragmentationOnItsOwnAsync(double minFrag, long minPages)
    {
        using var reading = ShowReading("Checking fragmentation", "Fragmentation checked", StopFragmentation);
        try
        {
            await ReadFragmentationAsync(minFrag, minPages, CancellationToken.None, live: true);
            reading.Done();
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                AppLog.Error("Index Health: reading the fragmentation failed", ex);
        }
    }

    // Cancels the fragmentation read before: another read of it, or leaving the page.
    private CancellationTokenSource? _fragmentationRead;

    // The loading bar's Stop was pressed on the fragmentation read in progress.
    private bool _fragmentationStopped;

    private void StopFragmentation()
    {
        _fragmentationStopped = true;
        _fragmentationRead?.Cancel();
    }

    /// <summary>
    /// Reads only the fragmentation: the other tabs don't depend on these criteria, so they keep
    /// their rows. Says how it went in the status, and throws what failed for the caller.
    /// </summary>
    /// <param name="live">
    /// Scan the server, bypassing the cache (#258). Within the page's read the page's own choice is
    /// used whatever this says: Refresh scans, opening the page may not.
    /// </param>
    private async Task ReadFragmentationAsync(double minFrag, long minPages, CancellationToken cancel, bool live = false)
    {
        _fragmentationRead?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _fragmentationRead    = read;
        _fragmentationStopped = false;
        ReadingFragmentation  = true;
        // The scan has a scope of its own, to say in the status where it came from. The page's read
        // hears of it too; a read of its own tells the chip afterwards.
        var page = CacheScope.Current;
        try
        {
            List<IndexFragmentation> rows;
            CacheReadSummary used;
            using (var part = CacheScope.Begin(page?.Live ?? live))
            {
                rows = (await repo.GetIndexFragmentationAsync(minFrag, minPages, read.Token)).ToList();
                used = part.Summary;
            }
            read.Token.ThrowIfCancellationRequested();

            var kept = SelectedFragmentation;
            Fragmentation.Replace(rows);
            SelectedFragmentation = kept is null ? null : rows.FirstOrDefault(f => Key(f) == Key(kept));
            _fragmentationSummary = $"{rows.Count:N0} index{(rows.Count == 1 ? "" : "es")} with ≥ {minFrag:0.##}% fragmentation " +
                                    $"and ≥ {minPages:N0} pages";
            _scannedUtc = used.Reads.FirstOrDefault(r => r.FromCache)?.AsOfUtc;
            _updated    = _time.GetLocalNow();
            ShowFragmentationAge();

            if (page is not null)
                foreach (var r in used.Reads)
                    page.Record(r);
            else
                ShowPartSource(used);
        }
        catch (OperationCanceledException) when (_fragmentationStopped && ReferenceEquals(_fragmentationRead, read))
        {
            SetFragmentationStatus("Stopped — the grid still shows the previous results.", isError: false);
            throw;
        }
        catch (Exception ex) when (!read.IsCancellationRequested)
        {
            SetFragmentationStatus(ErrorStatus.Format(ex) + " — the grid still shows the previous results.", isError: true);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_fragmentationRead, read))
            {
                _fragmentationRead   = null;
                ReadingFragmentation = false;
            }
        }
    }

    // Missing and unused, usage and the fragmentation each go on screen as they are read (#258).
    protected override bool ShowsEachPartAsItIsRead => true;

    protected override void OnLeaving()
    {
        _fragmentationRead?.Cancel();
    }

    // What the last scan found, and when: from the cache, when it was scanned (UTC); live, when it was read.
    private string? _fragmentationSummary;
    private DateTime? _scannedUtc;
    private DateTimeOffset _updated;
    private bool _ageTicks;

    // "… · scanned 3 h ago" for a scan from the cache (#258), its age moving on while the page is
    // shown; "… · updated 09:41:12" for one read now, as before.
    private void ShowFragmentationAge()
    {
        var when = _scannedUtc is { } scanned
            ? $"scanned {PageSource.AgeText(_time.GetUtcNow().UtcDateTime - DateTime.SpecifyKind(scanned, DateTimeKind.Utc))}"
            : $"updated {_updated:HH:mm:ss}";
        _ageStatus = $"{_fragmentationSummary} · {when}";
        SetFragmentationStatus(_ageStatus, isError: false);
        if (_scannedUtc is not null && !_ageTicks)
        {
            _ageTicks = true;
            WhileShownEvery(SourceTick, TickFragmentationAge);
        }
    }

    // The age moves on only while the status still says it: a problem or a stop said since stays.
    private string? _ageStatus;

    private void TickFragmentationAge()
    {
        if (_scannedUtc is not null && FragmentationStatus == _ageStatus)
            ShowFragmentationAge();
    }

    private void SetFragmentationStatus(string text, bool isError)
    {
        FragmentationStatus = text;
        FragmentationFailed = isError;
    }

    // The criteria in the boxes; null when one can't be used, said in the status when asked to.
    private (double MinFrag, long MinPages)? FragmentationCriteria(bool report = false)
    {
        string error, invalid;
        if (!double.TryParse(MinFragText, NumberStyles.Float, CultureInfo.CurrentCulture, out var minFrag) || minFrag <= 0 || minFrag > 100)
            (error, invalid) = ("Min Frag % must be a number greater than 0 and at most 100.", MinFragField);
        else if (!TryReadMinPages(out var minPages))
            (error, invalid) = ("Min Page Count must be a whole number greater than 0.", MinPagesField);
        else
            return (minFrag, minPages);

        if (report)
        {
            SetFragmentationStatus(error, isError: true);
            InvalidField?.Invoke(invalid);
        }
        return null;
    }

    private bool TryReadMinPages(out long minPages) =>
        long.TryParse(MinPagesText, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out minPages) && minPages > 0;

    /// <summary>
    /// Reads the script thresholds. Min page count is shared with the criteria above: an index too
    /// small to be worth defragmenting is the same index in both places.
    /// </summary>
    private bool TryReadScriptThresholds(out IndexMaintenanceOptions options, out string error, out string invalid)
    {
        options = new IndexMaintenanceOptions();
        (error, invalid) = (string.Empty, string.Empty);

        if (!double.TryParse(ReorganizeText, NumberStyles.Float, CultureInfo.CurrentCulture, out double reorg) || reorg <= 0 || reorg > 100)
        {
            (error, invalid) = ("Reorganize from % must be a number greater than 0 and at most 100.", ReorganizeField);
            return false;
        }

        if (!double.TryParse(RebuildText, NumberStyles.Float, CultureInfo.CurrentCulture, out double rebuild) || rebuild <= 0 || rebuild > 100)
        {
            (error, invalid) = ("Rebuild from % must be a number greater than 0 and at most 100.", RebuildField);
            return false;
        }

        if (rebuild < reorg)
        {
            (error, invalid) = ("Rebuild from % must be at least the reorganize threshold — a rebuild is the heavier fix.", RebuildField);
            return false;
        }

        if (!TryReadMinPages(out var minPages))
        {
            (error, invalid) = ("Min Page Count must be a whole number greater than 0.", MinPagesField);
            return false;
        }

        options = new IndexMaintenanceOptions
        {
            ReorganizeThresholdPercent = reorg,
            RebuildThresholdPercent    = rebuild,
            MinPageCount               = minPages,
            OnlineRebuild              = CanRebuildOnline && OnlineRebuild,
        };
        return true;
    }

    /// <summary>
    /// What a script button covers, which the view tells it: the rows selected, how many the grid
    /// shows and whether a search filters them. The button never claims "all" for a filtered grid.
    /// </summary>
    public sealed partial class ScriptScope(string script) : ObservableObject
    {
        /// <summary>The rows selected in the grid; none means every row shown.</summary>
        public IReadOnlyList<object> Selected { get; private set; } = [];

        /// <summary>The grid shows rows: the button can make a script.</summary>
        [ObservableProperty]
        private bool _hasRows;

        /// <summary>"Generate CREATE Script (all)", "(3 selected)", "(12 shown)".</summary>
        [ObservableProperty]
        private string _buttonText = $"Generate {script} Script";

        /// <summary>What the grid shows now.</summary>
        public void Update(IReadOnlyList<object> selected, int shown, bool filtered)
        {
            Selected   = selected;
            HasRows    = shown > 0;
            ButtonText = $"Generate {script} Script ({(selected.Count > 0 ? $"{selected.Count} selected" : filtered ? $"{shown} shown" : "all")})";
        }
    }
}
