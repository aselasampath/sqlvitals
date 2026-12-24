using SqlVitals.Engine.History;

namespace SqlVitals.Engine.Cache;

/// <summary>How long cached results are kept (#257): between sessions, or only while SqlVitals is open.</summary>
public enum CacheKeep
{
    /// <summary>Kept when SqlVitals closes, until they expire: the slow scans don't run again on the next start.</summary>
    BetweenSessions,

    /// <summary>Deleted when SqlVitals closes, or on the next start if it didn't close cleanly: for shared PCs or strict policies.</summary>
    WhileOpen,
}

/// <summary>How old a cached result may get before it is read again (#257): one choice for every kind.</summary>
// Settings' own words for the three choices, not the types.
#pragma warning disable CA1720
public enum CacheFreshness
{
    Short,
    Normal,
    Long,
}
#pragma warning restore CA1720

/// <summary>
/// How long a kind of result stays good (#257): each kind is one of these, and its maximum age is
/// the class's for the chosen <see cref="CacheFreshness"/>.
/// </summary>
public enum CacheAgeClass
{
    /// <summary>Edition, version, the Azure flag: 1, 7 or 30 days.</summary>
    ServerInfo,

    /// <summary>An index fragmentation scan: 2, 12 or 48 hours.</summary>
    FragmentationScan,

    /// <summary>Table and index sizes, database lists, config checks, the security audit: 15 minutes, 1 or 6 hours.</summary>
    CatalogSnapshot,

    /// <summary>Index usage, missing indexes, stale statistics: 10, 30 or 120 minutes.</summary>
    UsageStats,

    /// <summary>
    /// Never changes once read (a closed Query Store interval, a query's text or plan by id, a
    /// histogram for one <c>last_updated</c>): no maximum age. Only the size limit, a clear, or its
    /// validator removes it.
    /// </summary>
    Immutable,
}

/// <summary>What a kind holds that the user may not want kept (#257, #175).</summary>
public enum CacheSensitivity
{
    /// <summary>Names, sizes and figures only.</summary>
    None,

    /// <summary>Query text: kept as <see cref="QueryTextStorage"/> says, never when it is Off.</summary>
    QueryText,

    /// <summary>Plan XML, which quotes the query and its parameter values: kept only when query text is kept in full.</summary>
    Plan,

    /// <summary>
    /// Query text as the server has it, which a page shows and copies as it is (Query Store's
    /// statement text, #259): kept only when query text is kept in full, as plans are, since text
    /// without its literals couldn't stand in for it.
    /// </summary>
    RawQueryText,

    /// <summary>Statistics histogram step values: real column values.</summary>
    StatisticsValues,
}

/// <summary>
/// One kind of cached result (#257): its name in <c>cache.db</c>, the payload's schema version (a
/// new app version that changes the payload raises it, so older entries are misses), how long it
/// stays good, what it holds, and whether a page shows it (and so its source chip says where it
/// came from).
/// </summary>
/// <param name="Name">Its key in the file: "server-info". Never a server's or object's name.</param>
/// <param name="Shown">A page shows it as its data. Server info isn't: only the app uses it.</param>
public sealed record CacheKind(string Name, int SchemaVersion, CacheAgeClass Age,
                               CacheSensitivity Sensitivity = CacheSensitivity.None, bool Shown = true)
{
    /// <summary>What a page's chip calls it: "Index fragmentation". Its <see cref="Name"/> unless set.</summary>
    public string Title { get; init; } = Name;

    /// <summary>
    /// Past its maximum age, it is still shown at once, as cached and with its age, while the page
    /// reads it again in the background (#260: Table Statistics' table list); it is kept for
    /// <see cref="CacheSettings.KeepFor"/> rather than its maximum age. Only inside a page's read
    /// (a <see cref="CacheScope"/>), whose page reads it again; otherwise it is read live as any kind.
    /// </summary>
    public bool RefreshedInBackground { get; init; }

    /// <summary>
    /// It says what the login couldn't read rather than fail (#261: a check "not checked" without
    /// VIEW SERVER STATE or VIEW ANY DEFINITION), so a GRANT changes it without a permission error to
    /// say so. A permission check (#177) deletes the connection's entries, so the next read sees the GRANT.
    /// </summary>
    public bool ReadAgainAfterPermissionCheck { get; init; }

    /// <summary>The server's edition, version, Azure flag and the login's permissions (<c>ServerCapabilities</c>).</summary>
    public static CacheKind ServerInfo { get; } = new("server-info", 1, CacheAgeClass.ServerInfo, Shown: false) { Title = "Server info" };

    /// <summary>
    /// Index Health's missing and unused indexes (#258): the DMVs reset when the server restarts. Version 2
    /// has the severity by use and the comparison with existing indexes (#285), and no clustered index (#284).
    /// </summary>
    public static CacheKind IndexHealth { get; } = new("index-health", 2, CacheAgeClass.UsageStats) { Title = "Missing and unused indexes" };

    /// <summary>Index Health's duplicate and overlapping indexes (#292): their reads and writes reset when the server restarts.</summary>
    public static CacheKind IndexDuplicates { get; } = new("index-duplicates", 1, CacheAgeClass.UsageStats) { Title = "Duplicate indexes" };

    /// <summary>Index Health's usage patterns (#258): sys.dm_db_index_usage_stats resets when the server restarts.</summary>
    public static CacheKind IndexUsage { get; } = new("index-usage", 1, CacheAgeClass.UsageStats) { Title = "Index usage" };

    /// <summary>
    /// Index Health's fragmentation scan (#258), the slowest query in the app: one entry per pair
    /// of criteria, checked against the database's create date, which a restore changes. Version 2
    /// has the stored row counts, which version 1 kept as 0, and no page density (#316).
    /// </summary>
    public static CacheKind IndexFragmentation { get; } = new("index-fragmentation", 2, CacheAgeClass.FragmentationScan) { Title = "Index fragmentation" };

    /// <summary>Stale Statistics (#258), checked against the server's start time. Version 2 has what decides an automatic update (#286).</summary>
    public static CacheKind StaleStatistics { get; } = new("stale-statistics", 2, CacheAgeClass.UsageStats) { Title = "Stale statistics" };

    /// <summary>
    /// Query Store's Over Time (#259): the database's totals per interval, for the intervals that had
    /// ended. Checked against the database, Query Store's interval length, and whether the newest
    /// one kept is still there (QUERY_STORE CLEAR deletes them all).
    /// </summary>
    public static CacheKind QueryStoreIntervals { get; } = new("query-store-intervals", 1, CacheAgeClass.Immutable) { Title = "Over Time" };

    /// <summary>A Query Store query's executions per interval and plan (#259), for the intervals that had ended; one entry per query.</summary>
    public static CacheKind QueryStoreQueryIntervals { get; } = new("query-store-query-intervals", 1, CacheAgeClass.Immutable) { Title = "Query intervals" };

    /// <summary>A Query Store query text by its query_text_id (#259), checked against its statement_sql_handle.</summary>
    public static CacheKind QueryStoreText { get; } =
        new("query-store-text", 1, CacheAgeClass.Immutable, CacheSensitivity.RawQueryText) { Title = "Query text" };

    /// <summary>A Query Store plan's XML by its plan_id (#259), checked against its query, hash and first compile.</summary>
    public static CacheKind QueryStorePlan { get; } = new("query-store-plan", 1, CacheAgeClass.Immutable, CacheSensitivity.Plan) { Title = "Plan" };

    /// <summary>Table Statistics' list of databases (#260): kept by age alone, and shown past it while it is read again.</summary>
    public static CacheKind TableDatabases { get; } =
        new("table-databases", 1, CacheAgeClass.CatalogSnapshot) { Title = "Database list", RefreshedInBackground = true };

    /// <summary>
    /// Table Statistics' table list and sizes, per database (#260): checked against the database's
    /// create date and its user tables (how many, and the last one created or altered), and shown
    /// past its maximum age while it is read again. A list with a locked table or a failure isn't kept.
    /// Version 2 has the identity columns (#291).
    /// </summary>
    public static CacheKind TableSizes { get; } =
        new("table-sizes", 2, CacheAgeClass.CatalogSnapshot) { Title = "Table sizes", RefreshedInBackground = true };

    /// <summary>
    /// One table's index sizes and usage (#260): checked against the server's start time (usage
    /// resets), the database's create date, and the table and its indexes as the catalog has them.
    /// Its reads and writes move on with the workload, which nothing checks, so it is kept as long
    /// as Index Health's usage.
    /// </summary>
    public static CacheKind TableIndexes { get; } = new("table-indexes", 1, CacheAgeClass.UsageStats) { Title = "Index sizes and usage" };

    /// <summary>
    /// One statistic's histogram and density vector (#260), checked against its <c>last_updated</c>,
    /// rows and steps before each use. The histogram's keys are real values from the table.
    /// </summary>
    public static CacheKind StatisticsHistogram { get; } =
        new("statistics-histogram", 1, CacheAgeClass.Immutable, CacheSensitivity.StatisticsValues) { Title = "Histogram and density" };

    /// <summary>
    /// Config Checks (#261): checked against the server's version and start time and, in one cheap
    /// query, everything the checks read that changes while it runs (the options, each database's
    /// settings, TempDB's files, VIEW SERVER STATE, and the processors and memory when the login may
    /// read them). A list with a part it couldn't read isn't kept. Version 2 has the checks of #289 to #295.
    /// </summary>
    public static CacheKind ConfigChecks { get; } =
        new("config-checks", 2, CacheAgeClass.CatalogSnapshot) { Title = "Config checks", ReadAgainAfterPermissionCheck = true };

    /// <summary>
    /// Security Audit (#261): kept by age alone, since nothing cheap says a login, a role member or a
    /// database's users changed. What the page shows is kept, encrypted as every payload is: logins'
    /// and users' names, and the fix scripts (an orphaned user's holds its SID); never a password or
    /// its hash. A list with a database it couldn't read isn't kept.
    /// </summary>
    public static CacheKind SecurityAudit { get; } =
        new("security-audit", 1, CacheAgeClass.CatalogSnapshot) { Title = "Security audit", ReadAgainAfterPermissionCheck = true };

    /// <summary>
    /// Every kind this version of SqlVitals knows. An entry of any other kind (a newer or older
    /// version's) is deleted at start. The later stories of #256 add theirs.
    /// </summary>
    public static IReadOnlyList<CacheKind> All { get; } =
        [ServerInfo, IndexHealth, IndexDuplicates, IndexUsage, IndexFragmentation, StaleStatistics,
         QueryStoreIntervals, QueryStoreQueryIntervals, QueryStoreText, QueryStorePlan,
         TableDatabases, TableSizes, TableIndexes, StatisticsHistogram,
         ConfigChecks, SecurityAudit];

    /// <summary>The kind called <paramref name="name"/>; null when this version doesn't know it.</summary>
    public static CacheKind? Find(string name) => All.FirstOrDefault(k => k.Name == name);
}

/// <summary>The maximum ages of #257, by kind and freshness.</summary>
public static class CacheAges
{
    /// <summary>How long a result of <paramref name="age"/> stays good; null for one that never expires.</summary>
    public static TimeSpan? MaxAge(CacheAgeClass age, CacheFreshness freshness) => (age, freshness) switch
    {
        (CacheAgeClass.ServerInfo, CacheFreshness.Short)        => TimeSpan.FromDays(1),
        (CacheAgeClass.ServerInfo, CacheFreshness.Long)         => TimeSpan.FromDays(30),
        (CacheAgeClass.ServerInfo, _)                           => TimeSpan.FromDays(7),
        (CacheAgeClass.FragmentationScan, CacheFreshness.Short) => TimeSpan.FromHours(2),
        (CacheAgeClass.FragmentationScan, CacheFreshness.Long)  => TimeSpan.FromHours(48),
        (CacheAgeClass.FragmentationScan, _)                    => TimeSpan.FromHours(12),
        (CacheAgeClass.CatalogSnapshot, CacheFreshness.Short)   => TimeSpan.FromMinutes(15),
        (CacheAgeClass.CatalogSnapshot, CacheFreshness.Long)    => TimeSpan.FromHours(6),
        (CacheAgeClass.CatalogSnapshot, _)                      => TimeSpan.FromHours(1),
        (CacheAgeClass.UsageStats, CacheFreshness.Short)        => TimeSpan.FromMinutes(10),
        (CacheAgeClass.UsageStats, CacheFreshness.Long)         => TimeSpan.FromHours(2),
        (CacheAgeClass.UsageStats, _)                           => TimeSpan.FromMinutes(30),
        _                                                       => null,
    };

    /// <summary>
    /// How long a kind shown past its maximum age while it is read again
    /// (<see cref="CacheKind.RefreshedInBackground"/>, #260) is kept at most: 1, 7 or 30 days, as server info.
    /// </summary>
    public static TimeSpan KeptExpired(CacheFreshness freshness) => MaxAge(CacheAgeClass.ServerInfo, freshness)!.Value;

    /// <summary>"7 d", "12 h", "30 min", for Settings.</summary>
    public static string Describe(TimeSpan? age) => age switch
    {
        null                               => "no limit",
        { TotalDays: >= 1 } d when d.TotalDays % 1 == 0 => $"{d.TotalDays:0} d",
        { TotalHours: >= 1 } h when h.TotalHours % 1 == 0 => $"{h.TotalHours:0} h",
        { } m                              => $"{m.TotalMinutes:0} min",
    };
}

/// <summary>
/// Settings → Cache (#257), as the cache reads them. Saved with the other settings; the query text
/// choice is Monitoring &amp; history's (#175), which the cache follows.
/// </summary>
/// <param name="Enabled">Cache slow results. Off reads and writes nothing, and deletes <c>cache.db</c>.</param>
/// <param name="CacheSensitive">Cache query text, plans and statistics values; off keeps none of them.</param>
/// <param name="SizeLimitMb">The most the cached payloads may take, <see cref="SizeLimitChoicesMb"/>.</param>
/// <param name="QueryText">Store query text in history (#175): the cache keeps query text as it does.</param>
public sealed record CacheSettings(
    bool             Enabled        = true,
    CacheKeep        Keep           = CacheKeep.BetweenSessions,
    CacheFreshness   Freshness      = CacheFreshness.Normal,
    bool             CacheSensitive = true,
    int              SizeLimitMb    = CacheSettings.DefaultSizeLimitMb,
    QueryTextStorage QueryText      = QueryTextStorage.WithoutLiterals)
{
    public const int DefaultSizeLimitMb = 200;
    public const int MinSizeLimitMb     = 50;
    public const int MaxSizeLimitMb     = 2000;

    /// <summary>The size limits Settings offers, 50 to 2000 MB.</summary>
    public static IReadOnlyList<int> SizeLimitChoicesMb { get; } = [50, 100, 200, 500, 1000, 2000];

    /// <summary>A saved size limit within 50–2000 MB; the default for anything missing.</summary>
    public static int NormalizeSizeLimit(int? megabytes) =>
        megabytes is { } mb && mb >= MinSizeLimitMb && mb <= MaxSizeLimitMb ? mb : DefaultSizeLimitMb;

    /// <summary>The size limit in bytes.</summary>
    public long SizeLimitBytes => (long)NormalizeSizeLimit(SizeLimitMb) * 1024 * 1024;

    /// <summary>How long a kind's results stay good with these settings; null for no limit.</summary>
    public TimeSpan? MaxAge(CacheKind kind) => CacheAges.MaxAge(kind.Age, Freshness);

    /// <summary>
    /// How long a kind's entries stay in <c>cache.db</c>: its maximum age, or for a kind shown past
    /// it while it is read again (#260), <see cref="CacheAges.KeptExpired"/>. Null for no limit.
    /// </summary>
    public TimeSpan? KeepFor(CacheKind kind) =>
        kind.RefreshedInBackground && MaxAge(kind) is { } age ? Max(age, CacheAges.KeptExpired(Freshness)) : MaxAge(kind);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>
    /// Whether a kind may be cached with these settings: query text as <see cref="QueryText"/>
    /// says (#175), plans and raw query text only when it is kept in full, nothing sensitive when
    /// <see cref="CacheSensitive"/> is off.
    /// </summary>
    public bool Allows(CacheKind kind) => Enabled && kind.Sensitivity switch
    {
        CacheSensitivity.None             => true,
        CacheSensitivity.QueryText        => CacheSensitive && QueryText != QueryTextStorage.Off,
        CacheSensitivity.Plan or CacheSensitivity.RawQueryText => CacheSensitive && QueryText == QueryTextStorage.Full,
        CacheSensitivity.StatisticsValues => CacheSensitive,
        _                                 => false,
    };

    /// <summary>
    /// The kinds whose cached entries must go when the settings change from <paramref name="before"/>
    /// to these (#257): those no longer allowed, and query text and plans when query text is kept
    /// less fully than before, since what is cached was kept the old way.
    /// </summary>
    public IReadOnlyList<CacheKind> StricterThan(CacheSettings before, IEnumerable<CacheKind>? kinds = null)
    {
        var textStricter = Rank(QueryText) < Rank(before.QueryText);
        return (kinds ?? CacheKind.All)
            .Where(k => k.Sensitivity != CacheSensitivity.None)
            .Where(k => before.Allows(k) && !Allows(k)
                        || textStricter && k.Sensitivity is CacheSensitivity.QueryText or CacheSensitivity.Plan or CacheSensitivity.RawQueryText)
            .ToList();
    }

    // Off keeps the least, Full the most.
    private static int Rank(QueryTextStorage storage) => storage switch
    {
        QueryTextStorage.Off             => 0,
        QueryTextStorage.WithoutLiterals => 1,
        _                                => 2,
    };
}
