using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.TableStatistics;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.ViewModels.Pages;

/// <summary>
/// Table Statistics (#242): a database's tables, the largest first, and the selected one's indexes
/// with their sizes and usage. Reads when opened and on Refresh, never on a timer. Choosing another
/// database or table cancels what's being read for the last choice, so its answer can't appear for
/// the new one. The filters here are those the box can't hold: the view applies them through
/// <see cref="ShowsTable"/> and <see cref="ShowsIndex"/>, so Copy and export follow the rows shown.
/// Statistics health (#243) is a second read after the sizes, that holds nothing up and costs nothing
/// when it fails. The Statistics tab's state is in <see cref="TableStatisticsDetailsViewModel"/>.
/// A link opens it on a table by name (#244, <see cref="OpenOn"/>); one it can't find is said in
/// <see cref="TargetProblem"/>, and the page goes on with what it can show.
/// Through the cache (#260), the database and table lists show at once, and past their maximum age
/// are read again in the background (<see cref="ReadExpiredAsync"/>) under the selection and filters;
/// a table's indexes and a statistic's histogram read on their own tell the source chip where they came from.
/// </summary>
public sealed partial class TableStatisticsViewModel : PageViewModel
{
    private readonly ITableStatisticsRepository _repo;
    private readonly INavigator _navigator;

    // The answers being waited for: cancelled by the next choice, and by leaving (through the page's read or lifetime).
    private CancellationTokenSource? _tablesRun;
    private CancellationTokenSource? _detailsRun;
    private CancellationTokenSource? _healthRun;

    // The view model is choosing, not the user: nothing is read because of it.
    private bool _holding;

    // The rows in the grid are the chosen database's: until then, an empty grid isn't "no tables".
    private bool _tablesRead;

    // No tables were listed, and the login may not see them all: it can't say there are none.
    private bool _noneVisible;

    // The table to select again on the first read, which the filter may hide from the grid's own memory.
    private int? _restoredTable;

    // Where a link wants the page: until the table is found, or the user chooses something else.
    private TableStatisticsTarget? _target;

    public TableStatisticsViewModel(ITableStatisticsRepository repo, INavigator navigator, IDialogService dialogs, TimeProvider? time = null)
    {
        _repo = repo;
        _navigator = navigator;
        Statistics = new TableStatisticsDetailsViewModel(repo, dialogs, time ?? TimeProvider.System, ShowReading, ReportSideError,
                                                         ShowPartSource, () => DataSource.AlwaysLive);
        Health.Replace(TableStatisticsHealthText.Chips);
        Schema.PropertyChanged += (_, e) => Follow(e, TableFiltersChanged);
        Health.PropertyChanged += (_, e) => Follow(e, TableFiltersChanged);
        IndexType.PropertyChanged += (_, e) => Follow(e, IndexFiltersChanged);
    }

    private static void Follow(PropertyChangedEventArgs e, Action? changed)
    {
        if (e.PropertyName == nameof(MultiFilterChoices.Values))
            changed?.Invoke();
    }

    // ── Opened from a link ────────────────────────────────────────────────

    /// <summary>Why the page isn't on what the link asked for; null when it is, or there was no link.</summary>
    [ObservableProperty]
    private string? _targetProblem;

    /// <summary>
    /// What to open on, before the first read; null forgets it. A plan from another server isn't looked
    /// for, since a table of the same name here would be a different table.
    /// </summary>
    public void OpenOn(TableStatisticsTarget? target)
    {
        TargetProblem = target is { FromAnotherServer: true }
            ? $"This plan came from another server, so {target.FullName} wasn't looked for on this one. Open that server to see it."
            : null;
        _target = target is { FromAnotherServer: true } ? null : target;
    }

    // The database the link asks for, if the page can read it; otherwise says why, and stays on the one it would have shown.
    private string? TargetDatabase(TableDatabases databases)
    {
        if (_target is not { Database: { } wanted } target)
            return null;
        if (TableStatisticsTarget.Named(databases.Names, n => n, wanted) is { } name)
            return name;
        TargetProblem = databases.CanSwitch
            ? $"{target.FullName} is in {wanted}, which this login can't open on this server, or which is offline or gone. Showing {databases.Connected} instead."
            : $"{target.FullName} is in {wanted}. On Azure SQL Database a connection reads only its own database, {databases.Connected}: connect to {wanted} to see it.";
        _target = null;
        return null;
    }

    // The table the link asks for among these rows; says so if it isn't. Asked again on Refresh, in case it has come back.
    private TableSizeRow? TargetRow(IReadOnlyList<TableSizeRow> rows, string database)
    {
        if (_target is not { } target)
            return null;
        var row = TableStatisticsTarget.Named(rows, r => r.Table.FullName, target.FullName);
        TargetProblem = row is not null ? null
            : $"{target.FullName} isn't in {database}. It may have been dropped or renamed, or this login can't see it.";
        return row;
    }

    // ── The database ──────────────────────────────────────────────────────

    /// <summary>The databases offered.</summary>
    public ObservableCollection<string> Databases { get; } = [];

    /// <summary>The database shown; the connection's until another is chosen. Null until the first read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TablesHeader))]
    private string? _selectedDatabase;

    /// <summary>The dropdown shows: false on Azure SQL Database, where the page reads the connected database.</summary>
    [ObservableProperty]
    private bool _canSwitch;

    /// <summary>The database the connection points to.</summary>
    [ObservableProperty]
    private string? _connectedDatabase;

    public string TablesHeader => SelectedDatabase is { } database ? $"Tables in {database}, largest first" : "Tables, largest first";

    // Null reads the connection's own database, the only way on Azure SQL Database.
    private string? DatabaseRead => CanSwitch ? SelectedDatabase : null;

    partial void OnSelectedDatabaseChanged(string? value)
    {
        OnPropertyChanged(nameof(IndexHealthNote));
        if (_holding || value is null)
            return;

        // The user chose: a link's table no longer has a say.
        _target = null;
        TargetProblem = null;

        // What's on screen is about the last database: it goes now, whatever is still being read.
        _tablesRun?.Cancel();
        _healthRun?.Cancel();
        ForgetDatabase();
        ReportContextChanged();
        _ = ReportErrorsOf(RereadAsync());
    }

    // Nothing of the last database stays: its rows, its schemas, or an object id, which means nothing in another.
    private void ForgetDatabase()
    {
        var holding = _holding;
        ShowNoTable();
        _restoredTable = null;
        _tablesRead = false;
        _noneVisible = false;
        HealthProblem = null;
        _holding = true;
        Tables.Replace([]);
        Schema.Clear();
        Schema.Replace([]);
        _holding = holding;
        Verdict = null;
    }

    // ── The tables ────────────────────────────────────────────────────────

    /// <summary>The database's tables, as read; the grid's view filters them.</summary>
    public GridRows<TableSizeRow> Tables { get; } = [];

    /// <summary>The schemas ticked: a filter on the table grid.</summary>
    public MultiFilterChoices Schema { get; } = new();

    /// <summary>A filter on the tables changed: the view applies <see cref="ShowsTable"/> again.</summary>
    public event Action? TableFiltersChanged;

    /// <summary>The filter box above the tables is to be emptied.</summary>
    public event Action? TableSearchCleared;

    /// <summary>A table to scroll into view, past any filter: the verdict's Show it selected it.</summary>
    public event Action<TableSizeRow>? ShowRow;

    /// <summary>The Statistics health chips ticked. A table whose health hasn't arrived matches none.</summary>
    public MultiFilterChoices Health { get; } = new();

    public bool HasTableFilters => Schema.Values is not null || Health.Values is not null;

    public bool ShowsTable(object row) => row is TableSizeRow table && Schema.Matches(table.SchemaName) && Health.Matches(table.HealthText);

    /// <summary>What couldn't be read of the Statistics health, and the fix. The sizes aren't touched.</summary>
    [ObservableProperty]
    private string? _healthProblem;

    /// <summary>How far the Statistics health has got; null when it's not being read.</summary>
    [ObservableProperty]
    private string? _healthProgress;

    /// <summary>A batch of Statistics health arrived, or the read ended: what the view has from the rows' text is old.</summary>
    public event Action? TableHealthArrived;

    /// <summary>Why the table grid is empty; null when it shows rows.</summary>
    [ObservableProperty]
    private string? _noTablesText;

    /// <summary>How many rows the table grid shows now, after every filter: the view tells it.</summary>
    public void TablesShown(int shown)
    {
        NoTablesText = shown > 0 || !_tablesRead ? null
            : Tables.Count > 0 && _healthRun is not null && Health.Values is not null ? "Reading Statistics health: tables show here as they're rated."
            : Tables.Count > 0 ? "No tables match the filters."
            : _noneVisible ? "This login can't see any tables in this database."
            : "This database has no user tables.";
    }

    /// <summary>Every filter on the table grid off. The table selected stays selected.</summary>
    [RelayCommand]
    private void ClearTableFilters()
    {
        Schema.Clear();
        Health.Clear();
        TableSearchCleared?.Invoke();
    }

    // ── The selected table ────────────────────────────────────────────────

    /// <summary>
    /// The table whose details show. The view sets it from the grid only when a row is chosen, so a
    /// filter that hides the row, which clears the grid's selection, doesn't change it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedText), nameof(IdentityLine), nameof(IdentityNote), nameof(IdentityLevel))]
    private TableSizeRow? _selectedTable;

    public bool HasSelection => SelectedTable is not null;

    /// <summary>The selected table's identity column and how much is left (#291).</summary>
    public string? IdentityLine => SelectedTable?.IdentityLine;

    /// <summary>The same, and what to do when that's little.</summary>
    public string? IdentityNote => SelectedTable?.IdentityNote;

    public IdentityLevel IdentityLevel => SelectedTable?.IdentityLevel ?? IdentityLevel.Fine;

    /// <summary>The Statistics tab: what it holds, for the table selected.</summary>
    public TableStatisticsDetailsViewModel Statistics { get; }

    /// <summary>The Statistics tab's place among the tabs.</summary>
    public const int StatisticsTab = 1;

    /// <summary>The tab chosen; Sizes is 0. The Statistics tab reads only once it's shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStatistics))]
    private int _detailTab;

    public bool ShowsStatistics => DetailTab == StatisticsTab;

    partial void OnDetailTabChanged(int value)
    {
        Statistics.IsShowing = value == StatisticsTab;
        if (!_holding && Statistics.NeedsRead)
            _ = ReportErrorsOf(Statistics.ReadWithBarAsync());
    }

    public string SelectedText => SelectedTable is { } row ? $"Selected {row.Table.FullName}" : "";

    partial void OnSelectedTableChanged(TableSizeRow? value)
    {
        if (_holding)
            return;
        _target = null;
        TargetProblem = null;
        if (value is null)
            ShowNoTable();
        else
            _ = ReportErrorsOf(ReadChosenTableAsync(value));
    }

    /// <summary>Its indexes, as read; the grid's view filters them.</summary>
    public GridRows<TableIndexRow> Indexes { get; } = [];

    /// <summary>The whole table's space, whatever the index grid's filters hide.</summary>
    [ObservableProperty]
    private IReadOnlyList<SpaceBarPart> _spaceBar = [];

    [ObservableProperty]
    private string _dataText = TableSpace.Unknown;

    [ObservableProperty]
    private string _indexesText = TableSpace.Unknown;

    [ObservableProperty]
    private string _totalText = TableSpace.Unknown;

    [ObservableProperty]
    private string _rowsText = TableSpace.Unknown;

    /// <summary>What couldn't be read of this table, or that it's locked; null when all of it was.</summary>
    [ObservableProperty]
    private string? _detailProblem;

    /// <summary>Since when the reads and writes count.</summary>
    [ObservableProperty]
    private string _usageNote = "";

    /// <summary>Index Health reads the connection's database: said when another one is shown here.</summary>
    public string? IndexHealthNote =>
        CanSwitch && SelectedDatabase is { } shown && ConnectedDatabase is { } connected && shown != connected
            ? $"Index Health reads the connection's database, {connected}, not {shown}."
            : null;

    /// <summary>The index types ticked: a filter on the index grid.</summary>
    public MultiFilterChoices IndexType { get; } = new();

    /// <summary>Only the indexes flagged as costing more than they give.</summary>
    [ObservableProperty]
    private bool _flaggedOnly;

    partial void OnFlaggedOnlyChanged(bool value) => IndexFiltersChanged?.Invoke();

    /// <summary>A filter on the indexes changed: the view applies <see cref="ShowsIndex"/> again.</summary>
    public event Action? IndexFiltersChanged;

    /// <summary>The filter box above the indexes is to be emptied.</summary>
    public event Action? IndexSearchCleared;

    public bool HasIndexFilters => IndexType.Values is not null || FlaggedOnly;

    public bool ShowsIndex(object row) =>
        row is TableIndexRow index && IndexType.Matches(index.Type) && (!FlaggedOnly || index.IsCostly);

    /// <summary>Why the index grid is empty; null when it shows rows.</summary>
    [ObservableProperty]
    private string? _noIndexesText;

    /// <summary>How many rows the index grid shows now, after every filter: the view tells it.</summary>
    public void IndexesShown(int shown) =>
        NoIndexesText = shown > 0 || Indexes.Count == 0 ? null : "No indexes match the filters.";

    /// <summary>Every filter on the index grid off.</summary>
    [RelayCommand]
    private void ClearIndexFilters()
    {
        IndexType.Clear();
        FlaggedOnly = false;
        IndexSearchCleared?.Invoke();
    }

    /// <summary>A flagged index's link.</summary>
    [RelayCommand]
    private Task OpenIndexHealth() => ReportErrorsOf(_navigator.GoToAsync("IndexHealth"));

    // ── Reading ───────────────────────────────────────────────────────────

    protected override async Task LoadAsync(CancellationToken cancel)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _tablesRun = run;
        _healthRun?.Cancel();
        try
        {
            ShowDatabases(await _repo.GetTableDatabasesAsync(run.Token));
            var list = await _repo.GetTableSizesAsync(DatabaseRead, run.Token);
            run.Token.ThrowIfCancellationRequested();
            await ShowTablesAsync(list, run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            // Another database was chosen: its read follows this one, and says what there is.
        }
        finally
        {
            if (ReferenceEquals(_tablesRun, run))
                _tablesRun = null;
        }
    }

    protected override void ShowLoadError(Exception exception) => ShowError($"the tables in {SelectedDatabase ?? "this database"}", exception);

    // The database and table lists are shown past their maximum age, and read again here (#260).
    protected override bool RefreshesExpired => true;

    /// <summary>
    /// The database or table list was shown from the cache past its maximum age (#260): read again
    /// now, and put on screen under the selection and filters, which stay. Another database chosen
    /// meanwhile stops it, as it stops the page's own read.
    /// </summary>
    protected override async Task ReadExpiredAsync(IReadOnlyList<CacheKind> expired, CancellationToken cancel)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _tablesRun = run;
        try
        {
            var database = SelectedDatabase;
            if (expired.Contains(CacheKind.TableDatabases))
            {
                var databases = await _repo.GetTableDatabasesAsync(run.Token);
                run.Token.ThrowIfCancellationRequested();
                ShowDatabases(databases);
            }
            if (SelectedDatabase != database)
            {
                // The database shown has gone: the one shown now, as on opening.
                var list = await _repo.GetTableSizesAsync(DatabaseRead, run.Token);
                run.Token.ThrowIfCancellationRequested();
                await ShowTablesAsync(list, run.Token);
            }
            else if (expired.Contains(CacheKind.TableSizes))
            {
                var list = await _repo.GetTableSizesAsync(DatabaseRead, run.Token);
                run.Token.ThrowIfCancellationRequested();
                ShowRefreshedTables(list);
            }
        }
        finally
        {
            if (ReferenceEquals(_tablesRun, run))
                _tablesRun = null;
        }
    }

    // The table list read again in the background (#260): its rows replace the old ones under the
    // selection and filters. Health already rated carries over; the tables not yet rated are rated
    // now. The table selected stays selected, and its details aren't read again.
    private void ShowRefreshedTables(TableSizeList list)
    {
        var database = SelectedDatabase ?? ConnectedDatabase ?? "";
        Verdict = TableStatisticsVerdict.From(database, list.Tables, list.Failures);

        // What is still being rated is about the old rows: stopped, and what it hadn't rated is rated again below.
        _healthRun?.Cancel();
        var largest = list.Tables.Max(t => t.TotalPages) ?? 0;
        var rated = Tables.Where(r => r.Health is not null).ToDictionary(r => r.Table.ObjectId, r => r.Health!);
        var rows = list.Tables.Select(t => new TableSizeRow(t, largest)).ToList();
        foreach (var row in rows)
            if (rated.TryGetValue(row.Table.ObjectId, out var health))
                row.ShowHealth(health);

        var selected = SelectedTable?.Table.ObjectId;
        TableSizeRow? again;
        _holding = true;
        try
        {
            _noneVisible = list.Failures.Any(f => f.What == TableReadFailure.Names);
            Schema.Replace(rows.Select(r => r.SchemaName));
            Tables.Replace(rows);
            again = rows.FirstOrDefault(r => r.Table.ObjectId == selected);
            SelectedTable = again;
        }
        finally
        {
            _holding = false;
        }

        // Every table rated already: what the rating said (a missing permission) stays said.
        if (rows.Where(r => r.Health is null).ToList() is { Count: > 0 } unrated)
            StartHealth(unrated);
        TableHealthArrived?.Invoke();
        // The table selected has gone since: its details go too.
        if (again is null && selected is not null)
            ShowNoTable();
    }

    protected override void OnLeaving()
    {
        _detailsRun?.Cancel();
        _healthRun?.Cancel();
        Statistics.Cancel();
    }

    private void ShowDatabases(TableDatabases databases)
    {
        _holding = true;
        try
        {
            ConnectedDatabase = databases.Connected;
            CanSwitch = databases.CanSwitch;
            var wanted = TargetDatabase(databases)
                      ?? (SelectedDatabase is { } kept && databases.Names.Contains(kept) ? kept : databases.Connected);
            if (SelectedDatabase is not null && wanted != SelectedDatabase)
                ForgetDatabase();
            if (!Databases.SequenceEqual(databases.Names))
            {
                Databases.Clear();
                foreach (var name in databases.Names)
                    Databases.Add(name);
            }
            SelectedDatabase = wanted;
        }
        finally
        {
            _holding = false;
        }
        OnPropertyChanged(nameof(IndexHealthNote));
    }

    private async Task ShowTablesAsync(TableSizeList list, CancellationToken cancel)
    {
        var database = SelectedDatabase ?? ConnectedDatabase ?? "";
        Verdict = TableStatisticsVerdict.From(database, list.Tables, list.Failures);

        var largest = list.Tables.Max(t => t.TotalPages) ?? 0;
        var rows = list.Tables.Select(t => new TableSizeRow(t, largest)).ToList();

        // The grid clears its selection as the rows go: the choice is noted first, and made again.
        var target = _target;
        var targetRow = TargetRow(rows, database);
        var selected = targetRow?.Table.ObjectId ?? _restoredTable ?? SelectedTable?.Table.ObjectId;
        _restoredTable = null;
        _holding = true;
        TableSizeRow? again;
        try
        {
            if (targetRow is not null)
            {
                // Found: it opens where the link said, once. A Refresh from here keeps what the user has chosen since.
                _target = null;
                DetailTab = target?.Statistics is null ? 0 : StatisticsTab;
            }
            _tablesRead = true;
            _noneVisible = list.Failures.Any(f => f.What == TableReadFailure.Names);
            Schema.Replace(rows.Select(r => r.SchemaName));
            Tables.Replace(rows);
            again = rows.FirstOrDefault(r => r.Table.ObjectId == selected);
            SelectedTable = again;
        }
        finally
        {
            _holding = false;
        }

        // Started before anything is awaited, and not awaited: the sizes are on screen, and the page has read.
        StartHealth(rows);

        if (targetRow is not null)
            ShowRow?.Invoke(targetRow);

        if (again is null)
        {
            ShowNoTable();
            return;
        }
        Statistics.ChooseTable(again.Table, DatabaseRead, database);
        if (targetRow is not null && target?.Statistics is { } statistics)
            Statistics.Want(statistics);
        await Task.WhenAll(ReadDetailsAsync(again, cancel), Statistics.ReadIfShowingAsync(cancel));
    }

    // ── Statistics health ─────────────────────────────────────────────────

    /// <summary>Tables asked for at a time: each answer shows as it comes.</summary>
    internal const int HealthBatch = 50;

    private void StartHealth(IReadOnlyList<TableSizeRow> rows)
    {
        _healthRun?.Cancel();
        HealthProblem = null;
        if (rows.Count == 0)
            return;
        var run = new CancellationTokenSource();
        _healthRun = run;
        // The grid said what its filters left before this read began: with a chip ticked, that's now "reading".
        if (Health.Values is not null)
            TableFiltersChanged?.Invoke();
        _ = ReportErrorsOf(ReadHealthAsync(rows, DatabaseRead, run));
    }

    private async Task ReadHealthAsync(IReadOnlyList<TableSizeRow> rows, string? database, CancellationTokenSource run)
    {
        var byId = rows.ToDictionary(r => r.Table.ObjectId);
        var failures = new List<TableReadFailure>();
        var done = 0;
        ShowHealthProgress(0, rows.Count);
        try
        {
            foreach (var batch in rows.OrderByDescending(r => r.TotalPages ?? -1).Chunk(HealthBatch))
            {
                var answer = await _repo.GetTableStatisticsHealthAsync(database, batch.Select(r => r.Table.ObjectId).ToList(), run.Token);
                if (run.IsCancellationRequested)
                    return;

                foreach (var health in answer.Tables)
                    if (byId.TryGetValue(health.ObjectId, out var row))
                        row.ShowHealth(health);

                foreach (var failure in answer.Failures)
                    if (!failures.Any(f => f.What == failure.What && f.Explanation == failure.Explanation))
                        failures.Add(failure);
                HealthProblem = failures.Count == 0 ? null : string.Join(' ', failures.Select(TableStatisticsVerdict.Describe));

                // The login isn't allowed to read any of the largest tables: the rest aren't asked for (#244). A grant on a
                // smaller one still works on its own Statistics tab. Having read any table, it goes on: its grants differ.
                if (done == 0 && answer.Tables.Count > 0 && answer.Failures.Any(f => f.IsDenied)
                    && answer.Tables.All(t => t.State == StatisticsHealthState.NotReadable))
                {
                    foreach (var row in rows.Where(r => r.Health is null))
                        row.ShowHealth(new TableStatisticsHealth(row.Table.ObjectId, StatisticsHealthState.NotReadable, null, null, null));
                    HealthProblem = "Statistics health stopped: this login can't read the statistics of the largest tables, so the rest weren't asked for and show a dash. "
                                  + "A table's Statistics tab still reads what its own grant allows. " + HealthProblem;
                    if (Health.Values is not null)
                        TableFiltersChanged?.Invoke();
                    return;
                }

                done += batch.Length;
                ShowHealthProgress(done, rows.Count);
                if (Health.Values is not null)
                    TableFiltersChanged?.Invoke();
                TableHealthArrived?.Invoke();
            }
        }
        catch (Exception) when (run.IsCancellationRequested)
        {
            // Refresh, another database, or leaving: the rest stays blank, and whoever cancelled reads again if it reads.
        }
        catch (Exception ex)
        {
            HealthProblem = "Statistics health wasn't read for every table. " + ErrorStatus.Format(ex)
                          + (ErrorStatus.Fix(ex) is { } fix ? $"\nA DBA can grant it once:\n{fix}" : "");
            ReportSideError("Table Statistics health", ex);
        }
        finally
        {
            if (ReferenceEquals(_healthRun, run))
            {
                _healthRun = null;
                HealthProgress = null;
                TableHealthArrived?.Invoke();
            }
            run.Dispose();
        }
    }

    private void ShowHealthProgress(int done, int total) =>
        HealthProgress = string.Format(CultureInfo.CurrentCulture, "Rating statistics: {0:N0} of {1:N0} tables", done, total);

    // The user chose a table: the loading bar shows its read, and its Stop ends it.
    private async Task ReadChosenTableAsync(TableSizeRow row)
    {
        Statistics.ChooseTable(row.Table, DatabaseRead, SelectedDatabase ?? ConnectedDatabase ?? "");
        using var reading = Statistics.IsShowing
            ? ShowReading("Reading the table's indexes and statistics", "Indexes and statistics read", StopChosenTable)
            : ShowReading("Reading the table's indexes", "Indexes read", StopChosenTable);
        var read = await Task.WhenAll(ReadDetailsAsync(row, CancellationToken.None), Statistics.ReadIfShowingAsync(CancellationToken.None));
        if (read.All(done => done))
            reading.Done();
    }

    private void StopChosenTable()
    {
        _detailsRun?.Cancel();
        Statistics.Cancel();
    }

    // True when it read: not when another choice cancelled it, or it failed.
    private async Task<bool> ReadDetailsAsync(TableSizeRow row, CancellationToken cancel)
    {
        _detailsRun?.Cancel();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _detailsRun = run;
        ShowFigures(row.Table);
        var page = CacheScope.Current;
        try
        {
            TableIndexList list;
            CacheReadSummary used;
            using (var part = CacheScope.Begin(page?.Live ?? DataSource.AlwaysLive))
            {
                list = await _repo.GetTableIndexesAsync(DatabaseRead, row.Table.ObjectId, run.Token);
                used = part.Summary;
            }
            if (run.IsCancellationRequested)
            {
                ShowStopped(row, run);
                return false;
            }
            ShowDetails(row.Table, list);
            TellChip(page, used);
            return true;
        }
        catch (Exception ex) when (run.IsCancellationRequested || ex is OperationCanceledException)
        {
            // Another choice was made, the page left, or the loading bar's Stop was pressed.
            ShowStopped(row, run);
            return false;
        }
        catch (Exception ex)
        {
            Clear(row.Table);
            DetailProblem = ErrorStatus.Format(ex) + (ErrorStatus.Fix(ex) is { } fix ? $"\nA DBA can grant it once:\n{fix}" : "");
            ReportSideError("Table Statistics indexes", ex);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_detailsRun, run))
                _detailsRun = null;
        }
    }

    // Where a part read on its own came from (#260): the page's read hears of it when it is within
    // one; otherwise the chip takes it in, in place of the same kinds read before.
    private void TellChip(CacheScope? page, CacheReadSummary used)
    {
        if (page is not null)
            foreach (var read in used.Reads)
                page.Record(read);
        else
            ShowPartSource(used);
    }

    // Cancelled with no other choice made: the loading bar's Stop. Its grid is empty, and this says why.
    private void ShowStopped(TableSizeRow row, CancellationTokenSource run)
    {
        if (ReferenceEquals(_detailsRun, run) && ReferenceEquals(SelectedTable, row))
            DetailProblem = "Not read: it was stopped before it finished. Refresh (F5) to read again.";
    }

    // A table was chosen: what the list knows of it shows now, and last table's indexes go.
    private void ShowFigures(TableSize table)
    {
        Clear(table);
        DataText    = TableSpace.SizeText(table.DataPages);
        IndexesText = TableSpace.SizeText(table.IndexPages);
        TotalText   = table.IsLocked ? "Locked" : TableSpace.SizeText(table.TotalPages);
        RowsText    = Count(table.RowsInTable);
    }

    private void Clear(TableSize? table)
    {
        Indexes.Replace([]);
        SpaceBar = [];
        DetailProblem = null;
        UsageNote = "";
        NoIndexesText = null;
        if (table is null)
            DataText = IndexesText = TotalText = RowsText = TableSpace.Unknown;
    }

    private void ShowNoTable()
    {
        _detailsRun?.Cancel();
        var holding = _holding;
        _holding = true;
        SelectedTable = null;
        _holding = holding;
        Clear(null);
        Statistics.ChooseTable(null, DatabaseRead, SelectedDatabase ?? ConnectedDatabase ?? "");
    }

    private void ShowDetails(TableSize table, TableIndexList list)
    {
        // A table always has a row in sys.indexes, its heap at least: none, and it has gone since the list was read.
        if (list.Indexes.Count == 0)
        {
            DetailProblem = $"{table.FullName} is no longer in this database. Refresh reads the list again.";
            return;
        }

        var known = list.Indexes.All(i => i.ReservedPages is not null);
        var data = known ? list.Indexes.Where(i => i.IsData).Sum(i => i.ReservedPages!.Value) : (long?)null;
        var other = known ? list.Indexes.Where(i => !i.IsData).Sum(i => i.ReservedPages!.Value) : (long?)null;
        var total = data + other;

        IndexType.Replace(list.Indexes.Select(i => TableSpace.TypeText(i.Type)));
        Indexes.Replace(list.Indexes.Select(i => new TableIndexRow(i, total ?? 0)).ToList());
        SpaceBar = total > 0 ? Parts(list.Indexes, total.Value) : [];

        if (known)
        {
            DataText    = TableSpace.SizeText(data);
            IndexesText = TableSpace.SizeText(other);
            TotalText   = TableSpace.SizeText(total);
            if (list.Indexes.FirstOrDefault(i => i.IsData)?.RowsInIndex is { } rows)
                RowsText = Count(rows);
        }
        else if (list.IsLocked)
        {
            DataText = IndexesText = RowsText = TableSpace.Unknown;
            TotalText = "Locked";
        }

        var problems = list.Failures.Select(TableStatisticsVerdict.Describe).ToList();
        if (list.IsLocked)
            problems.Insert(0, $"{table.FullName} is under a schema change, so its sizes can't be read now. Refresh reads them again.");
        DetailProblem = problems.Count == 0 ? null : string.Join(' ', problems);

        UsageNote = list.ServerStarted is { } started
            ? string.Format(CultureInfo.CurrentCulture, "Reads and writes count since the server restarted on {0:yyyy-MM-dd HH:mm}, and start again from 0 when it next does. A clustered index is the table's data, so it counts as data.", started)
            : "Reads and writes count since the server last restarted. A clustered index is the table's data, so it counts as data.";
    }

    private static List<SpaceBarPart> Parts(IReadOnlyList<TableIndexSize> indexes, long total) =>
        indexes.Where(i => i.ReservedPages > 0)
               .OrderBy(i => i.IsData ? 0 : 1)
               .ThenByDescending(i => i.ReservedPages)
               .Select(i =>
               {
                   var share = (double)i.ReservedPages!.Value / total;
                   var name = i.IsData ? $"Data ({i.Name ?? "heap"})" : i.Name;
                   return new SpaceBarPart(share,
                       string.Format(CultureInfo.CurrentCulture, "{0}: {1} ({2:0.0} %)", name, TableSpace.SizeText(i.ReservedPages), share * 100),
                       i.IsData ? SpaceBarPart.Kinds.Data : TableSpace.IsCostly(i) ? SpaceBarPart.Kinds.Costly : SpaceBarPart.Kinds.Index);
               })
               .ToList();

    private static string Count(long? value) =>
        value is { } known ? known.ToString("N0", CultureInfo.CurrentCulture) : TableSpace.Unknown;

    // The verdict's Show it: the largest table, or the one running out of identity numbers, past any filter that hides it.
    protected override void OnAction(VerdictAction action)
    {
        var tables = Tables.Select(t => t.Table);
        var wanted = action.Key switch
        {
            TableStatisticsVerdict.ShowLargest => TableStatisticsVerdict.Largest(tables),
            TableStatisticsVerdict.ShowFullest => IdentityRange.Fullest(tables)?.Table,
            _ => null,
        };
        if (wanted is null || Tables.FirstOrDefault(t => ReferenceEquals(t.Table, wanted)) is not { } row)
            return;
        // Its identity column is on the Sizes tab.
        if (action.Key == TableStatisticsVerdict.ShowFullest)
            DetailTab = 0;
        SelectedTable = row;
        ShowRow?.Invoke(row);
    }

    // ── Coming back ───────────────────────────────────────────────────────

    private sealed record Saved(string? Database, IReadOnlyList<string> Schemas, IReadOnlyList<string> Types, bool Flagged, int? Table,
                                IReadOnlyList<string> HealthChips, int Tab, string? StatisticsName, string StepChoice, bool LogScale, bool FullScan);

    private static List<string> Ticked(MultiFilterChoices box) => box.Items.Where(i => i.IsChecked).Select(i => i.Value).ToList();

    private static void Tick(MultiFilterChoices box, IReadOnlyList<string> values)
    {
        box.Replace(values);
        foreach (var item in box.Items)
            item.IsChecked = true;
    }

    /// <summary>The database, the filters the view can't keep, and the table selected: the filter may hide it from the grid.</summary>
    public override object? SaveState() =>
        new Saved(SelectedDatabase, Ticked(Schema), Ticked(IndexType), FlaggedOnly, SelectedTable?.Table.ObjectId,
                  Ticked(Health), DetailTab, Statistics.ChosenName, Statistics.StepChoice, Statistics.LogScale, Statistics.FullScan);

    public override void RestoreState(object state)
    {
        if (state is not Saved saved)
            return;
        _holding = true;
        try
        {
            // Back or Forward: as it was left, not where a link first opened it.
            _target = null;
            TargetProblem = null;
            SelectedDatabase = saved.Database;
            _restoredTable = saved.Table;
            DetailTab = saved.Tab;
        }
        finally
        {
            _holding = false;
        }
        Tick(Schema, saved.Schemas);
        Tick(IndexType, saved.Types);
        FlaggedOnly = saved.Flagged;
        Tick(Health, saved.HealthChips);
        Health.Replace(TableStatisticsHealthText.Chips);
        Statistics.Restore(saved.StatisticsName, saved.StepChoice, saved.LogScale, saved.FullScan);
    }
}
