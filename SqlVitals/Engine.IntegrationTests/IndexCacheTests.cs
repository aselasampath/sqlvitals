using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.IntegrationTests;

/// <summary>
/// Index Health and Stale Statistics through the cache (#258), against a real server: what the
/// server returns survives the cache as it was read, and the validators it reads say the same
/// thing twice, so the second read is served from the cache.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class IndexCacheTests(SqlServerFixture server) : IDisposable
{
    private static readonly Guid Connection = Guid.Parse("3d9b8f0e-58c1-4a6e-9e1f-6a0b5c2d7e03");

    private readonly string _folder = Directory.CreateTempSubdirectory("SqlVitalsIndexCache").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* still open */ }
    }

    // A new session's repositories over the same cache.db, as the app's repository factory makes them.
    private IWaitStatsRepository Session(ResultCache cache) =>
        new WaitStatsRepository(server.Target, new ServerCapabilitiesCache(), new RepositoryDecorators(
            Index: (indexes, serverRepo) => new CachingIndexRepository(indexes, serverRepo, cache, Connection)));

    [SqlServerFact]
    public async Task TheSecondSession_IsServedFromTheCache_AsTheServerSaidIt()
    {
        var cache = new ResultCache(new ResultCacheStore(Path.Combine(_folder, "cache.db"), new PlainProtector()), () => new CacheSettings());

        List<Models.IndexFragmentation> scanned;
        List<Models.StaleStatistic> stale;
        using (var first = CacheScope.Begin(live: false))
        {
            var repo = Session(cache);
            scanned = (await repo.GetIndexFragmentationAsync(0, 0)).ToList();
            stale   = (await repo.GetStaleStatisticsAsync()).ToList();
            await repo.GetIndexHealthAsync();
            await repo.GetDuplicateIndexesAsync();
            await repo.GetIndexUsagePatternsAsync();
            Assert.All(first.Summary.Reads, r => Assert.Equal(CacheSource.Live, r.Source));
        }

        using var second = CacheScope.Begin(live: false);
        var again = Session(cache);
        Assert.Equal(scanned, await again.GetIndexFragmentationAsync(0, 0));
        Assert.Equal(stale, await again.GetStaleStatisticsAsync());
        await again.GetIndexHealthAsync();
        await again.GetDuplicateIndexesAsync();
        await again.GetIndexUsagePatternsAsync();

        Assert.Equal(5, second.Summary.Reads.Count);
        Assert.All(second.Summary.Reads, r => Assert.Equal(CacheSource.Verified, r.Source));
        Assert.NotEmpty(scanned);
    }

    // The payload as it is, so this test is about the server and the validators, not DPAPI (which CI's Linux lacks).
    private sealed class PlainProtector : IPayloadProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] encrypted) => encrypted;
    }
}
