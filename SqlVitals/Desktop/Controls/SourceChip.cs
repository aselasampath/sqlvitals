using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SqlVitals.Desktop.ViewModels;

namespace SqlVitals.Desktop.Controls;

/// <summary>
/// The source chip beside a page's title (#257): "Cached · 2 h ago", "Live · just now", and the
/// rest of <see cref="PageSourceState"/>. Clicking it gets live data; its menu also lets the page
/// always show live data. Built in code, once, for every page on a <see cref="PageShell"/>; hidden
/// while the page has read nothing that can be cached.
/// </summary>
public sealed class SourceChip : Decorator
{
    internal const string ClockGlyph   = "";   // Recent
    internal const string WarningGlyph = "";   // Warning
    internal const string LiveGlyph    = "";   // CheckMark
    internal const string SyncGlyph    = "";   // Refresh

    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(nameof(Source), typeof(PageSource), typeof(SourceChip),
            new PropertyMetadata(null, (d, e) => ((SourceChip)d).OnSourceChanged((PageSource?)e.OldValue, (PageSource?)e.NewValue)));

    private readonly Button      _main = new() { Padding = new Thickness(8, 3, 10, 3), Focusable = true };
    private readonly Button      _more = new() { Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(2, 0, 0, 0), Focusable = true };
    private readonly TextBlock   _icon = new() { FontFamily = FoldSection.IconFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                                                 Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBlock   _text = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContextMenu _menu = new();
    private readonly MenuItem    _getLive = new() { Header = "Get _live data" };
    private readonly MenuItem    _alwaysLive = new() { Header = "_Always show live data on this page", IsCheckable = true };

    public SourceChip()
    {
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(12, 0, 0, 0);
        Visibility = Visibility.Collapsed;

        foreach (var button in new[] { _main, _more })
        {
            button.SetResourceReference(StyleProperty, "SecondaryButton");
            button.FontSize = 11;
        }

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(_icon);
        content.Children.Add(_text);
        _main.Content = content;
        _main.SetBinding(ButtonBase.CommandProperty, new Binding(nameof(PageSource.GetLiveCommand)));
        _main.SetBinding(ToolTipProperty, new Binding(nameof(PageSource.ToolTip)));
        _main.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(PageSource.AutomationName)));
        ToolTipService.SetShowDuration(_main, 30000);

        _more.Content = new TextBlock { Text = FoldSection.Unfolded, FontFamily = FoldSection.IconFont, FontSize = 9, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_more, "Data source options");
        _more.ToolTip = "Get live data, or always show live data on this page";
        _more.Click += (_, _) => OpenMenu();

        _getLive.SetBinding(MenuItem.CommandProperty, new Binding(nameof(PageSource.GetLiveCommand)));
        _alwaysLive.SetBinding(MenuItem.IsCheckedProperty, new Binding(nameof(PageSource.AlwaysLive)) { Mode = BindingMode.TwoWay });
        _menu.Items.Add(_getLive);
        _menu.Items.Add(_alwaysLive);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_main);
        row.Children.Add(_more);
        Child = row;
    }

    /// <summary>What it shows; the page's <see cref="PageViewModel.DataSource"/>.</summary>
    public PageSource? Source
    {
        get => (PageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>The menu's items, for tests: Get live data, then Always show live data.</summary>
    internal ContextMenu Menu => _menu;

    internal Button MainButton => _main;

    internal string Glyph => _icon.Text;

    internal string ShownText => _text.Text;

    internal void OpenMenu()
    {
        _menu.DataContext     = Source;
        _menu.PlacementTarget = _more;
        _menu.Placement       = PlacementMode.Bottom;
        _menu.IsOpen          = true;
    }

    private void OnSourceChanged(PageSource? before, PageSource? after)
    {
        before?.PropertyChanged -= Source_PropertyChanged;
        DataContext = after;
        _menu.DataContext = after;
        after?.PropertyChanged += Source_PropertyChanged;
        ShowState();
    }

    private void Source_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PageSource.State) or nameof(PageSource.Text) or null)
            ShowState();
    }

    // The chip's look follows the state: an accent outline and a clock for cached data, a warning
    // for a failed live read, a plain outline for live data.
    private void ShowState()
    {
        var source = Source;
        Visibility = source is { IsVisible: true } ? Visibility.Visible : Visibility.Collapsed;
        _text.Text = source?.Text ?? string.Empty;
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");

        var (glyph, icon, accent, background) = source?.State switch
        {
            PageSourceState.LiveReadFailed => (WarningGlyph, "HealthWarningText", "HealthWarningText", "HealthWarningTint"),
            PageSourceState.GettingLive    => (SyncGlyph, "AccentText", "Accent", "BgCard"),
            PageSourceState.Live           => (LiveGlyph, "SuccessText", "Border", "BgCard"),
            _                              => (ClockGlyph, "AccentText", "Accent", "BgCard"),
        };
        _icon.Text = glyph;
        _icon.SetResourceReference(TextBlock.ForegroundProperty, icon);
        foreach (var button in new[] { _main, _more })
        {
            button.SetResourceReference(Control.BorderBrushProperty, accent);
            button.SetResourceReference(Control.BackgroundProperty, background);
        }
    }
}
