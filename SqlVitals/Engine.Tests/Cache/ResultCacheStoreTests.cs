using System.Text;
using Microsoft.Data.Sqlite;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>cache.db (#257): where it is, what is in it, and what happens when it can't be used.</summary>
public sealed class ResultCacheStoreTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly Guid Hr    = Guid.Parse("0b8a3c11-0c7e-4c55-8f0a-55f2b3e4d602");
    private static readonly CacheKind Sizes = new("table-sizes", 1, CacheAgeClass.CatalogSnapshot);
    private static readonly CacheKind Text  = new("query-text", 1, CacheAgeClass.Immutable, CacheSensitivity.QueryText);
    private static readonly DateTime Noon = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private const long Unlimited = long.MaxValue;

    private readonly CacheTestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private sealed record Payload(string Name, int Rows);

    [Fact]
    public void DefaultPath_IsCacheDb_InLocalAppData_ApartFromTheHistory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, "SqlVitals", "cache.db"), ResultCacheStore.DefaultPath);
        Assert.NotEqual(HistoryWriter.DefaultPath, ResultCacheStore.DefaultPath);
        Assert.Equal(Path.GetDirectoryName(HistoryWriter.DefaultPath), Path.GetDirectoryName(ResultCacheStore.DefaultPath));
    }

    [Fact]
    public void FirstUse_CreatesTheFile_AndAnEntryReadsBackAsSaved()
    {
        var store = _files.Store();
        Assert.False(File.Exists(_files.CachePath));
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes, "Sales")));
        Assert.True(File.Exists(_files.CachePath));

        store.Put(new CacheKey(Sales, Sizes, "Sales"), new Payload("dbo.Orders", 42), "v1", Noon, Unlimited);

        var entry = store.Get<Payload>(new CacheKey(Sales, Sizes, "Sales"));
        Assert.NotNull(entry);
        Assert.Equal(new Payload("dbo.Orders", 42), entry.Value);
        Assert.Equal(Noon, entry.AsOfUtc);
        Assert.True(entry.IsValidFor("v1"));
        Assert.False(entry.IsValidFor("v2"));
        // Another scope, connection or kind is another entry.
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes, "HR")));
        Assert.Null(store.Get<Payload>(new CacheKey(Hr, Sizes, "Sales")));
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Text, "Sales")));
    }

    [Fact]
    public void Put_ReplacesTheEntryBefore()
    {
        var store = _files.Store();
        var key = new CacheKey(Sales, Sizes);
        store.Put(key, new Payload("old", 1), "v1", Noon, Unlimited);
        store.Put(key, new Payload("new", 2), "v2", Noon.AddHours(1), Unlimited);

        var entry = store.Get<Payload>(key)!;
        Assert.Equal("new", entry.Value.Name);
        Assert.Equal(Noon.AddHours(1), entry.AsOfUtc);
        Assert.True(entry.IsValidFor("v2"));
        Assert.Equal(1, store.Count);
    }

    // ── Encryption ────────────────────────────────────────────────────────

    [Fact]
    public void Payloads_AreDpapiEncrypted_AndAnotherEntropyCantReadThem_ItIsAMissAndDeleted()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var key = new CacheKey(Sales, Sizes);
        _files.Store(new UserPayloadProtector()).Put(key, new Payload("dbo.CustomerSecrets", 7), "v1", Noon, Unlimited);

        // The payload is neither the JSON nor readable text.
        var bytes = File.ReadAllBytes(_files.CachePath);
        Assert.False(Contains(bytes, "CustomerSecrets"));
        Assert.NotNull(_files.Store(new UserPayloadProtector()).Get<Payload>(key));

        // The same file read with other entropy (or a newer encryption): a miss, and the entry is gone.
        var other = _files.Store(new UserPayloadProtector("SqlVitals.Cache.v2"));
        Assert.Null(other.Get<Payload>(key));
        Assert.Equal(0, other.Count);
    }

    [Fact]
    public void ACopyReadByAnotherWindowsUser_IsAMiss_AndTheEntryIsDeleted()
    {
        var key = new CacheKey(Sales, Sizes);
        _files.Store().Put(key, new Payload("dbo.Orders", 1), null, Noon, Unlimited);

        var copy = Path.Combine(_files.Folder, "copy.db");
        File.Copy(_files.CachePath, copy);
        var otherUser = new ResultCacheStore(copy, new OtherUserProtector());

        Assert.Null(otherUser.Get<Payload>(key));
        Assert.Equal(0, otherUser.Count);
    }

    [Fact]
    public void NoServerName_Login_Password_OrConnectionString_IsInTheFile()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string server = "PROD-SQL-SECRET01", login = "sa_reporting", password = "Hunter2!Pa55";
        var connectionString = $"Data Source={server};User ID={login};Password={password};";
        var store = _files.Store(new UserPayloadProtector());

        // What a caching repository could be handed: the result holds the names, the key only the id.
        store.Put(new CacheKey(Sales, Sizes, "Sales"), new { Server = server, Login = login, Password = password, connectionString },
                  validator: $"Microsoft SQL Server 2022 on {server}", Noon, Unlimited);
        store.Get<Payload>(new CacheKey(Sales, Sizes, "Sales"));

        var bytes = File.ReadAllBytes(_files.CachePath);
        foreach (var secret in new[] { server, login, password, connectionString, "Data Source" })
        {
            Assert.False(Contains(bytes, secret), $"\"{secret}\" is in cache.db as UTF-8");
            Assert.False(Contains(bytes, secret, Encoding.Unicode), $"\"{secret}\" is in cache.db as UTF-16");
        }
        Assert.True(Contains(bytes, Sales.ToString("D")));
    }

    private static bool Contains(byte[] haystack, string text, Encoding? encoding = null)
    {
        var needle = (encoding ?? Encoding.UTF8).GetBytes(text);
        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    // ── Misses ────────────────────────────────────────────────────────────

    [Fact]
    public void AnOldSchemaVersion_IsAMiss_AndIsDeleted()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes), new Payload("dbo.Orders", 1), null, Noon, Unlimited);

        var newer = Sizes with { SchemaVersion = 2 };
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, newer)));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void APayloadThatWontDeserialize_IsAMiss_AndIsDeleted()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes), "just a string", null, Noon, Unlimited);

        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes)));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void ADamagedFile_IsDeletedAndStartedAgain_AndNothingThrows()
    {
        File.WriteAllText(_files.CachePath, "This is not a SQLite database, it is a damaged cache.db.");
        var store = _files.Store();

        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes)));
        store.Put(new CacheKey(Sales, Sizes), new Payload("dbo.Orders", 1), null, Noon, Unlimited);
        Assert.Equal("dbo.Orders", store.Get<Payload>(new CacheKey(Sales, Sizes))!.Value.Name);
        Assert.Contains(_files.Log, m => m.Contains("deleted and started again", StringComparison.Ordinal));
    }

    [Fact]
    public void AFileOfANewerVersion_IsStartedAgain()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes), new Payload("dbo.Orders", 1), null, Noon, Unlimited);
        using (var conn = new SqliteConnection($"Data Source={_files.CachePath};Pooling=False"))
        {
            conn.Open();
            using var command = conn.CreateCommand();
            command.CommandText = "PRAGMA user_version = 99;";
            command.ExecuteNonQuery();
        }

        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes)));
        Assert.Equal(0, store.Count);
    }

    // ── Invalidation ──────────────────────────────────────────────────────

    [Fact]
    public void DeleteConnection_DropsOnlyThatConnectionsEntries()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes, "a"), new Payload("a", 1), null, Noon, Unlimited);
        store.Put(new CacheKey(Sales, Text, "b"), new Payload("b", 1), null, Noon, Unlimited);
        store.Put(new CacheKey(Hr, Sizes, "a"), new Payload("c", 1), null, Noon, Unlimited);

        Assert.Equal(2, store.DeleteConnection(Sales));
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes, "a")));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Hr, Sizes, "a")));
    }

    [Fact]
    public void DeleteKind_DropsOneConnectionsOrEveryConnectionsEntriesOfThatKind()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes), new Payload("a", 1), null, Noon, Unlimited);
        store.Put(new CacheKey(Hr, Sizes), new Payload("b", 1), null, Noon, Unlimited);
        store.Put(new CacheKey(Sales, Text), new Payload("c", 1), null, Noon, Unlimited);

        Assert.Equal(1, store.DeleteKind(Sizes.Name, Sales));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Hr, Sizes)));
        Assert.Equal(1, store.DeleteKind(Sizes.Name));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Text)));
    }

    [Fact]
    public void Purge_DeletesWhatIsPastItsMaximumAge_UnknownKinds_AndOtherSchemaVersions()
    {
        var time  = new ManualTime(new DateTimeOffset(Noon));
        var store = _files.Store(time: time);
        var kinds = new[] { Sizes, Text };
        store.Put(new CacheKey(Sales, Sizes, "old"), new Payload("old", 1), null, Noon.AddHours(-2), Unlimited);
        store.Put(new CacheKey(Sales, Sizes, "new"), new Payload("new", 1), null, Noon.AddMinutes(-10), Unlimited);
        store.Put(new CacheKey(Sales, Text, "never"), new Payload("text", 1), null, Noon.AddYears(-1), Unlimited);
        store.Put(new CacheKey(Sales, new CacheKind("gone", 1, CacheAgeClass.Immutable)), new Payload("gone", 1), null, Noon, Unlimited);
        store.Put(new CacheKey(Hr, Sizes with { SchemaVersion = 0 }), new Payload("older", 1), null, Noon, Unlimited);

        // Normal: sizes keep an hour; query text by id never expires.
        Assert.Equal(3, store.Purge(new CacheSettings(), kinds));
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes, "old")));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Sizes, "new")));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Text, "never")));

        // Short keeps them 15 minutes; 10 is still fine, 20 isn't.
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, store.Purge(new CacheSettings(Freshness: CacheFreshness.Short), kinds));
    }

    [Fact]
    public void TheSizeLimit_DropsTheLeastRecentlyUsedFirst()
    {
        var time  = new ManualTime(new DateTimeOffset(Noon));
        var store = _files.Store(time: time);
        foreach (var name in new[] { "a", "b", "c" })
        {
            store.Put(new CacheKey(Sales, Sizes, name), new Payload(RandomText(4000), 1), null, Noon, Unlimited);
            time.Advance(TimeSpan.FromMinutes(1));
        }
        // "a" is read, so "b" is now the least recently used.
        store.Get<Payload>(new CacheKey(Sales, Sizes, "a"));

        Assert.Equal(1, store.EnforceSizeLimit(store.PayloadBytes - 1));
        Assert.Null(store.Get<Payload>(new CacheKey(Sales, Sizes, "b")));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Sizes, "a")));
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Sizes, "c")));
    }

    [Fact]
    public void Put_KeepsTheFileUnderItsLimit()
    {
        var time  = new ManualTime(new DateTimeOffset(Noon));
        var store = _files.Store(time: time);
        store.Put(new CacheKey(Sales, Sizes, "a"), new Payload(RandomText(4000), 1), null, Noon, Unlimited);
        var one = store.PayloadBytes;
        time.Advance(TimeSpan.FromMinutes(1));
        store.Put(new CacheKey(Sales, Sizes, "b"), new Payload(RandomText(4000), 1), null, Noon, sizeLimitBytes: one + 100);

        Assert.Equal(1, store.Count);
        Assert.NotNull(store.Get<Payload>(new CacheKey(Sales, Sizes, "b")));
    }

    // Compresses badly, so its size is known.
    private static string RandomText(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)Random.Shared.Next('a', 'z' + 1)).ToArray());

    [Fact]
    public void Clear_DeletesTheFile()
    {
        var store = _files.Store();
        store.Put(new CacheKey(Sales, Sizes), new Payload("a", 1), null, Noon, Unlimited);
        Assert.True(store.SizeOnDisk > 0);

        Assert.True(store.Clear());
        Assert.False(File.Exists(_files.CachePath));
        Assert.Equal(0, store.SizeOnDisk);
        Assert.Equal(0, store.Count);
    }
}
