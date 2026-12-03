using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>
/// Config Checks and Security Audit through the cache (#261), against a real server: what the
/// server returns survives the cache as it was read, the config checks' validator says the same
/// thing twice (so the second open is verified) and moves on when a database's option changes, and
/// the audit is served by age.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConfigSecurityCacheTests(SqlServerFixture server) : IDisposable
{
    private static readonly Guid Connection = Guid.Parse("c4f1d2a9-6e3b-4c57-8d10-2a9e7b5f6c05");

    private readonly string _folder = Directory.CreateTempSubdirectory("SqlVitalsConfigCache").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* still open */ }
    }

    // A new session's repositories over the same cache.db, as the app's repository factory makes them.
    private IWaitStatsRepository Session(ResultCache cache) =>
        new WaitStatsRepository(server.Target, new ServerCapabilitiesCache(), new RepositoryDecorators(
            Configuration: configuration => new CachingConfigurationRepository(configuration, cache, Connection),
            SecurityAudit: audit => new CachingSecurityAuditRepository(audit, cache, Connection)));

    private ResultCache NewCache() =>
        new(new ResultCacheStore(Path.Combine(_folder, "cache.db"), new PlainProtector()), () => new CacheSettings());

    [SqlServerFact]
    public async Task TheSecondSession_IsServedFromTheCache_AsTheServerSaidIt()
    {
        var cache = NewCache();

        ConfigChecks.ConfigCheckList checks;
        Security.SecurityFindingList audit;
        using (var first = CacheScope.Begin(live: false))
        {
            var repo = Session(cache);
            checks = await repo.GetConfigurationChecksAsync();
            audit  = await repo.GetSecurityAuditAsync();
            Assert.Equal([CacheSource.Live, CacheSource.Live], first.Summary.Reads.Select(r => r.Source));
        }
        Assert.False(checks.PartlyFailed, checks.Problem);
        Assert.False(audit.PartlyFailed, audit.Problem);

        using var second = CacheScope.Begin(live: false);
        var again = Session(cache);
        var cachedChecks = await again.GetConfigurationChecksAsync();
        var cachedAudit  = await again.GetSecurityAuditAsync();

        Assert.Equal(checks.Checks, cachedChecks.Checks);
        Assert.Equal(checks.Problem, cachedChecks.Problem);
        Assert.Equal(audit.Findings, cachedAudit.Findings);
        Assert.Equal((audit.Problem, audit.Available), (cachedAudit.Problem, cachedAudit.Available));
        Assert.Equal([(CacheKind.ConfigChecks, CacheSource.Verified), (CacheKind.SecurityAudit, CacheSource.Cache)],
                     second.Summary.Reads.Select(r => (r.Kind, r.Source)));
    }

    [SqlServerFact]
    public async Task TheConfigValidator_IsTheSameTwice_AndMovesOnWhenADatabaseOptionChanges()
    {
        var source = new ConfigurationRepository(server.Target);
        var before = await source.GetConfigurationValidatorAsync();
        Assert.Equal(before, await source.GetConfigurationValidatorAsync());
        // Every column was read: none is NULL on SQL Server but those Azure lacks.
        Assert.DoesNotContain("|-|", before, StringComparison.Ordinal);

        await server.DescribeAsync($"ALTER DATABASE [{SqlServerFixture.Database}] SET AUTO_SHRINK ON;");
        try
        {
            var shrinking = await source.GetConfigurationValidatorAsync();
            Assert.NotEqual(before, shrinking);

            // Through the cache: checks kept while it was on are no longer used once it is off.
            var cache = NewCache();
            var kept = await Session(cache).GetConfigurationChecksAsync();
            Assert.Contains(kept.Checks, c => c.Kind == ConfigChecks.ConfigCheckKind.AutoShrink && c.Scope == SqlServerFixture.Database && c.IsWarning);
            await server.DescribeAsync($"ALTER DATABASE [{SqlServerFixture.Database}] SET AUTO_SHRINK OFF;");
            using var scope = CacheScope.Begin(live: false);
            var checks = await Session(cache).GetConfigurationChecksAsync();
            Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
            Assert.DoesNotContain(checks.Checks, c => c.Kind == ConfigChecks.ConfigCheckKind.AutoShrink && c.Scope == SqlServerFixture.Database);
        }
        finally
        {
            await server.DescribeAsync($"ALTER DATABASE [{SqlServerFixture.Database}] SET AUTO_SHRINK OFF;");
        }
    }

    // The payload as it is, so this test is about the server and the validators, not DPAPI (which CI's Linux lacks).
    private sealed class PlainProtector : IPayloadProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] encrypted) => encrypted;
    }
}
