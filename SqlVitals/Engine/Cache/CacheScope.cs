namespace SqlVitals.Engine.Cache;

/// <summary>Where one result came from (#257).</summary>
public enum CacheSource
{
    /// <summary>Read from the server on this load.</summary>
    Live,

    /// <summary>From the cache, within its maximum age.</summary>
    Cache,

    /// <summary>From the cache after a live check of its validator.</summary>
    Verified,

    /// <summary>Merged: part from the cache, part from the server (Query Store's closed intervals and the current one).</summary>
    Partly,
}

/// <summary>One result a read used, and where it came from.</summary>
/// <param name="AsOfUtc">When it was read from the server.</param>
/// <param name="VerifiedUtc">
/// When its validator was checked, for <see cref="CacheSource.Verified"/> and <see cref="CacheSource.Partly"/>;
/// for the latter, also when the rest was read live.
/// </param>
/// <param name="Note">What came from the cache, when it was only part: "Intervals before 10:00 from cache, after that live".</param>
/// <param name="CachedThroughUtc">
/// For <see cref="CacheSource.Partly"/> (#259): the cached part covers what started before it,
/// the rest was read live. Shown in the source chip's tooltip.
/// </param>
/// <param name="Expired">
/// Past its kind's maximum age, shown while the page reads it again in the background (#260,
/// <see cref="CacheKind.RefreshedInBackground"/>).
/// </param>
public sealed record CacheRead(CacheKind Kind, CacheSource Source, DateTime AsOfUtc, DateTime? VerifiedUtc = null, string? Note = null,
                               DateTime? CachedThroughUtc = null, bool Expired = false)
{
    public bool FromCache => Source != CacheSource.Live;
}

/// <summary>What a page's data came from, taken together (#257): its source chip's state.</summary>
public enum CacheSummaryKind
{
    /// <summary>Everything was read from the server.</summary>
    Live,

    /// <summary>Everything came from the cache.</summary>
    Cached,

    /// <summary>Everything came from the cache, and each was checked against the server.</summary>
    Verified,

    /// <summary>Some came from the cache, some from the server.</summary>
    PartlyCached,
}

/// <summary>The results one read used that a page shows, and what they add up to.</summary>
public sealed record CacheReadSummary(IReadOnlyList<CacheRead> Reads)
{
    /// <summary>Null when the read used nothing that can be cached: the page shows no chip.</summary>
    public CacheSummaryKind? Kind =>
        Reads.Count == 0                                       ? null
        : Reads.All(r => r.Source == CacheSource.Live)         ? CacheSummaryKind.Live
        : Reads.All(r => r.Source == CacheSource.Verified)     ? CacheSummaryKind.Verified
        : Reads.All(r => r.Source == CacheSource.Cache || r.Source == CacheSource.Verified) ? CacheSummaryKind.Cached
        :                                                        CacheSummaryKind.PartlyCached;

    /// <summary>When the oldest result from the cache was read from the server; null when none came from it.</summary>
    public DateTime? OldestCachedUtc => Reads.Where(r => r.FromCache).Select(r => (DateTime?)r.AsOfUtc).Min();

    /// <summary>When the cached results were last checked against the server: the earliest check.</summary>
    public DateTime? VerifiedUtc => Reads.Where(r => r.VerifiedUtc is not null).Select(r => r.VerifiedUtc).Min();

    /// <summary>When the newest live result was read, the live part of a partly cached one too (#259); null when none was.</summary>
    public DateTime? LiveUtc => Reads
        .Select(r => r.Source switch
        {
            CacheSource.Live   => r.AsOfUtc,
            CacheSource.Partly => r.VerifiedUtc,
            _                  => null,
        })
        .Max();

    public static CacheReadSummary Empty { get; } = new([]);

    /// <summary>The kinds shown past their maximum age (#260), which the page is to read again in the background.</summary>
    public IReadOnlyList<CacheKind> Expired => Reads.Where(r => r.Expired).Select(r => r.Kind).Distinct().ToList();

    /// <summary>
    /// <paramref name="earlier"/> with <paramref name="later"/>'s reads in place of its reads of the
    /// same kinds (#258): a part of a page read again on its own.
    /// </summary>
    public static CacheReadSummary Merge(CacheReadSummary earlier, CacheReadSummary later)
    {
        var kinds = later.Reads.Select(r => r.Kind).ToHashSet();
        return new CacheReadSummary([.. earlier.Reads.Where(r => !kinds.Contains(r.Kind)), .. later.Reads]);
    }
}

/// <summary>
/// One read of a page's data (#257), from start to end: the caching repositories say in it where
/// each result came from, and whether to bypass the cache. It flows with the read across awaits
/// (an <see cref="AsyncLocal{T}"/>), so neither the view models nor the repositories between hand it on.
/// </summary>
/// <remarks>
/// A page's view model begins one around each read; Refresh, F5 and the chip begin a
/// <see cref="Live"/> one. Once disposed it records nothing more, so work a read started that
/// outlives it can't change what the page says.
/// </remarks>
public sealed class CacheScope : IDisposable
{
    private static readonly AsyncLocal<CacheScope?> Ambient = new();

    private readonly CacheScope? _outer;
    private readonly List<CacheRead> _reads = [];
    private bool _ended;

    private CacheScope(bool live, bool refreshesExpired, CacheScope? outer)
    {
        Live             = live;
        RefreshesExpired = refreshesExpired;
        _outer           = outer;
    }

    /// <summary>The read in progress on this flow; null outside one.</summary>
    public static CacheScope? Current => Ambient.Value is { _ended: false } scope ? scope : null;

    /// <summary>Starts a read on this flow.</summary>
    /// <param name="live">Read the server, bypassing the cache, and replace what it holds.</param>
    /// <param name="refreshesExpired">
    /// Whoever reads will read again in the background what was shown past its maximum age (#260):
    /// only then is a <see cref="CacheKind.RefreshedInBackground"/> kind served expired.
    /// </param>
    public static CacheScope Begin(bool live, bool refreshesExpired = false)
    {
        var scope = new CacheScope(live, refreshesExpired, Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    /// <summary>Read the server, bypassing the cache, and replace what it holds.</summary>
    public bool Live { get; }

    /// <summary>What is shown past its maximum age is read again in the background afterwards (#260).</summary>
    public bool RefreshesExpired { get; }

    /// <summary>Says where a result came from. A kind no page shows (server info) isn't counted.</summary>
    public void Record(CacheRead read)
    {
        if (!read.Kind.Shown)
            return;
        lock (_reads)
            if (!_ended)
                _reads.Add(read);
    }

    /// <summary>What the read used so far.</summary>
    public CacheReadSummary Summary
    {
        get
        {
            lock (_reads)
                return _reads.Count == 0 ? CacheReadSummary.Empty : new CacheReadSummary(_reads.ToList());
        }
    }

    public void Dispose()
    {
        lock (_reads)
            _ended = true;
        if (ReferenceEquals(Ambient.Value, this))
            Ambient.Value = _outer;
    }
}
