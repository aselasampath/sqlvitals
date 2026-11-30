using Microsoft.Extensions.Logging;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Cache;

namespace SqlVitals.Desktop.Services;

/// <summary>What a page's view model asks of the cache (#257): whether the page always shows live data.</summary>
public interface IPageCachePolicy
{
    /// <summary>"Always show live data on this page" is ticked for the page, by its tag.</summary>
    bool IsAlwaysLive(string page);

    /// <summary>Ticks or clears it for the page: saved, and listed in Settings → Cache.</summary>
    void SetAlwaysLive(string page, bool alwaysLive);
}

/// <summary>
/// The app's cache (#257): <c>cache.db</c> and the <see cref="ResultCache"/> the caching
/// repositories read through, kept in step with Settings → Cache. It deletes what a connection
/// had when the connection is deleted or points at another server or database, applies a change
/// of the settings straight away, purges what has expired when the app starts, and deletes the
/// file at close (or at the next start, after a crash) when only kept while SqlVitals is open.
/// </summary>
public sealed class CacheService : IPageCachePolicy
{
    private readonly ConnectionSettingsService _settings;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private CacheSettings _current;
    private IReadOnlySet<string> _alwaysLive;

    public CacheService(ConnectionSettingsService settings, ResultCacheStore store, TimeProvider time, ILogger<CacheService> log)
    {
        _settings = settings;
        _log      = log;
        (_current, _alwaysLive) = Read();
        Cache = new ResultCache(store, () => Settings, time);

        settings.Changed += _ => Reload();
        settings.ConnectionTargetChanged += id => Forget(id);
    }

    /// <summary>The cache in <c>%LocalAppData%\SqlVitals\cache.db</c>, encrypted for this Windows user.</summary>
    public static ResultCacheStore DefaultStore(ILogger log) =>
        new(ResultCacheStore.DefaultPath, new UserPayloadProtector(), log: (message, ex) =>
        {
            if (ex is null) log.Info(message);
            else            log.Error(message, ex);
        });

    /// <summary>What the caching repositories read through.</summary>
    public ResultCache Cache { get; }

    public ResultCacheStore Store => Cache.Store;

    /// <summary>The kinds its purges and settings changes consider: <see cref="CacheKind.All"/>, or a test's.</summary>
    internal IReadOnlyList<CacheKind>? Kinds { get; init; }

    /// <summary>Settings → Cache as they are now.</summary>
    public CacheSettings Settings
    {
        get { lock (_gate) return _current; }
    }

    // ── Starting and closing ──────────────────────────────────────────────

    /// <summary>
    /// SqlVitals started (#257): with the cache off, or only kept while SqlVitals is open (the
    /// last run may have crashed before deleting it), <c>cache.db</c> is deleted now, before any
    /// page can read it; otherwise what has expired is purged, in the background. Never stops the
    /// app from starting.
    /// </summary>
    public Task StartAsync()
    {
        var settings = Settings;
        if (!settings.Enabled || settings.Keep == CacheKeep.WhileOpen)
        {
            Store.Clear();
            return Task.CompletedTask;
        }
        return Task.Run(() =>
        {
            try
            {
                if (Cache.Purge(Kinds) is var purged and > 0)
                    _log.Info($"Cache: {purged} expired or unusable results deleted at start.");
            }
            catch (Exception ex)
            {
                _log.Error("Cache: couldn't tidy the cache at start", ex);
            }
        });
    }

    /// <summary>The last window closed: with Only while SqlVitals is open, the cache goes with it.</summary>
    public void Close()
    {
        if (Settings.Keep == CacheKeep.WhileOpen)
            Store.Clear();
    }

    /// <summary>Clear cache now (#257): deletes <c>cache.db</c>; the entry for the activity log when it was.</summary>
    public ActivityEntry? ClearNow(string source) =>
        Store.Clear() ? new ActivityEntry(DateTime.UtcNow, ActivityEvents.CacheCleared, null, null, source) : null;

    // ── Following the settings ────────────────────────────────────────────

    public bool IsAlwaysLive(string page)
    {
        lock (_gate)
            return _alwaysLive.Contains(page);
    }

    public void SetAlwaysLive(string page, bool alwaysLive) =>
        _settings.SetAlwaysLive(page, alwaysLive, ActivitySources.Page(SettingsActivity.PageName(page)));

    // A setting was saved: a stricter one applies to what is cached straight away.
    private void Reload()
    {
        var (after, alwaysLive) = Read();
        CacheSettings before;
        lock (_gate)
        {
            before      = _current;
            _current    = after;
            _alwaysLive = alwaysLive;
        }
        if (before != after)
        {
            try { Cache.ApplySettings(before, after, Kinds); }
            catch (Exception ex) { _log.Error("Cache: couldn't apply the new cache settings to what is cached", ex); }
        }
    }

    private void Forget(Guid connectionId) =>
        _ = Cache.ForgetConnectionAsync(connectionId).ContinueWith(
                t => _log.Error("Cache: couldn't forget a connection's results", t.Exception!),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private (CacheSettings, IReadOnlySet<string>) Read()
    {
        try
        {
            var store = _settings.Load();
            return (store.CacheSettings, store.AlwaysLivePages.ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception ex)
        {
            _log.Error("Cache: couldn't read the cache settings, so the defaults apply", ex);
            return (new CacheSettings(), new HashSet<string>(StringComparer.Ordinal));
        }
    }
}
