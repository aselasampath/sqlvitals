using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Engine.Activity;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.History;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The app's cache (#257): Settings → Cache saved and applied straight away, a connection's results
/// forgotten when it goes or points elsewhere, and cache.db's life across starts, closes and crashes.
/// </summary>
public sealed class CacheServiceTests : IDisposable
{
    internal static readonly CacheKind Sizes = new("table-sizes", 1, CacheAgeClass.CatalogSnapshot) { Title = "Table sizes" };
    internal static readonly CacheKind Text  = new("query-text", 1, CacheAgeClass.Immutable, CacheSensitivity.QueryText);
    internal static readonly CacheKind Plans = new("plans", 1, CacheAgeClass.Immutable, CacheSensitivity.Plan);
    private static readonly IReadOnlyList<CacheKind> Kinds = [Sizes, Text, Plans];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
    private readonly ConnectionSettingsService _settings;
    private readonly ConnectionSettings _sales = new() { Server = "sql01", Database = "Sales", Name = "Sales", Authentication = SqlAuthMode.Windows };

    public CacheServiceTests()
    {
        _settings = new ConnectionSettingsService(_dir);
        _settings.Upsert(_sales);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    private string CachePath => Path.Combine(_dir, "cache.db");

    private CacheService Service() =>
        new(_settings, new ResultCacheStore(CachePath, new TestProtector(), _time), _time, NullLogger<CacheService>.Instance) { Kinds = Kinds };

    private static void Put(CacheService service, Guid connection, CacheKind kind, DateTime? asOf = null) =>
        service.Store.Put(new CacheKey(connection, kind), "rows", null, asOf ?? new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), long.MaxValue);

    private static bool Has(CacheService service, Guid connection, CacheKind kind) =>
        service.Store.Get<string>(new CacheKey(connection, kind)) is not null;

    // ── The settings ──────────────────────────────────────────────────────

    [Fact]
    public void TheDefaults_AreOn_BetweenSessions_Normal_Sensitive_200Mb()
    {
        var settings = _settings.Load().CacheSettings;
        Assert.Equal(new CacheSettings(QueryText: _settings.Load().QueryTextStorage), settings);
        Assert.True(settings.Enabled);
        Assert.Equal(CacheKeep.BetweenSessions, settings.Keep);
        Assert.Equal(CacheFreshness.Normal, settings.Freshness);
        Assert.True(settings.CacheSensitive);
        Assert.Equal(200, settings.SizeLimitMb);
    }

    [Fact]
    public void TheSettings_AreSaved_AndEachChangeIsInTheActivityLog()
    {
        var logged = new List<ActivityEntry>();
        _settings.Changed += logged.AddRange;

        _settings.SetCacheSettings(new CacheSettings(Keep: CacheKeep.WhileOpen, Freshness: CacheFreshness.Long, CacheSensitive: false, SizeLimitMb: 500));

        var saved = new ConnectionSettingsService(_dir).Load().CacheSettings;
        Assert.Equal(CacheKeep.WhileOpen, saved.Keep);
        Assert.Equal(CacheFreshness.Long, saved.Freshness);
        Assert.False(saved.CacheSensitive);
        Assert.Equal(500, saved.SizeLimitMb);
        Assert.Equal(
            ["Cache freshness", "Cache query text, plans and statistics values", "Cache size limit", "Keep cached results"],
            logged.Select(e => e.Setting).Order(StringComparer.Ordinal));
        Assert.Contains(logged, e => e.Setting == "Keep cached results" && e.NewValue == "Only while SqlVitals is open");
        Assert.All(logged, e => Assert.Equal(ActivityEvents.SettingChanged, e.Event));
    }

    [Fact]
    public void TurningItOff_DeletesCacheDb_StraightAway()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);
        Assert.True(File.Exists(CachePath));

        _settings.SetCacheSettings(service.Settings with { Enabled = false });

        Assert.False(service.Settings.Enabled);
        Assert.False(File.Exists(CachePath));
    }

    // Rule 6, and "Making privacy stricter deletes the affected entries straight away".
    [Fact]
    public void CacheSensitiveOff_DeletesQueryTextAndPlans_StraightAway()
    {
        _settings.SetQueryTextStorage(QueryTextStorage.Full, ActivitySources.Settings);
        var service = Service();
        foreach (var kind in Kinds)
            Put(service, _sales.Id, kind);

        _settings.SetCacheSettings(service.Settings with { CacheSensitive = false });

        Assert.True(Has(service, _sales.Id, Sizes));
        Assert.False(Has(service, _sales.Id, Text));
        Assert.False(Has(service, _sales.Id, Plans));
    }

    [Fact]
    public void AStricterQueryTextSetting_InMonitoringAndHistory_DeletesCachedTextAndPlans()
    {
        _settings.SetQueryTextStorage(QueryTextStorage.Full, ActivitySources.Settings);
        var service = Service();
        foreach (var kind in Kinds)
            Put(service, _sales.Id, kind);

        _settings.SetQueryTextStorage(QueryTextStorage.WithoutLiterals, ActivitySources.Settings);

        Assert.Equal(QueryTextStorage.WithoutLiterals, service.Settings.QueryText);
        Assert.True(Has(service, _sales.Id, Sizes));
        Assert.False(Has(service, _sales.Id, Text));
        Assert.False(Has(service, _sales.Id, Plans));
    }

    // ── Connections ───────────────────────────────────────────────────────

    // Rule 4.
    [Theory]
    [InlineData("server")]
    [InlineData("database")]
    [InlineData("login")]
    [InlineData("authentication")]
    [InlineData("removed")]
    public async Task AConnectionRemoved_OrPointedAtAnotherServerDatabaseOrLogin_LosesItsResults(string change)
    {
        var other = new ConnectionSettings { Server = "sql02", Name = "HR", Authentication = SqlAuthMode.Windows };
        _settings.Upsert(other);
        var service = Service();
        Put(service, _sales.Id, Sizes);
        Put(service, other.Id, Sizes);

        var edited = _sales.Clone();
        switch (change)
        {
            case "server":   edited.Server = "sql01-new"; _settings.Upsert(edited); break;
            case "database": edited.Database = "Sales2";  _settings.Upsert(edited); break;
            case "login":    edited.Authentication = SqlAuthMode.SqlServer; edited.UserName = "reporting"; _settings.Upsert(edited); break;
            case "authentication": edited.Authentication = SqlAuthMode.EntraMfa; _settings.Upsert(edited); break;
            default:         _settings.Remove(_sales.Id); break;
        }

        await WaitFor(() => !Has(service, _sales.Id, Sizes));
        Assert.True(Has(service, other.Id, Sizes));
    }

    [Fact]
    public void AFailingChangedHandler_StillForgetsTheRemovedConnection()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);
        _settings.Changed += _ => throw new InvalidOperationException("a subscriber failed");

        Assert.Throws<InvalidOperationException>(() => _settings.Remove(_sales.Id));

        for (var i = 0; i < 300 && Has(service, _sales.Id, Sizes); i++)
            Thread.Sleep(10);
        Assert.False(Has(service, _sales.Id, Sizes));
    }

    [Fact]
    public async Task ARenameOrANewPassword_KeepsItsResults()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);

        var edited = _sales.Clone();
        edited.Name = "Sales (prod)";
        edited.Server = " SQL01 ";
        edited.Password = "new";
        _settings.Upsert(edited);
        await Task.Delay(100);

        Assert.True(Has(service, _sales.Id, Sizes));
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++)
            await Task.Delay(10);
        Assert.True(done());
    }

    // ── Starting, closing, a crash ────────────────────────────────────────

    [Fact]
    public async Task Start_BetweenSessions_KeepsWhatIsGood_AndPurgesWhatExpired()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        Put(service, _sales.Id, Text, _time.GetUtcNow().UtcDateTime.AddYears(-1));

        await Service().StartAsync();

        Assert.False(Has(service, _sales.Id, Sizes));
        Assert.True(Has(service, _sales.Id, Text));
    }

    [Fact]
    public void Close_OnlyWhileOpen_DeletesTheCache_BetweenSessions_KeepsIt()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);
        service.Close();
        Assert.True(File.Exists(CachePath));

        _settings.SetCacheSettings(service.Settings with { Keep = CacheKeep.WhileOpen });
        service.Close();
        Assert.False(File.Exists(CachePath));
    }

    [Fact]
    public async Task OnlyWhileOpen_AfterACrash_TheNextStartDeletesIt()
    {
        _settings.SetCacheSettings(new CacheSettings(Keep: CacheKeep.WhileOpen));
        var crashed = Service();
        Put(crashed, _sales.Id, Sizes);
        // No Close: the app was killed.

        // Gone before StartAsync returns, so no page can read the crashed session's results.
        var start = Service().StartAsync();
        Assert.False(File.Exists(CachePath));
        await start;
    }

    [Fact]
    public async Task Off_TheNextStartDeletesALeftoverFile()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);
        _settings.SetCacheSettings(new CacheSettings(Enabled: false));
        File.WriteAllText(CachePath, "left over");

        await Service().StartAsync();
        Assert.False(File.Exists(CachePath));
    }

    [Fact]
    public async Task ADamagedCacheDb_NeverStopsTheAppStarting_AndIsStartedAgain()
    {
        File.WriteAllText(CachePath, "not a database at all");
        var service = Service();

        await service.StartAsync();
        Put(service, _sales.Id, Sizes);
        Assert.True(Has(service, _sales.Id, Sizes));
    }

    [Fact]
    public void ClearNow_DeletesCacheDb_AndSaysSoForTheActivityLog()
    {
        var service = Service();
        Put(service, _sales.Id, Sizes);

        var entry = service.ClearNow(ActivitySources.Settings);

        Assert.NotNull(entry);
        Assert.Equal(ActivityEvents.CacheCleared, entry.Event);
        Assert.Equal(ActivitySources.Settings, entry.Source);
        Assert.Contains(ActivityEvents.CacheCleared, ActivityEvents.All);
        Assert.False(File.Exists(CachePath));
    }

    // ── Always show live data ─────────────────────────────────────────────

    [Fact]
    public void AlwaysLive_IsSavedPerPage_Logged_AndPlacedInSettingsCache()
    {
        var service = Service();
        var logged = new List<ActivityEntry>();
        _settings.Changed += logged.AddRange;

        service.SetAlwaysLive("IndexHealth", true);

        Assert.True(service.IsAlwaysLive("IndexHealth"));
        Assert.False(service.IsAlwaysLive("StaleStats"));
        Assert.Contains("IndexHealth", new ConnectionSettingsService(_dir).Load().AlwaysLivePages);
        var entry = Assert.Single(logged);
        Assert.Equal(SettingsActivity.AlwaysLiveSetting, entry.Setting);
        Assert.Equal("Index Health", entry.NewValue);
        Assert.Equal(ActivitySources.Page("Index Health"), entry.Source);
        Assert.Equal(SettingPlace.In(SettingsCategory.Cache), SettingsNav.PlaceOf(entry.Setting!));

        service.SetAlwaysLive("IndexHealth", false);
        Assert.False(service.IsAlwaysLive("IndexHealth"));
    }

    [Fact]
    public void EveryCacheSetting_IsPlacedInTheCacheCategory()
    {
        foreach (var name in new[] { "Cache slow results", "Keep cached results", "Cache freshness",
                                     "Cache query text, plans and statistics values", "Cache size limit", SettingsActivity.AlwaysLiveSetting })
            Assert.Equal(SettingPlace.In(SettingsCategory.Cache), SettingsNav.PlaceOf(name));
        Assert.Contains(SettingsNav.Groups.Single(g => g.Name == "Monitoring").Categories, c => c.Id == SettingsCategory.Cache);
    }

    [Fact]
    public void TheRepositoryFactory_KeysAConnectionsTargetByItsId()
    {
        var factory = new RepositoryFactory(RepositoryFactory.ReadAppSettings(), Service());
        Assert.Equal(_sales.Id, factory.TargetFor(_sales, 30).ConnectionId);
        Assert.Null(factory.TargetFor(null, 30).ConnectionId);
        Assert.NotNull(factory.Create(factory.TargetFor(_sales, 30)));
    }
}

/// <summary>Stands in for DPAPI in the Desktop tests: reversible, and refusing another key as DPAPI refuses another user.</summary>
internal sealed class TestProtector(byte key = 0x5A) : IPayloadProtector
{
    public byte[] Protect(byte[] plain) => [key, .. plain.Select(b => (byte)(b ^ key))];

    public byte[] Unprotect(byte[] encrypted) =>
        encrypted.Length > 0 && encrypted[0] == key
            ? encrypted.Skip(1).Select(b => (byte)(b ^ key)).ToArray()
            : throw new CryptographicException("Key not valid for use in specified state.");
}
