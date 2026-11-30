namespace SqlVitals.Desktop.ViewModels;

/// <summary>What a page's source chip says (#257): where the data on screen came from.</summary>
public enum PageSourceState
{
    /// <summary>No chip: the page read nothing that can be cached, or the cache is off.</summary>
    None,

    /// <summary>"Live · just now": read from the server on this load.</summary>
    Live,

    /// <summary>"Cached · 2 h ago": everything shown came from the cache.</summary>
    Cached,

    /// <summary>"Cached · verified 1 min ago": from the cache, after a live check of its validator.</summary>
    Verified,

    /// <summary>"Partly cached": merged from the cache and the server.</summary>
    PartlyCached,

    /// <summary>"Getting live data…": a live read runs, and the cached rows are still shown.</summary>
    GettingLive,

    /// <summary>"Live read failed · showing cached from 2 h ago": the cached rows stayed.</summary>
    LiveReadFailed,
}
