using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Permissions;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>Server info through the cache (#257): kept between sessions, checked against @@VERSION and the start time.</summary>
public sealed class CachingServerRepositoryTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Started = new(2026, 11, 1, 8, 0, 0);

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Noon);
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;
    private readonly FakeServer _server = new();

    public CachingServerRepositoryTests() =>
        _cache = new ResultCache(_files.Store(time: _time), () => _settings, _time);

    public void Dispose() => _files.Dispose();

    // A new session: a new connection's repositories, over the same cache.db.
    private (CachingServerRepository Repo, ServerCapabilitiesCache Shared) Session()
    {
        var shared = new ServerCapabilitiesCache();
        _server.Shared = shared;
        return (new CachingServerRepository(_server, _cache, Sales, shared), shared);
    }

    [Fact]
    public async Task TheNextSession_IsServedFromTheCache_AfterAnIdentityCheck()
    {
        var (first, _) = Session();
        Assert.True(await first.IsAzureSqlDatabaseAsync());
        Assert.Equal(1, _server.CapabilityReads);

        var (second, shared) = Session();
        Assert.True(await second.IsAzureSqlDatabaseAsync());
        Assert.True(await second.SupportsOnlineIndexRebuildAsync());
        var capabilities = await second.GetCapabilitiesAsync();

        Assert.Equal(1, _server.CapabilityReads);
        Assert.Equal(2, _server.IdentityReads);
        Assert.Equal(16, capabilities.MajorVersion);
        Assert.True(capabilities.Has("view server state"));
        // The connection's other repositories get them too, without asking the server.
        Assert.Same(capabilities, shared.Known);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ANewVersionOrStartTime_ReadsTheServerInfoAgain(bool upgraded, bool restarted)
    {
        await Session().Repo.GetCapabilitiesAsync();
        if (upgraded)
        {
            _server.Version = "Microsoft SQL Server 2022 (RTM-CU16)";
            _server.Capabilities = _server.Capabilities with { MajorVersion = 17 };
        }
        if (restarted)
            _server.StartedAt = Started.AddDays(3);

        var capabilities = await Session().Repo.GetCapabilitiesAsync();

        Assert.Equal(2, _server.CapabilityReads);
        Assert.Equal(upgraded ? 17 : 16, capabilities.MajorVersion);
    }

    [Fact]
    public async Task PermissionsThatCouldntBeListed_AreNeverReusedNextSession()
    {
        _server.Capabilities = ServerCapabilities.From(ServerCapabilities.ExpressEdition, "16.0.4135.4", permissions: null);
        await Session().Repo.GetCapabilitiesAsync();
        await Session().Repo.GetCapabilitiesAsync();
        Assert.Equal(2, _server.CapabilityReads);
    }

    [Fact]
    public async Task PastSevenDays_ItIsReadAgain()
    {
        await Session().Repo.GetCapabilitiesAsync();
        _time.Advance(TimeSpan.FromDays(8));
        await Session().Repo.GetCapabilitiesAsync();
        Assert.Equal(2, _server.CapabilityReads);
    }

    [Fact]
    public async Task WithinOneSession_ItIsReadOnce()
    {
        var (repo, _) = Session();
        await repo.GetCapabilitiesAsync();
        await repo.IsAzureSqlDatabaseAsync();
        await repo.GetCapabilitiesAsync();
        Assert.Equal(1, _server.CapabilityReads);
        Assert.Equal(1, _server.IdentityReads);
    }

    [Fact]
    public async Task APermissionFailureOnTheConnection_ForgetsTheCachedCopy()
    {
        var (repo, shared) = Session();
        await repo.GetCapabilitiesAsync();

        // What BaseRepository does when a query fails for a permission: gone before Forget returns.
        shared.Forget();
        Assert.Equal(0, _cache.Store.Count);

        await Session().Repo.GetCapabilitiesAsync();
        Assert.Equal(2, _server.CapabilityReads);
    }

    [Fact]
    public async Task APermissionCheck_ForgetsThem_SoAGrantIsSeen()
    {
        var (repo, _) = Session();
        await repo.GetCapabilitiesAsync();
        await repo.CheckPermissionsAsync();
        // Straight after the check, another session doesn't find the old copy.
        Assert.Equal(0, _cache.Store.Count);

        _server.Capabilities = _server.Capabilities with { Permissions = new HashSet<string>(["VIEW SERVER STATE", "VIEW ANY DEFINITION"]) };
        Assert.True((await repo.GetCapabilitiesAsync()).Has("VIEW ANY DEFINITION"));
    }

    [Fact]
    public async Task APermissionCheck_ForgetsTheConnectionsConfigChecksAndSecurityAudit_ButNothingElse()
    {
        // #261: the two say what the login couldn't read rather than fail, so a GRANT must be seen
        // after a permission check. Other kinds, and other connections, are kept.
        var hr = Guid.Parse("0b6a3c1e-7d0f-4b52-8e33-9c1f2a7d4e02");
        var limit = _settings.SizeLimitBytes;
        _cache.Store.Put(new CacheKey(Sales, CacheKind.ConfigChecks), "checks", "v", Noon.UtcDateTime, limit);
        _cache.Store.Put(new CacheKey(Sales, CacheKind.SecurityAudit), "audit", null, Noon.UtcDateTime, limit);
        _cache.Store.Put(new CacheKey(Sales, CacheKind.IndexFragmentation, "10|1000"), "scan", "v", Noon.UtcDateTime, limit);
        _cache.Store.Put(new CacheKey(hr, CacheKind.SecurityAudit), "audit", null, Noon.UtcDateTime, limit);

        var (repo, _) = Session();
        await repo.CheckPermissionsAsync();

        Assert.Null(_cache.Store.Get<string>(new CacheKey(Sales, CacheKind.ConfigChecks)));
        Assert.Null(_cache.Store.Get<string>(new CacheKey(Sales, CacheKind.SecurityAudit)));
        Assert.NotNull(_cache.Store.Get<string>(new CacheKey(Sales, CacheKind.IndexFragmentation, "10|1000")));
        Assert.NotNull(_cache.Store.Get<string>(new CacheKey(hr, CacheKind.SecurityAudit)));
        Assert.Equal([CacheKind.ConfigChecks, CacheKind.SecurityAudit], CacheKind.All.Where(k => k.ReadAgainAfterPermissionCheck));
    }

    [Fact]
    public async Task WithTheCacheOff_ItAsksTheServerAsBefore_WithoutTheIdentityCheck()
    {
        _settings = new CacheSettings(Enabled: false);
        await Session().Repo.GetCapabilitiesAsync();
        await Session().Repo.GetCapabilitiesAsync();
        Assert.Equal(2, _server.CapabilityReads);
        Assert.Equal(0, _server.IdentityReads);
    }

    [Fact]
    public async Task ServerInfo_IsntShownByAPage_SoNoChip()
    {
        using var scope = CacheScope.Begin(live: false);
        await Session().Repo.GetCapabilitiesAsync();
        await Session().Repo.GetCapabilitiesAsync();
        Assert.Null(scope.Summary.Kind);
    }

    [Fact]
    public async Task TheIdentityValidator_JoinsVersionAndStartTime()
    {
        Assert.Equal("v", new ServerIdentity("v", null).Validator);
        Assert.Equal("v|2026-11-01T08:00:00.0000000", new ServerIdentity("v", Started).Validator);
        Assert.Equal(_server.Version, (await Session().Repo.GetServerIdentityAsync()).Version);
    }

    [Fact]
    public void WaitStatsRepository_HandsServerCallsToItsDecorator()
    {
        IServerRepository? made = null;
        var repo = new WaitStatsRepository(new SqlTarget(""), new ServerCapabilitiesCache(),
            new RepositoryDecorators(Server: (inner, shared) => made = new CachingServerRepository(inner, _cache, Sales, shared)));
        Assert.NotNull(repo);
        Assert.IsType<CachingServerRepository>(made);
    }

    [Fact]
    public async Task AQueryErrorReadingTheIdentity_ReadsTheCapabilitiesAsWithoutTheCache_AndDoesntReuseThem()
    {
        _server.IdentityFails = Failure(-2, "Execution Timeout Expired.");
        Assert.True(await Session().Repo.IsAzureSqlDatabaseAsync());

        _server.IdentityFails = null;
        await Session().Repo.GetCapabilitiesAsync();
        Assert.Equal(2, _server.CapabilityReads);
    }

    [Fact]
    public async Task AServerThatCantBeReached_FailsOnce_WithoutWaitingForTheCapabilitiesToo()
    {
        _server.IdentityFails = Failure(53, "A network-related or instance-specific error occurred.");
        await Assert.ThrowsAsync<WaitStatsException>(() => Session().Repo.GetCapabilitiesAsync());
        Assert.Equal(0, _server.CapabilityReads);
    }

    [Fact]
    public async Task AFailedIdentityCheck_OnAHit_ReadsTheServerOnce()
    {
        await Session().Repo.GetCapabilitiesAsync();
        _server.IdentityFails = Failure(-2, "Execution Timeout Expired.");

        await Session().Repo.GetCapabilitiesAsync();

        Assert.Equal(2, _server.CapabilityReads);
        // Checked once, not again for the read that follows.
        Assert.Equal(2, _server.IdentityReads);
    }

    private static WaitStatsException Failure(int number, string message) =>
        new("ServerRepository", "GetServerIdentityAsync", new InvalidOperationException(message), SqlFailure.Classify(number, message));

    /// <summary>The server: its identity and capabilities, and how often each was asked.</summary>
    private sealed class FakeServer : IServerRepository
    {
        public string Version { get; set; } = "Microsoft SQL Server 2022 (RTM-CU15)";
        public DateTime? StartedAt { get; set; } = Started;
        public ServerCapabilities Capabilities { get; set; } =
            ServerCapabilities.From(ServerCapabilities.AzureSqlDatabaseEdition, "16.0.4135.4", ["VIEW SERVER STATE"]);
        public ServerCapabilitiesCache? Shared { get; set; }
        public int IdentityReads { get; private set; }
        public int CapabilityReads { get; private set; }
        public WaitStatsException? IdentityFails { get; set; }

        public Task<ServerIdentity> GetServerIdentityAsync(CancellationToken cancellationToken = default)
        {
            IdentityReads++;
            return IdentityFails is { } failure
                ? Task.FromException<ServerIdentity>(failure)
                : Task.FromResult(new ServerIdentity(Version, StartedAt));
        }

        public Task<DatabaseIdentity> GetDatabaseIdentityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DatabaseIdentity(5, "Sales", Started));

        // As ServerRepository does: through the connection's shared capabilities.
        public Task<ServerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            Shared!.GetAsync(() =>
            {
                CapabilityReads++;
                return Task.FromResult(Capabilities);
            }, cancellationToken);

        public async Task<bool> IsAzureSqlDatabaseAsync(CancellationToken cancellationToken = default) =>
            (await GetCapabilitiesAsync(cancellationToken)).IsAzureSqlDatabase;

        public async Task<bool> SupportsOnlineIndexRebuildAsync(CancellationToken cancellationToken = default) =>
            (await GetCapabilitiesAsync(cancellationToken)).SupportsOnlineIndexRebuild;

        public Task<PermissionProbe> CheckPermissionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PermissionProbe(5, "reporting", "reporting", "Sales", true, true, false, new HashSet<string>()));
    }
}
