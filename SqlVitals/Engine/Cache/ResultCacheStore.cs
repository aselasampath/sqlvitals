using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// One cached result's place (#257): the saved connection's id (never its server or login), the
/// kind, and a scope within it, such as a database or an object; empty for a whole server's.
/// </summary>
public sealed record CacheKey(Guid ConnectionId, CacheKind Kind, string Scope = "");

/// <summary>A cached result as it was read from <c>cache.db</c>.</summary>
/// <param name="ValidatorHash">The validator it was saved with, hashed; null when it has none.</param>
public sealed record CacheEntry<T>(T Value, DateTime AsOfUtc, string? ValidatorHash)
{
    /// <summary>Whether the server's validator now is the one it was saved with.</summary>
    public bool IsValidFor(string? validator) => ValidatorHash == ResultCacheStore.Hash(validator);
}

/// <summary>
/// <c>%LocalAppData%\SqlVitals\cache.db</c> (#257): SqlVitals' cached results, apart from
/// <c>history.db</c>. Each row has plain key columns and one payload: the result as JSON,
/// compressed, then encrypted by <see cref="IPayloadProtector"/>. No server name, login, password
/// or connection string is written, and the validator is kept only as a hash.
/// </summary>
/// <remarks>
/// Deleting the file loses nothing: anything that goes wrong with it (damaged, written by another
/// version, encrypted for another user) is a miss, and a damaged file is deleted and started again.
/// No method throws; a failure is logged and answered as a miss. The Collector service never opens it.
/// </remarks>
public sealed class ResultCacheStore
{
    private const int SchemaVersion = 1;

    private const string CreateSchemaSql =
        """
        CREATE TABLE IF NOT EXISTS entries (
            connection_id  TEXT    NOT NULL,
            kind           TEXT    NOT NULL,
            scope          TEXT    NOT NULL,
            validator      TEXT    NULL,
            as_of_utc      INTEGER NOT NULL,
            last_used_utc  INTEGER NOT NULL,
            schema_version INTEGER NOT NULL,
            size           INTEGER NOT NULL,
            payload        BLOB    NOT NULL,
            PRIMARY KEY (connection_id, kind, scope)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS entries_last_used ON entries (last_used_utc);
        """;

    private static readonly JsonSerializerOptions Json = new() { IncludeFields = false };

    private readonly IPayloadProtector _protector;
    private readonly TimeProvider _time;
    private readonly Action<string, Exception?> _log;
    private readonly object _gate = new();

    /// <param name="path">The file; <see cref="DefaultPath"/> in the app, a temp file in tests.</param>
    /// <param name="protector">DPAPI for the current user (<see cref="UserPayloadProtector"/>) in the app.</param>
    /// <param name="log">Told what went wrong, never what was in the file.</param>
    public ResultCacheStore(string path, IPayloadProtector protector, TimeProvider? time = null, Action<string, Exception?>? log = null)
    {
        Path       = path;
        _protector = protector;
        _time      = time ?? TimeProvider.System;
        _log       = log ?? ((_, _) => { });
    }

    /// <summary><c>%LocalAppData%\SqlVitals\cache.db</c>, beside <c>history.db</c> but apart from it.</summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlVitals", "cache.db");

    public string Path { get; }

    /// <summary>The validator as it is kept: SHA-256, so what the server said (its version string) isn't in the file.</summary>
    public static string? Hash(string? validator) =>
        validator is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(validator)));

    // ── Reading and writing ───────────────────────────────────────────────

    /// <summary>
    /// The entry, or null for a miss. One that won't decrypt or deserialize, or has another schema
    /// version, is deleted and is a miss. A hit is marked as used now, for the size limit.
    /// </summary>
    public CacheEntry<T>? Get<T>(CacheKey key) => Run(conn =>
    {
        var row = conn.QueryFirstOrDefault<Row>(
            "SELECT validator AS Validator, as_of_utc AS AsOfMs, schema_version AS SchemaVersion, payload AS Payload " +
            "FROM entries WHERE connection_id = @Id AND kind = @Kind AND scope = @Scope;", Params(key));
        if (row is null)
            return null;

        T? value = default;
        var readable = row.SchemaVersion == key.Kind.SchemaVersion && TryRead(row.Payload, out value);
        if (!readable || value is null)
        {
            conn.Execute("DELETE FROM entries WHERE connection_id = @Id AND kind = @Kind AND scope = @Scope;", Params(key));
            return null;
        }

        conn.Execute("UPDATE entries SET last_used_utc = @Now WHERE connection_id = @Id AND kind = @Kind AND scope = @Scope;",
                     new { Id = Id(key.ConnectionId), Kind = key.Kind.Name, key.Scope, Now = NowMs() });
        return new CacheEntry<T>(value, FromMs(row.AsOfMs), row.Validator);
    }, fallback: null);

    /// <summary>Saves a result, replacing the one before, then keeps the file under <paramref name="sizeLimitBytes"/>.</summary>
    /// <param name="validator">What the server says now that tells whether it changed; kept only as a hash.</param>
    /// <param name="stillAllowed">Asked under the lock, just before writing: false writes nothing (the cache was turned off meanwhile).</param>
    public void Put<T>(CacheKey key, T value, string? validator, DateTime asOfUtc, long sizeLimitBytes, Func<bool>? stillAllowed = null)
    {
        byte[] payload;
        try
        {
            payload = _protector.Protect(Compress(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
        }
        catch (Exception ex)
        {
            _log($"Cache: a {key.Kind.Name} result couldn't be encrypted, so it wasn't kept", ex);
            return;
        }

        lock (_gate)
        {
            if (stillAllowed is not null && !stillAllowed())
                return;
            Write(key, payload, validator, asOfUtc, sizeLimitBytes);
        }
    }

    private void Write(CacheKey key, byte[] payload, string? validator, DateTime asOfUtc, long sizeLimitBytes) =>
        Run(conn =>
        {
            conn.Execute(
                """
                INSERT INTO entries (connection_id, kind, scope, validator, as_of_utc, last_used_utc, schema_version, size, payload)
                VALUES (@Id, @Kind, @Scope, @Validator, @AsOf, @Now, @Schema, @Size, @Payload)
                ON CONFLICT (connection_id, kind, scope) DO UPDATE SET
                    validator = excluded.validator, as_of_utc = excluded.as_of_utc, last_used_utc = excluded.last_used_utc,
                    schema_version = excluded.schema_version, size = excluded.size, payload = excluded.payload;
                """,
                new
                {
                    Id = Id(key.ConnectionId), Kind = key.Kind.Name, key.Scope, Validator = Hash(validator),
                    AsOf = ToMs(asOfUtc), Now = NowMs(), Schema = key.Kind.SchemaVersion, Size = (long)payload.Length, Payload = payload,
                });
            TrimTo(conn, sizeLimitBytes);
            return true;
        }, fallback: false);

    // ── Invalidation ──────────────────────────────────────────────────────

    public void Delete(CacheKey key) =>
        Run(conn => conn.Execute("DELETE FROM entries WHERE connection_id = @Id AND kind = @Kind AND scope = @Scope;", Params(key)), 0);

    /// <summary>Every entry of a connection (#257 rule 4: deleted, or its server or database changed).</summary>
    public int DeleteConnection(Guid connectionId) =>
        Run(conn => conn.Execute("DELETE FROM entries WHERE connection_id = @Id;", new { Id = Id(connectionId) }), 0);

    /// <summary>Every entry of a kind: one connection's, or every connection's when <paramref name="connectionId"/> is null.</summary>
    public int DeleteKind(string kind, Guid? connectionId = null) =>
        Run(conn => connectionId is { } id
            ? conn.Execute("DELETE FROM entries WHERE kind = @Kind AND connection_id = @Id;", new { Kind = kind, Id = Id(id) })
            : conn.Execute("DELETE FROM entries WHERE kind = @Kind;", new { Kind = kind }), 0);

    /// <summary>
    /// What no longer counts (#257): entries past their kind's maximum age (or how long it is kept, #260), of a kind this version
    /// doesn't know or another schema version of it, and the least recently used past the size limit.
    /// </summary>
    /// <param name="kinds">The kinds this version knows; <see cref="CacheKind.All"/> in the app.</param>
    /// <returns>How many entries were deleted.</returns>
    public int Purge(CacheSettings settings, IReadOnlyList<CacheKind>? kinds = null)
    {
        if (!File.Exists(Path))
            return 0;
        kinds ??= CacheKind.All;
        return Run(conn =>
        {
            var deleted = 0;
            var now = NowMs();
            foreach (var (name, schema) in conn.Query<(string, long)>("SELECT DISTINCT kind, schema_version FROM entries;").ToList())
            {
                var kind = kinds.FirstOrDefault(k => k.Name == name);
                if (kind is null || kind.SchemaVersion != schema)
                    deleted += conn.Execute("DELETE FROM entries WHERE kind = @Kind AND schema_version = @Schema;", new { Kind = name, Schema = schema });
            }
            foreach (var kind in kinds)
                if (settings.KeepFor(kind) is { } age)
                    deleted += conn.Execute("DELETE FROM entries WHERE kind = @Kind AND as_of_utc < @Before;",
                                            new { Kind = kind.Name, Before = now - (long)age.TotalMilliseconds });
            return deleted + TrimTo(conn, settings.SizeLimitBytes);
        }, fallback: 0);
    }

    /// <summary>Deletes the least recently used entries until the payloads fit in <paramref name="sizeLimitBytes"/>.</summary>
    public int EnforceSizeLimit(long sizeLimitBytes) =>
        File.Exists(Path) ? Run(conn => TrimTo(conn, sizeLimitBytes), 0) : 0;

    /// <summary>Deletes <c>cache.db</c>: Clear cache now, Off, and closing with Only while SqlVitals is open. False when it couldn't be.</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            try
            {
                foreach (var file in Files)
                    File.Delete(file);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("Cache: cache.db couldn't be deleted", ex);
                return false;
            }
        }
    }

    // ── What's in it ──────────────────────────────────────────────────────

    /// <summary>The file's size on disk; 0 when there is none.</summary>
    public long SizeOnDisk
    {
        get
        {
            long total = 0;
            foreach (var file in Files)
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists)
                        total += info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not counted */ }
            return total;
        }
    }

    /// <summary>What the payloads take, as the size limit counts it; 0 when there is no file.</summary>
    public long PayloadBytes => File.Exists(Path) ? Run(conn => conn.ExecuteScalar<long?>("SELECT SUM(size) FROM entries;") ?? 0, 0L) : 0;

    /// <summary>How many entries it holds; 0 when there is no file.</summary>
    public int Count => File.Exists(Path) ? Run(conn => conn.ExecuteScalar<int>("SELECT COUNT(*) FROM entries;"), 0) : 0;

    private IEnumerable<string> Files => [Path, Path + "-journal", Path + "-wal", Path + "-shm"];

    // ── The file ──────────────────────────────────────────────────────────

    // One operation on its own connection, under the lock. A damaged file, or one of a newer
    // schema, is deleted and the operation run once more on a new one; anything else is logged
    // and answered with the fallback.
    private T Run<T>(Func<SqliteConnection, T> operation, T fallback)
    {
        lock (_gate)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var conn = Open();
                    return operation(conn);
                }
                catch (Exception ex) when (attempt == 1 && IsUnusable(ex))
                {
                    _log("Cache: cache.db couldn't be read, so it was deleted and started again", ex);
                    SqliteConnection.ClearAllPools();
                    foreach (var file in Files)
                        try { File.Delete(file); } catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException) { /* the retry fails and says so */ }
                }
                catch (Exception ex)
                {
                    _log("Cache: cache.db couldn't be used; the server is read instead", ex);
                    return fallback;
                }
            }
        }
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource     = Path,
            Mode           = SqliteOpenMode.ReadWriteCreate,
            // A pooled connection keeps the file open, and Clear must be able to delete it.
            Pooling        = false,
            DefaultTimeout = 5,
        }.ToString());
        try
        {
            conn.Open();
            conn.Execute("PRAGMA busy_timeout = 5000;");
            var version = conn.ExecuteScalar<long>("PRAGMA user_version;");
            if (version > SchemaVersion)
                throw new NewerCacheException();
            if (version < SchemaVersion)
            {
                // Only takes effect before the first table: deleted entries give their space back.
                conn.Execute("PRAGMA auto_vacuum = FULL;");
                conn.Execute(CreateSchemaSql + $"PRAGMA user_version = {SchemaVersion};");
            }
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    // A written-by-a-newer-version file is a cache too: deleting it loses nothing.
    private sealed class NewerCacheException() : Exception("cache.db was written by a newer SqlVitals.");

    // SQLITE_CORRUPT (11), SQLITE_NOTADB (26), or a file of a newer schema.
    private static bool IsUnusable(Exception ex) =>
        ex is NewerCacheException || ex is SqliteException { SqliteErrorCode: 11 or 26 };

    private static int TrimTo(SqliteConnection conn, long sizeLimitBytes)
    {
        var total = conn.ExecuteScalar<long?>("SELECT SUM(size) FROM entries;") ?? 0;
        if (total <= sizeLimitBytes)
            return 0;

        var deleted = 0;
        using var tx = conn.BeginTransaction();
        foreach (var row in conn.Query<(string Id, string Kind, string Scope, long Size)>(
                     "SELECT connection_id, kind, scope, size FROM entries ORDER BY last_used_utc, as_of_utc;", transaction: tx).ToList())
        {
            if (total <= sizeLimitBytes)
                break;
            deleted += conn.Execute("DELETE FROM entries WHERE connection_id = @Id AND kind = @Kind AND scope = @Scope;",
                                    new { row.Id, row.Kind, row.Scope }, tx);
            total -= row.Size;
        }
        tx.Commit();
        return deleted;
    }

    // ── The payload ───────────────────────────────────────────────────────

    private bool TryRead<T>(byte[] payload, out T? value)
    {
        try
        {
            value = JsonSerializer.Deserialize<T>(Decompress(_protector.Unprotect(payload)), Json);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or NotSupportedException)
        {
            // Another user's, other entropy's, damaged, or a shape this version can't read: a miss.
            _log($"Cache: an entry couldn't be read ({ex.GetType().Name}), so it was deleted", null);
            value = default;
            return false;
        }
    }

    private static byte[] Compress(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(plain);
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var input  = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private sealed record Row(string? Validator, long AsOfMs, long SchemaVersion, byte[] Payload);

    private static object Params(CacheKey key) => new { Id = Id(key.ConnectionId), Kind = key.Kind.Name, key.Scope };

    private static string Id(Guid id) => id.ToString("D");

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static long ToMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
}
