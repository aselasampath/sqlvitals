using System.Collections.Concurrent;
using SqlVitals.Engine.Errors;

namespace SqlVitals.Engine.Cache;

/// <summary>A result read from the server, and its validator then.</summary>
/// <param name="Validator">What tells whether it has changed since (the server's version and start time); null for none.</param>
/// <param name="Keep">
/// Whether to keep it (#260): false for a result that holds something passing (a table locked
/// while it was read, a part that failed), which is shown but not kept. What was kept before stays.
/// </param>
public readonly record struct Fresh<T>(T Value, string? Validator, bool Keep = true);

/// <summary>What a read in parts (<see cref="ResultCache.ReadMergedAsync{TPart, T}"/>) answered (#259).</summary>
/// <param name="Value">The result: the cached part and the live one, merged.</param>
/// <param name="Source">
/// <see cref="CacheSource.Live"/> when nothing cached was used, <see cref="CacheSource.Partly"/>
/// when the rest was read live, <see cref="CacheSource.Verified"/> when everything was cached.
/// </param>
/// <param name="Keep">What to keep in place of the entry; null to leave it as it is.</param>
/// <param name="Forget">Delete the entry (it no longer holds, and there is nothing to keep).</param>
/// <param name="CachedThroughUtc">For <see cref="CacheSource.Partly"/>: the cached part covers what started before it.</param>
public sealed record MergedRead<TPart, T>(T Value, CacheSource Source, Fresh<TPart>? Keep = null, bool Forget = false,
                                          DateTime? CachedThroughUtc = null);

/// <summary>
/// Reading through the cache (#257): the caching repositories ask it, and it decides between the
/// cache and the server, by the settings, the read's <see cref="CacheScope"/>, the entry's
/// validator and its kind's maximum age. It says in the scope where each result came from.
/// </summary>
/// <remarks>
/// When an entry is no longer used (#257): Refresh (<see cref="CacheScope.Live"/>) replaces it; a
/// validator that no longer matches, or an age past the kind's maximum, reads it again; a
/// permission failure drops that connection's entries of the kind; settings that keep less drop
/// what they no longer allow (<see cref="ApplySettings"/>). The store handles the rest.
/// </remarks>
public sealed class ResultCache(ResultCacheStore store, Func<CacheSettings> settings, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // #261: when each connection's kind was last forgotten (ForgetKinds), counted in forgets, not
    // time; a read that began before it keeps nothing, so a result read before a GRANT isn't kept after it.
    private readonly ConcurrentDictionary<(Guid ConnectionId, string Kind), long> _forgotten = new();
    private long _forgets;

    public ResultCacheStore Store => store;

    /// <summary>The settings as they are now.</summary>
    public CacheSettings Settings => settings();

    /// <summary>
    /// The result for <paramref name="key"/>: from the cache when the settings allow it, the read
    /// doesn't bypass it, it is within its maximum age, and its validator (when it has one) still
    /// matches; otherwise from the server, and then kept.
    /// </summary>
    /// <param name="readLive">Reads the server: the result, and its validator now.</param>
    /// <param name="readValidator">
    /// Reads only the validator, cheaply; null for a kind kept by age alone. When it answers null
    /// (it couldn't be read), the entry isn't used.
    /// </param>
    public async Task<T> ReadAsync<T>(CacheKey key, Func<CancellationToken, Task<Fresh<T>>> readLive,
                                      Func<CancellationToken, Task<string?>>? readValidator, CancellationToken cancellationToken)
    {
        var now   = settings();
        var scope = CacheScope.Current;
        if (!now.Allows(key.Kind))
            return (await readLive(cancellationToken)).Value;

        if (scope is not { Live: true })
        {
            var entry = await Task.Run(() => store.Get<T>(key), CancellationToken.None);
            if (entry is not null)
            {
                var utc = _time.GetUtcNow().UtcDateTime;
                if (now.MaxAge(key.Kind) is { } age && utc - entry.AsOfUtc > age)
                {
                    // Past its maximum age: never shown as if current. A kind the page reads again in
                    // the background is shown as it is, saying so, if it still holds (#260).
                    if (scope is { RefreshesExpired: true } && key.Kind.RefreshedInBackground && now.KeepFor(key.Kind) is { } kept && utc - entry.AsOfUtc <= kept
                        && (readValidator is null || await readValidator(cancellationToken) is { } still && entry.IsValidFor(still)))
                    {
                        scope.Record(new CacheRead(key.Kind, CacheSource.Cache, entry.AsOfUtc, Expired: true));
                        return entry.Value;
                    }
                    await Task.Run(() => store.Delete(key), CancellationToken.None);
                }
                else if (readValidator is null)
                {
                    scope?.Record(new CacheRead(key.Kind, CacheSource.Cache, entry.AsOfUtc));
                    return entry.Value;
                }
                // No validator now (its read failed) proves nothing: not even an entry kept without one.
                else if (await readValidator(cancellationToken) is { } validator && entry.IsValidFor(validator))
                {
                    scope?.Record(new CacheRead(key.Kind, CacheSource.Verified, entry.AsOfUtc, _time.GetUtcNow().UtcDateTime));
                    return entry.Value;
                }
            }
        }

        return await ReadLiveAsync(key, readLive, scope, cancellationToken);
    }

    private async Task<T> ReadLiveAsync<T>(CacheKey key, Func<CancellationToken, Task<Fresh<T>>> readLive, CacheScope? scope,
                                           CancellationToken cancellationToken)
    {
        var began = Interlocked.Read(ref _forgets);
        Fresh<T> fresh;
        try
        {
            fresh = await readLive(cancellationToken);
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            // What the login could read before may not be what it can now.
            await Task.Run(() => store.DeleteKind(key.Kind.Name, key.ConnectionId), CancellationToken.None);
            throw;
        }

        var asOf  = _time.GetUtcNow().UtcDateTime;
        var limit = settings().SizeLimitBytes;
        // Turned off, or made stricter, while it read, or forgotten (#261): not kept. Asked again
        // inside the store's lock, so a Clear or a forget that ran meanwhile isn't undone by this write.
        if (fresh.Keep)
            await Task.Run(() => store.Put(key, fresh.Value, fresh.Validator, asOf, limit, () => StillKept(key, began)),
                           CancellationToken.None);
        scope?.Record(new CacheRead(key.Kind, CacheSource.Live, asOf));
        return fresh.Value;
    }

    /// <summary>
    /// A result made of a cached part and a live one (#259: Query Store's closed intervals and the
    /// rest). <paramref name="read"/> is given the cached entry (null when there is none, or it is
    /// past its kind's maximum age) and whether the read is live, checks the entry, reads what it
    /// lacks, and says where the result came from and what to keep. A live read (Refresh) reads
    /// everything from the server, and is given the entry only to merge what it read into it. A
    /// permission failure drops the connection's entries of the kind, as <see cref="ReadAsync{T}"/> does.
    /// </summary>
    /// <remarks>Ask <see cref="CacheSettings.Allows"/> first: this reads the cache whatever the settings.</remarks>
    public async Task<T> ReadMergedAsync<TPart, T>(CacheKey key, Func<CacheEntry<TPart>?, bool, CancellationToken, Task<MergedRead<TPart, T>>> read,
                                                   CancellationToken cancellationToken)
    {
        var scope = CacheScope.Current;
        var began = Interlocked.Read(ref _forgets);
        var entry = await Task.Run(() => store.Get<TPart>(key), CancellationToken.None);
        if (entry is not null && settings().MaxAge(key.Kind) is { } age && _time.GetUtcNow().UtcDateTime - entry.AsOfUtc > age)
        {
            await Task.Run(() => store.Delete(key), CancellationToken.None);
            entry = null;
        }

        MergedRead<TPart, T> result;
        try
        {
            result = await read(entry, scope is { Live: true }, cancellationToken);
        }
        catch (WaitStatsException ex) when (ex.Failure.IsPermission)
        {
            await Task.Run(() => store.DeleteKind(key.Kind.Name, key.ConnectionId), CancellationToken.None);
            throw;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (result.Keep is { } keep)
        {
            var limit = settings().SizeLimitBytes;
            await Task.Run(() => store.Put(key, keep.Value, keep.Validator, now, limit, () => StillKept(key, began)),
                           CancellationToken.None);
        }
        else if (result.Forget)
        {
            await Task.Run(() => store.Delete(key), CancellationToken.None);
        }

        scope?.Record(result.Source == CacheSource.Live || entry is null
            ? new CacheRead(key.Kind, CacheSource.Live, now)
            : new CacheRead(key.Kind, result.Source, entry.AsOfUtc, now,
                            CachedThroughUtc: result.Source == CacheSource.Partly ? result.CachedThroughUtc : null));
        return result.Value;
    }

    /// <summary>Forgets one result now, for example once the login's permissions may have changed.</summary>
    public void Forget(CacheKey key) => store.Delete(key);

    /// <summary>
    /// Forgets a connection's results of <paramref name="kinds"/> now (#261: after a permission
    /// check), and what a read that is running already would keep of them: it read before.
    /// </summary>
    public void ForgetKinds(Guid connectionId, IEnumerable<CacheKind> kinds)
    {
        // Counted before it deletes: a write that checks in between is deleted after it.
        var forget = Interlocked.Increment(ref _forgets);
        foreach (var kind in kinds)
        {
            _forgotten[(connectionId, kind.Name)] = forget;
            store.DeleteKind(kind.Name, connectionId);
        }
    }

    // Asked under the store's lock, just before a write: still allowed, and not forgotten since the read began.
    private bool StillKept(CacheKey key, long began) =>
        settings().Allows(key.Kind)
        && !(_forgotten.TryGetValue((key.ConnectionId, key.Kind.Name), out var forgot) && forgot > began);

    /// <summary>A connection was deleted, or its server or database changed: its results are no longer its.</summary>
    public Task ForgetConnectionAsync(Guid connectionId) => Task.Run(() => store.DeleteConnection(connectionId));

    /// <summary>
    /// The settings changed from <paramref name="before"/> to <paramref name="after"/> (#257): Off
    /// deletes <c>cache.db</c>; a stricter privacy setting deletes what it no longer allows straight
    /// away; a shorter freshness or a lower size limit purges what no longer fits.
    /// </summary>
    /// <param name="kinds">The kinds to consider; <see cref="CacheKind.All"/> in the app.</param>
    public void ApplySettings(CacheSettings before, CacheSettings after, IReadOnlyList<CacheKind>? kinds = null)
    {
        if (!after.Enabled)
        {
            store.Clear();
            return;
        }
        foreach (var kind in after.StricterThan(before, kinds))
            store.DeleteKind(kind.Name);
        if (after.Freshness != before.Freshness || after.SizeLimitMb < before.SizeLimitMb)
            store.Purge(after, kinds);
    }

    /// <summary>At start (#257): what has expired, or that this version can't use, is deleted.</summary>
    public int Purge(IReadOnlyList<CacheKind>? kinds = null) => store.Purge(settings(), kinds);
}
