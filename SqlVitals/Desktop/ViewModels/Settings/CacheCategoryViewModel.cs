using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.History;

namespace SqlVitals.Desktop.ViewModels.Settings;

/// <summary>
/// Settings → Cache (#257): whether slow results are cached, how long they are kept and stay good,
/// whether query text, plans and statistics values are, the size limit, Clear cache now, and the
/// pages set to always show live data. Each saves as it changes, and applies straight away:
/// the cache service follows the saved settings (<see cref="CacheService"/>).
/// </summary>
public sealed partial class CacheCategoryViewModel : SettingsCategoryViewModel
{
    // The file grows as results are cached, so its size is re-read while the category is open.
    private static readonly TimeSpan SizeInterval = TimeSpan.FromSeconds(5);

    private readonly SettingsContext _context;
    private readonly CacheService? _cache;
    private IRefreshSchedule? _sizeTimer;
    private CacheSettings _saved;

    internal CacheCategoryViewModel(SettingsContext context)
    {
        _context = context;
        _cache   = context.Cache;
        var store = context.Service.Load();
        _saved = store.CacheSettings;
        ShowAlwaysLivePages(store.AlwaysLivePages);
        UpdateSize();
    }

    public override string Subtitle => SettingsNav.Info(SettingsCategory.Cache).Subtitle;

    public override void OnShownAgain() => Reload();

    protected override void OnActivated()
    {
        Reload();
        _sizeTimer = _context.Scheduler?.Every(SizeInterval, () =>
        {
            UpdateSize();
            return Task.CompletedTask;
        });
    }

    protected override void OnDeactivated()
    {
        _sizeTimer?.Dispose();
        _sizeTimer = null;
    }

    // What another category, or a page's chip, saved meanwhile: query text, Always show live data.
    private void Reload()
    {
        var store = _context.Service.Load();
        _saved = store.CacheSettings;
        ShowAlwaysLivePages(store.AlwaysLivePages);
        OnPropertyChanged(string.Empty);
        UpdateSize();
    }

    // ── The settings ──────────────────────────────────────────────────────────

    /// <summary>Cache slow results: off reads every page live, and deletes cache.db.</summary>
    public bool Enabled => _saved.Enabled;

    [RelayCommand]
    private void ToggleEnabled() => Save(_saved with { Enabled = !_saved.Enabled }, nameof(Enabled), saved => saved.Enabled
        ? "Saved: slow results are cached from now on."
        : "Saved: nothing is cached, every page reads the server, and cache.db was deleted.");

    public IReadOnlyList<Choice<CacheKeep>> KeepChoices { get; } =
    [
        new(CacheKeep.BetweenSessions, SettingsActivity.CacheKeepText(CacheKeep.BetweenSessions)),
        new(CacheKeep.WhileOpen,       SettingsActivity.CacheKeepText(CacheKeep.WhileOpen)),
    ];

    /// <summary>Keep cached results: between sessions, or only while SqlVitals is open.</summary>
    public CacheKeep Keep
    {
        get => _saved.Keep;
        set => Save(_saved with { Keep = value }, nameof(Keep), saved => saved.Keep == CacheKeep.WhileOpen
            ? "Saved: the cache is deleted when SqlVitals closes, or when it next starts if it didn't close cleanly."
            : "Saved: cached results are kept when SqlVitals closes, until they expire.");
    }

    public IReadOnlyList<Choice<CacheFreshness>> FreshnessChoices { get; } =
        [new(CacheFreshness.Short, "Short"), new(CacheFreshness.Normal, "Normal"), new(CacheFreshness.Long, "Long")];

    /// <summary>Freshness: how old a cached result may get before the server is read again.</summary>
    public CacheFreshness Freshness
    {
        get => _saved.Freshness;
        set => Save(_saved with { Freshness = value }, nameof(Freshness), saved => $"Saved: {AgesText(saved.Freshness)}.");
    }

    /// <summary>What the chosen freshness means, kind by kind.</summary>
    public string FreshnessText => $"{_saved.Freshness}: {AgesText(_saved.Freshness)}. " +
                                   "Results that never change once read (closed Query Store intervals, query text and plans by id, a statistic's histogram " +
                                   "until it is updated) have no limit. Table Statistics' table list is shown past its limit while it is read again.";

    private static string AgesText(CacheFreshness freshness)
    {
        string Age(CacheAgeClass age) => CacheAges.Describe(CacheAges.MaxAge(age, freshness));
        return $"server info {Age(CacheAgeClass.ServerInfo)}, fragmentation scans {Age(CacheAgeClass.FragmentationScan)}, " +
               $"sizes, database lists, config checks and the security audit {Age(CacheAgeClass.CatalogSnapshot)}, " +
               $"index usage, missing indexes and stale statistics {Age(CacheAgeClass.UsageStats)}";
    }

    /// <summary>Cache query text, plans and statistics values.</summary>
    public bool CacheSensitive => _saved.CacheSensitive;

    [RelayCommand]
    private void ToggleCacheSensitive() => Save(_saved with { CacheSensitive = !_saved.CacheSensitive }, nameof(CacheSensitive), saved => saved.CacheSensitive
        ? "Saved: query text, plans and statistics values may be cached, as Store query text in history allows."
        : "Saved: query text, plan XML and histogram values are never cached, and any already cached were deleted.");

    /// <summary>How query text is kept (#175), which the cache follows: "Without literals".</summary>
    public string QueryTextText => $"Query text is cached as Store query text in history says (Monitoring & history): " +
                                   $"{QueryTextStorages.Describe(_saved.QueryText)} at the moment. " +
                                   "Plans, and Query Store's query text (shown and copied as it is), are cached only when it is Full.";

    public IReadOnlyList<Choice<int>> SizeLimitChoices { get; } =
        CacheSettings.SizeLimitChoicesMb.Select(mb => new Choice<int>(mb, mb >= 1000 ? $"{mb / 1000.0:0.#} GB" : $"{mb} MB")).ToList();

    /// <summary>Size limit: past it, the least recently used results are deleted first.</summary>
    public int SizeLimitMb
    {
        get => _saved.SizeLimitMb;
        set => Save(_saved with { SizeLimitMb = value }, nameof(SizeLimitMb), saved => $"Saved: the cache keeps to {saved.SizeLimitMb} MB.");
    }

    /// <summary>Opens Monitoring &amp; history, where the query text setting is.</summary>
    [RelayCommand]
    private void OpenMonitoring() => _context.Open(new SettingsLocation(SettingsCategory.Monitoring));

    public StatusLine Status { get; } = new();

    private void Save(CacheSettings settings, string property, Func<CacheSettings, string> saidWhenSaved)
    {
        if (settings == _saved)
            return;
        try
        {
            // The cache service follows the saved settings: a stricter one deletes what it no longer allows.
            _context.Service.SetCacheSettings(settings);
            _saved = _context.Service.Load().CacheSettings;
            OnPropertyChanged(string.Empty);
            Status.Show(saidWhenSaved(_saved), success: true);
        }
        catch (Exception ex)
        {
            Status.Show($"Could not save the cache settings: {SettingsContext.Redact(ex.Message)}", success: false);
            PutBack(property);
        }
        UpdateSize();
    }

    // Later: the box picked it, and only shows the saved choice again once its own change is done.
    private void PutBack(string property) => _context.Ui.Post(() => OnPropertyChanged(property));

    // ── Its size, and Clear cache now ─────────────────────────────────────────

    /// <summary>"Size on disk: 1.2 MB", or "Nothing cached yet."</summary>
    [ObservableProperty]
    private string _size = string.Empty;

    /// <summary>"Clear cache now (1.2 MB)".</summary>
    [ObservableProperty]
    private string _clearText = "Clear cache now";

    public string CachePath => _cache?.Store.Path ?? ResultCacheStore.DefaultPath;

    private void UpdateSize()
    {
        var bytes = _cache?.Store.SizeOnDisk ?? 0;
        Size      = bytes == 0 ? "Nothing cached yet." : $"Size on disk: {HistorySettings.FormatSize(bytes)}";
        ClearText = bytes == 0 ? "Clear cache now" : $"Clear cache now ({HistorySettings.FormatSize(bytes)})";
    }

    public StatusLine ClearStatus { get; } = new();

    /// <summary>Deletes cache.db, and says so in the activity log. Nothing is lost: pages read the server again.</summary>
    [RelayCommand]
    private void ClearNow()
    {
        if (_cache is null)
            return;
        if (_cache.ClearNow(ActivitySources.Settings) is { } entry)
        {
            _context.Monitoring.Log(entry);
            ClearStatus.Show("Cache cleared. Pages read the server the next time they open.", success: true);
        }
        else
        {
            ClearStatus.Show("Could not delete cache.db: another program may have it open. Try again in a moment.", success: false);
        }
        UpdateSize();
    }

    // ── Always show live data ─────────────────────────────────────────────────

    /// <summary>The pages with "Always show live data on this page" ticked on their chip.</summary>
    public ObservableCollection<AlwaysLivePage> AlwaysLivePages { get; } = [];

    public bool HasAlwaysLivePages => AlwaysLivePages.Count > 0;

    private void ShowAlwaysLivePages(IEnumerable<string> tags)
    {
        AlwaysLivePages.Clear();
        foreach (var page in tags.Select(t => new AlwaysLivePage(t, SettingsActivity.PageName(t))).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            AlwaysLivePages.Add(page);
        OnPropertyChanged(nameof(HasAlwaysLivePages));
    }

    /// <summary>Use the cache on a page again: clears its "Always show live data".</summary>
    [RelayCommand]
    private void UseCacheAgain(AlwaysLivePage? page)
    {
        if (page is null)
            return;
        try
        {
            _context.Service.SetAlwaysLive(page.Tag, false, ActivitySources.Settings);
            ShowAlwaysLivePages(_context.Service.Load().AlwaysLivePages);
            Status.Show($"Saved: {page.Name} uses the cache again.", success: true);
        }
        catch (Exception ex)
        {
            Status.Show($"Could not save: {SettingsContext.Redact(ex.Message)}", success: false);
        }
    }
}
