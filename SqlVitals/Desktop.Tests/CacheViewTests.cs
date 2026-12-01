using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.Helpers;
using SqlVitals.Desktop.Pages.Settings;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Settings;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.History;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The cache on screen (#257): the source chip in a page's header, in both themes, for the mouse,
/// the keyboard and a screen reader; the line copies add; and Settings → Cache.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class CacheViewTests : IDisposable
{
    private static readonly DateTime Noon = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Noon));

    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    private sealed record Row(string Table, long Rows);

    // A page's shell with the chip, cached data two hours old, and a grid of rows.
    private (Page Page, PageShell Shell, PageSource Source, DataGrid Grid) CachedPage(Action getLive)
    {
        var source = new PageSource(() => _time.GetUtcNow()) { Connection = "Sales (prod)", GetLiveCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(getLive) };
        source.Show(new CacheReadSummary([new CacheRead(CacheServiceTests.Sizes, CacheSource.Cache, Noon.AddHours(-2))]));
        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            ItemsSource = new[] { new Row("dbo.Orders", 1200), new Row("dbo.Customers", 340) },
            Columns =
            {
                new DataGridTextColumn { Header = "Table", Binding = new System.Windows.Data.Binding(nameof(Row.Table)) },
                new DataGridTextColumn { Header = "Rows", Binding = new System.Windows.Data.Binding(nameof(Row.Rows)) },
            },
        };
        var shell = new PageShell { Title = "Table Statistics", Detail = grid, DataSource = source };
        return (new Page { Content = shell }, shell, source, grid);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheChip_ShowsBesideTheTitle_InEachTheme_ForTheMouseTheKeyboardAndAScreenReader(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        using var errors = BindingErrors.Watch();
        var clicks = 0;
        var (page, shell, source, _) = CachedPage(() => clicks++);
        // The window's background, as in the app: the warning's tint is see-through.
        page.SetResourceReference(Page.BackgroundProperty, "BgDeep");

        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, $"source-chip-{theme}.png", whileShown: () =>
        {
            var chip = shell.SourceChip;
            Assert.Equal(Visibility.Visible, chip.Visibility);
            Assert.True(chip.ActualWidth > 60 && chip.ActualHeight > 10, $"{chip.ActualWidth} × {chip.ActualHeight}");
            Assert.Equal("Cached · 2 h ago", chip.ShownText);
            Assert.Equal(SourceChip.ClockGlyph, chip.Glyph);
            Assert.Equal("Data source: Cached, 2 h ago. Press to get live data.", AutomationProperties.GetName(chip.MainButton));
            Assert.Contains("Connection: Sales (prod)", (string)chip.MainButton.ToolTip, StringComparison.Ordinal);
            Assert.True(chip.MainButton.Focusable);
            Assert.Equal(Colour(page, "Accent"), ((SolidColorBrush)chip.MainButton.BorderBrush).Color);

            // A click gets live data.
            TemplateRolloutTests.Click(chip.MainButton);
            Assert.Equal(1, clicks);

            // Its menu: Get live data, and Always show live data on this page.
            chip.OpenMenu();
            var items = chip.Menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(["Get _live data", "_Always show live data on this page"], items.Select(i => (string)i.Header));
            items[1].IsChecked = true;
            Assert.True(source.AlwaysLive);
            chip.Menu.IsOpen = false;

            // A failed live read: a warning, in the theme's warning colour.
            source.BeginLive();
            Assert.Equal("Getting live data…", chip.ShownText);
            source.LiveFailed();
            Assert.Equal(SourceChip.WarningGlyph, chip.Glyph);
            Assert.Equal("Live read failed · showing cached from 2 h ago", chip.ShownText);
            Assert.Equal(Colour(page, "HealthWarningText"), ((SolidColorBrush)chip.MainButton.BorderBrush).Color);
            page.UpdateLayout();
            TemplateRolloutTests.Render(page, $"source-chip-failed-{theme}.png");

            // Live: a plain outline.
            source.Show(new CacheReadSummary([new CacheRead(CacheServiceTests.Sizes, CacheSource.Live, Noon)]));
            Assert.Equal("Live · just now", chip.ShownText);
            Assert.Equal(SourceChip.LiveGlyph, chip.Glyph);

            // Nothing cacheable: no chip.
            source.Show(CacheReadSummary.Empty);
            Assert.Equal(Visibility.Collapsed, chip.Visibility);
        });
        errors.AssertNone();
    });

    private static Color Colour(FrameworkElement element, string key) => ((SolidColorBrush)element.FindResource(key)).Color;

    [Fact]
    public void CopyAndExport_FromACachedPage_StartWithALineSayingSo() => UiThread.Run(() =>
    {
        var (page, _, source, grid) = CachedPage(() => { });
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, png: null, whileShown: () =>
        {
            Assert.Equal(source.CopyNote + Environment.NewLine + "rows", DataGridExport.WithSourceNote(grid, "rows"));
            Assert.StartsWith("SqlVitals: cached data, read from the server", DataGridExport.SourceNote(grid), StringComparison.Ordinal);

            // Live again: copies are as they always were.
            source.Show(new CacheReadSummary([new CacheRead(CacheServiceTests.Sizes, CacheSource.Live, Noon)]));
            Assert.Equal("rows", DataGridExport.WithSourceNote(grid, "rows"));
        });

        // A grid on no page (a window's) adds nothing.
        Assert.Equal("rows", DataGridExport.WithSourceNote(new DataGrid(), "rows"));
    });

    // ── Settings → Cache ──────────────────────────────────────────────────

    private (CacheCategoryViewModel Model, CacheService Cache, ConnectionSettingsService Settings, MonitoringManager Monitoring) Category()
    {
        var settings = new ConnectionSettingsService(_dir);
        var cache = new CacheService(settings, new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), _time,
                                     NullLogger<CacheService>.Instance);
        var monitoring = new MonitoringManager(new HistoryWriter(Path.Combine(_dir, "history.db"), (_, _) => { }), (_, _) => new Fakes.FakeRepository());
        var chat = new ChatNotificationService(new NoSender(), "DBA-PC01", _ => { });
        var context = new SettingsContext(settings, monitoring, chat, _ => Task.CompletedTask, new Fakes.FakeDialogService())
        {
            Cache = cache,
            Ui    = new Fakes.FakeUiDispatcher(),
            Theme = new Fakes.FakeThemeService(),
        };
        return (new CacheCategoryViewModel(context), cache, settings, monitoring);
    }

    private static void Put(CacheService cache) =>
        cache.Store.Put(new CacheKey(Guid.NewGuid(), CacheServiceTests.Sizes), new string('x', 5000), null, Noon, long.MaxValue);

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheCategory_Renders_InEachTheme_WithItsSettings(string theme) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        using var errors = BindingErrors.Watch();
        var (model, cache, settings, monitoring) = Category();
        using var _ = monitoring;
        Put(cache);
        settings.SetAlwaysLive("IndexHealth", true, ActivitySources.Settings);
        model.Activate();
        var view = new CacheCategory(model);

        TemplateRolloutTests.Hosted(new Page { Content = view }, () => Task.CompletedTask, $"settings-cache-{theme}.png", whileShown: () =>
        {
            Assert.True(view.ChkCacheEnabled.IsChecked);
            Assert.Equal(CacheKeep.BetweenSessions, view.CmbKeep.SelectedValue);
            Assert.Equal(CacheFreshness.Normal, view.CmbFreshness.SelectedValue);
            Assert.Equal(200, view.CmbSizeLimit.SelectedValue);
            Assert.StartsWith("Normal: server info 7 d, fragmentation scans 12 h", view.TxtFreshness.Text, StringComparison.Ordinal);
            Assert.StartsWith("Clear cache now (", (string)view.BtnClearCache.Content, StringComparison.Ordinal);
            Assert.Single(view.AlwaysLiveList.Items);
            Assert.Equal(Visibility.Collapsed, view.TxtNoAlwaysLive.Visibility);
        });
        errors.AssertNone();
    });

    [Fact]
    public void Off_DeletesTheCache_AndTurnsTheOtherSettingsOff() => UiThread.Run(() =>
    {
        var (model, cache, settings, monitoring) = Category();
        using var _ = monitoring;
        Put(cache);

        model.ToggleEnabledCommand.Execute(null);

        Assert.False(model.Enabled);
        Assert.False(settings.Load().CacheEnabled);
        Assert.False(File.Exists(cache.Store.Path));
        Assert.Equal("Nothing cached yet.", model.Size);
        Assert.Contains("cache.db was deleted", model.Status.Text, StringComparison.Ordinal);
    });

    [Fact]
    public void ItsChoices_AreSaved() => UiThread.Run(() =>
    {
        var (model, cache, settings, monitoring) = Category();
        using var _ = monitoring;

        model.Keep        = CacheKeep.WhileOpen;
        model.Freshness   = CacheFreshness.Short;
        model.SizeLimitMb = 1000;
        model.ToggleCacheSensitiveCommand.Execute(null);

        var saved = settings.Load().CacheSettings;
        Assert.Equal(new CacheSettings(true, CacheKeep.WhileOpen, CacheFreshness.Short, false, 1000, saved.QueryText), saved);
        Assert.Equal(saved, cache.Settings);
        Assert.Equal("1 GB", model.SizeLimitChoices.Single(c => c.Value == 1000).Text);
    });

    [Fact]
    public void ClearNow_DeletesTheCache_AndTheActivityLogSaysSo() => UiThread.Run(() =>
    {
        var (model, cache, _, monitoring) = Category();
        Put(cache);
        model.Activate();
        Assert.StartsWith("Clear cache now (", model.ClearText, StringComparison.Ordinal);

        model.ClearNowCommand.Execute(null);
        monitoring.Dispose();

        Assert.False(File.Exists(cache.Store.Path));
        Assert.Equal("Clear cache now", model.ClearText);
        var rows = new HistoryReader(Path.Combine(_dir, "history.db")).ReadActivity(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));
        Assert.Contains(rows, r => r.Entry.Event == ActivityEvents.CacheCleared && r.Entry.Source == ActivitySources.Settings);
    });

    [Fact]
    public void APageSetToAlwaysShowLiveData_CanBeTurnedBackOnHere() => UiThread.Run(() =>
    {
        var (model, cache, settings, monitoring) = Category();
        using var _ = monitoring;
        cache.SetAlwaysLive("IndexHealth", true);
        model.Activate();

        var page = Assert.Single(model.AlwaysLivePages);
        Assert.Equal(new AlwaysLivePage("IndexHealth", "Index Health"), page);

        model.UseCacheAgainCommand.Execute(page);

        Assert.Empty(model.AlwaysLivePages);
        Assert.False(model.HasAlwaysLivePages);
        Assert.False(cache.IsAlwaysLive("IndexHealth"));
        Assert.Empty(settings.Load().AlwaysLivePages);
    });

    private sealed class NoSender : IWebhookSender
    {
        public Task<WebhookResult> SendAsync(Uri url, string json, ChatService service, CancellationToken cancel = default) =>
            throw new InvalidOperationException("No chat in these tests.");

        public Task<WebhookResult> PingAsync(Uri url, CancellationToken cancel = default) =>
            throw new InvalidOperationException("No chat in these tests.");
    }
}
