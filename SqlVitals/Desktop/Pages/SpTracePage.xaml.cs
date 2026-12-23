using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Helpers;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.Pages;

/// <summary>
/// Profiler, bound to <see cref="SpTraceViewModel"/> (#149, #188): the code-behind fills the
/// details drawer with the call selected, keeps the newest call or the slowest in view, and paints
/// the trace button in its theme colour.
/// </summary>
public partial class SpTracePage : Page, IPageContext, IDetailsSource
{
    // ── The details drawer (#149): the selected call ─────────────────────────
    // Its figures, its statement with Copy, and its procedure's cached plan, drawn here or in a
    // window as View Plan opened it. The pane below the calls moved here.
    private const string SelectHint = "Select a call to see its parameters, its figures, its statement and its procedure's plan.";

    private RowDetailsView? _detailsView;

    public DrawerContent Details { get; private set; } = new("Call details", null, SelectHint);

    public event Action<bool>? DetailsChanged;

    internal RowDetailsView? DetailsView => _detailsView;

    // The call the drawer shows: a poll that keeps it selected doesn't build the drawer again,
    // which would scroll its statement back and close the plan opened.
    private SpTraceCall? _shown;
    private (string? Title, string? Statement) _shownText;

    private void ShowCall(object row, bool open)
    {
        if (row is not SpTraceCall shown)
            return;
        if (ReferenceEquals(shown, _shown) && !open)
            return;
        Follow(shown);
        Build(shown);
        DetailsChanged?.Invoke(open);
    }

    private void Build(SpTraceCall shown)
    {
        var call = shown.Event;
        _shownText = (call.ProcedureText, call.Statement);
        List<DrawerPlan> plans = [];
        if (call.ObjectName is { } objectName && ViewModel.HasPlan(call))
            plans.Add(new("Cached plan of the procedure", () => ViewModel.PlanOfAsync(objectName), $"Execution plan · {objectName}"));
        _detailsView ??= new RowDetailsView();
        _detailsView.Show(RowDetails.Rows(call, shown.Nesting), string.IsNullOrEmpty(call.ProcedureText) ? "Statement" : $"Statement — {call.ProcedureText}",
                          call.Statement, plans, isQuery: true);
        Details = new(string.IsNullOrEmpty(call.ProcedureText) ? "Call" : call.ProcedureText, _detailsView, SelectHint);
    }

    // The call shown, followed: its caller can come in on a later poll (#238), and the drawer's
    // rows say it then, leaving its statement and plan as they are, unless those changed: the
    // client's event has the call as the client sent it (#308), its values included.
    private void Follow(SpTraceCall? call)
    {
        _shown?.PropertyChanged -= OnShownChanged;
        _shown = call;
        _shown?.PropertyChanged += OnShownChanged;
    }

    private void OnShownChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_shown is not { } call)
            return;
        if (_shownText != (call.Event.ProcedureText, call.Event.Statement))
        {
            Build(call);
            DetailsChanged?.Invoke(false);
        }
        else
            _detailsView?.ShowRows(RowDetails.Rows(call.Event, call.Nesting));
    }

    // Cleared: the drawer says to select a call again.
    private void ClearDetail()
    {
        Follow(null);
        Details = new("Call details", null, SelectHint);
        DetailsChanged?.Invoke(false);
    }

    // The trace's events as they arrive, once started (#140); Start and Stop stay on the page.
    public PageKind Kind => PageKind.Live;

    // Polled every few seconds on the view model's timer (#169) while the trace runs; stopped, nothing moves.
    public TimeSpan? LiveInterval => ViewModel.PollInterval;

    public bool IsPaused => !ViewModel.IsPolling;

    internal SpTraceViewModel ViewModel { get; }

    /// <param name="folds">Where the verdict's fold is remembered; none in some tests.</param>
    public SpTracePage(SpTraceViewModel viewModel, ISectionFolds? folds = null)
    {
        ViewModel   = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        DrawerParts.FollowSelection(CallsGrid, ShowCall);
        ViewModel.Attach(Shell);
        Shell.Folds = folds;
        ViewModel.ScrollTo  += call =>
        {
            if (SortedByTime)
                CallsGrid.ScrollIntoView(call);
        };
        ViewModel.Refilling += HoldRows;
        ViewModel.Refilled  += PutRowsBack;
        FilterRows.FilterChanged += (_, _) => ViewModel.FilterText = FilterRows.Text;
        ViewModel.ShowRow  += call =>
        {
            CallsGrid.ScrollIntoView(call);
            ShowCall(call, open: true);
        };
        ViewModel.Cleared += ClearDetail;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SpTraceViewModel.IsTracing))
                Paint();
            else if (e.PropertyName is nameof(SpTraceViewModel.FilterText) && FilterRows.Text != ViewModel.FilterText)
                FilterRows.Text = ViewModel.FilterText;   // cleared with the others
        };
        Paint();
    }

    // ── Reading the list while calls arrive (#308) ───────────────────────────
    // They come in at the top. With a call selected, or the list scrolled down with Auto-scroll off or
    // another sort, the rows in view stay where they are.

    private bool SortedByTime =>
        CallsGrid.Items.SortDescriptions is not [var first, ..] || first.PropertyName == "Event.EventTime";

    private ScrollViewer? _scroller;
    private (SpTraceCall Row, int At, double Offset)? _held;

    private static ScrollViewer? Scroller(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (VisualTreeHelper.GetChild(parent, i) is var child && (child as ScrollViewer ?? Scroller(child)) is { } found)
                return found;
        return null;
    }

    private void HoldRows()
    {
        _held = null;
        _scroller ??= Scroller(CallsGrid);
        if (_scroller is null || CallsGrid.Items.Count == 0)
            return;
        var offset = _scroller.VerticalOffset;   // in rows
        if (CallsGrid.SelectedItem is not SpTraceCall && (offset < 1 || ViewModel.AutoScroll && SortedByTime))
            return;
        // The selected row if it is in view; else the top one.
        var top = Math.Clamp((int)offset, 0, CallsGrid.Items.Count - 1);
        var at = CallsGrid.SelectedItem is null ? -1 : CallsGrid.Items.IndexOf(CallsGrid.SelectedItem);
        if (at < top || at > top + _scroller.ViewportHeight)
            at = top;
        if (CallsGrid.Items[at] is SpTraceCall row)
            _held = (row, at, offset);
    }

    private void PutRowsBack()
    {
        if (_held is not { } held || CallsGrid.Items.IndexOf(held.Row) is not (>= 0 and var now) || now == held.At)
            return;
        _scroller!.ScrollToVerticalOffset(Math.Max(0, held.Offset + now - held.At));
    }

    // Start is green, Stop amber.
    private void Paint()
    {
        var trace = ViewModel.IsTracing ? "Warning" : "Success";
        BtnTrace.SetResourceReference(Control.ForegroundProperty, trace);
        BtnTrace.SetResourceReference(Control.BorderBrushProperty, trace);
        BtnTrace.Background = ThemeResources.Wash((Color)FindResource(trace + "Color"), 0x1A);
    }
}
