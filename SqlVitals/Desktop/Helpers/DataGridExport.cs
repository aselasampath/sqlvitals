using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Export;

namespace SqlVitals.Desktop.Helpers;

/// <summary>
/// Attached behavior that gives a DataGrid a right-click menu with Copy, Copy with headers
/// and Export to CSV. It is switched on for every grid by the implicit DataGrid style in the
/// theme dictionaries, so pages do not wire it up themselves.
/// </summary>
public static class DataGridExport
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(DataGridExport),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    // Marks menus this behavior created, so a grid's own ContextMenu is never replaced or removed.
    private const string MenuTag = nameof(DataGridExport);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;

        if ((bool)e.NewValue)
        {
            if (grid.ContextMenu is null) grid.ContextMenu = BuildMenu(grid);
        }
        else if (grid.ContextMenu is { Tag: MenuTag })
        {
            grid.ClearValue(FrameworkElement.ContextMenuProperty);
        }
    }

    private static ContextMenu BuildMenu(DataGrid grid)
    {
        var copy        = new MenuItem { Header = "_Copy" };
        var copyHeaders = new MenuItem { Header = "Copy with _headers" };
        var export      = new MenuItem { Header = "_Export to CSV…" };

        copy.Click        += (_, _) => Copy(grid, includeHeaders: false);
        copyHeaders.Click += (_, _) => Copy(grid, includeHeaders: true);
        export.Click      += (_, _) => ExportCsv(grid);

        var menu = new ContextMenu { Tag = MenuTag, Items = { copy, copyHeaders, new Separator(), export } };
        menu.Opened += (_, _) =>
        {
            bool hasRows = DataItems(grid).Any();
            copy.IsEnabled = copyHeaders.IsEnabled = export.IsEnabled = hasRows;
        };
        return menu;
    }

    /// <summary>Copies the selected rows, or every row when nothing is selected, as tab-separated text.</summary>
    internal static void Copy(DataGrid grid, bool includeHeaders)
    {
        var all      = DataItems(grid).ToList();
        var selected = grid.SelectedItems.Cast<object>().ToHashSet();
        var items    = selected.Count > 0 ? all.Where(selected.Contains).ToList() : all;

        var columns = ExportColumns(grid);
        ClipboardHelper.SetText(WithSourceNote(grid, DelimitedText.ToTsv(
            includeHeaders ? Headers(columns) : null, Rows(items, columns))));
    }

    /// <summary>
    /// A page's Copy All button (#186): every row the grid shows, filtered and in its order, with
    /// headers, whatever is selected. The grid is the command's parameter, so the button needs no
    /// Click handler and its page's view model knows nothing of it.
    /// </summary>
    public static ICommand CopyAll { get; } = new GridCommand(grid =>
    {
        try
        {
            var columns = ExportColumns(grid);
            ClipboardHelper.SetText(WithSourceNote(grid, DelimitedText.ToTsv(Headers(columns), Rows(DataItems(grid).ToList(), columns))));
        }
        catch (Exception ex)
        {
            AppLog.Error("Copy All failed", ex);
            CompositionRoot.Get<IDialogService>().Warn($"Failed to copy data:\n{ex.Message}", "Copy Failed");
        }
    });

    // A command whose parameter is a grid; nothing without one.
    private sealed class GridCommand(Action<DataGrid> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => parameter is DataGrid;

        public void Execute(object? parameter)
        {
            if (parameter is DataGrid grid)
                execute(grid);
        }
    }

    /// <summary>Exports every row in the grid's current sort order, whatever is selected, asking where.</summary>
    internal static void ExportCsv(DataGrid grid)
    {
        var path = CompositionRoot.Get<IFileDialogs>().Save(new FileDialogOptions("Export to CSV", "CSV files (*.csv)|*.csv|All files (*.*)|*.*")
        {
            DefaultExt = ".csv",
            FileName   = $"SqlVitals-{(string.IsNullOrEmpty(grid.Name) ? "Grid" : grid.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
        });
        if (path is null) return;

        try
        {
            var columns = ExportColumns(grid);
            var csv = WithSourceNote(grid, DelimitedText.ToCsv(Headers(columns), Rows(DataItems(grid).ToList(), columns)));
            File.WriteAllText(path, csv, DelimitedText.CsvEncoding);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Export to CSV failed: {path}", ex);
            CompositionRoot.Get<IDialogService>().Warn($"Could not export to CSV:\n{ex.Message}", "Export Failed");
        }
    }

    /// <summary>
    /// The rows as copied or exported, after a line saying the data is cached and when it was read
    /// when the grid's page shows cached data (#257); as they are otherwise.
    /// </summary>
    internal static string WithSourceNote(DependencyObject grid, string text) =>
        SourceNote(grid) is { } note ? note + Environment.NewLine + text : text;

    // The source chip of the page the grid is on: its PageShell, up the visual tree, or the logical
    // one for a grid not laid out yet.
    internal static string? SourceNote(DependencyObject grid)
    {
        for (var at = grid; at is not null; at = (at is Visual ? VisualTreeHelper.GetParent(at) : null) ?? LogicalTreeHelper.GetParent(at))
            if (at is PageShell shell)
                return shell.DataSource?.CopyNote;
        return null;
    }

    private static IEnumerable<object> DataItems(DataGrid grid) =>
        grid.Items.Cast<object>().Where(i => i != CollectionView.NewItemPlaceholder);

    // Visible columns in display order. Columns with no clipboard binding, such as the
    // "View Plan" button columns, hold no data and are left out.
    private static List<DataGridColumn> ExportColumns(DataGrid grid) =>
        grid.Columns
            .Where(c => c.Visibility == Visibility.Visible && c.ClipboardContentBinding is not null)
            .OrderBy(c => c.DisplayIndex)
            .ToList();

    private static List<string> Headers(List<DataGridColumn> columns) =>
        columns.Select(c => c.Header switch
        {
            null          => "",
            string s      => s,
            TextBlock tb  => tb.Text,
            ContentControl { Content: var content } => content?.ToString() ?? "",
            var other     => other.ToString() ?? "",
        }).ToList();

    private static IEnumerable<IReadOnlyList<object?>> Rows(List<object> items, List<DataGridColumn> columns) =>
        items.Select(item => (IReadOnlyList<object?>)columns.Select(c => c.OnCopyingCellClipboardContent(item)).ToList());
}
