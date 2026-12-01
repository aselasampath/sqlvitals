using System.Globalization;
using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Cache;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// A page's source chip (#257), beside its title: whether what the page shows came from the cache
/// or the server, and how old it is. Built once, for every page, by <see cref="PageViewModel"/>:
/// each read tells it what the read used (<see cref="CacheScope"/>), and a live read that fails
/// leaves the cached rows on screen and says so. Hidden for a page that read nothing cacheable.
/// </summary>
public sealed partial class PageSource : ObservableObject
{
    private readonly Func<DateTimeOffset> _now;
    private CacheReadSummary _summary = CacheReadSummary.Empty;
    private PageSourceState _beforeLive;
    private bool _settingAlwaysLive;

    /// <param name="now">The clock its ages are counted on.</param>
    public PageSource(Func<DateTimeOffset> now) => _now = now;

    /// <summary>What it says.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible), nameof(IsWarning), nameof(ShowsCachedData), nameof(Text), nameof(ToolTip),
                              nameof(AutomationName), nameof(CopyNote))]
    private PageSourceState _state;

    /// <summary>"Always show live data on this page", in the chip's menu: ticked, the page never reads the cache.</summary>
    [ObservableProperty]
    private bool _alwaysLive;

    /// <summary>The saved connection's name, for the tooltip.</summary>
    public string? Connection { get; set; }

    /// <summary>Gets live data: the chip's click and its menu's first item. The page's Refresh.</summary>
    public ICommand? GetLiveCommand { get; init; }

    /// <summary>The user ticked or cleared <see cref="AlwaysLive"/> (not when the page sets it from the saved setting).</summary>
    public event Action<bool>? AlwaysLiveChanged;

    partial void OnAlwaysLiveChanged(bool value)
    {
        if (!_settingAlwaysLive)
            AlwaysLiveChanged?.Invoke(value);
    }

    /// <summary>Shows the saved "Always show live data", without telling anyone it changed.</summary>
    internal void ShowAlwaysLive(bool alwaysLive)
    {
        _settingAlwaysLive = true;
        try { AlwaysLive = alwaysLive; }
        finally { _settingAlwaysLive = false; }
    }

    public bool IsVisible => State != PageSourceState.None;

    /// <summary>A live read failed, and what is shown is older than it says elsewhere.</summary>
    public bool IsWarning => State == PageSourceState.LiveReadFailed;

    /// <summary>What is on screen came, at least partly, from the cache.</summary>
    public bool ShowsCachedData => State is PageSourceState.Cached or PageSourceState.Verified or PageSourceState.PartlyCached
                                         or PageSourceState.GettingLive or PageSourceState.LiveReadFailed
                                   && _summary.OldestCachedUtc is not null;

    // ── What a read tells it ──────────────────────────────────────────────

    /// <summary>A read finished: what it used.</summary>
    internal void Show(CacheReadSummary summary)
    {
        _summary = summary;
        State = summary.Kind switch
        {
            CacheSummaryKind.Live         => PageSourceState.Live,
            CacheSummaryKind.Cached       => PageSourceState.Cached,
            CacheSummaryKind.Verified     => PageSourceState.Verified,
            CacheSummaryKind.PartlyCached => PageSourceState.PartlyCached,
            _                             => PageSourceState.None,
        };
        Refresh();
    }

    /// <summary>
    /// A part of the page was read on its own (#258: the fragmentation with its own Refresh): what
    /// it used replaces what the page's last read said of the same kinds, and the rest stays.
    /// </summary>
    internal void ShowPart(CacheReadSummary part)
    {
        if (part.Reads.Count == 0)
            return;
        Show(CacheReadSummary.Merge(_summary, part));
    }

    /// <summary>
    /// A read that failed or was stopped put <paramref name="part"/> on screen before it did (#258):
    /// it replaces what was said of the same kinds. A warning that a live read failed stays while
    /// something shown is still from the cache; otherwise the chip says what is shown now.
    /// </summary>
    internal void Absorb(CacheReadSummary part)
    {
        if (part.Reads.Count == 0)
            return;
        _summary = CacheReadSummary.Merge(_summary, part);
        if (State == PageSourceState.GettingLive || State == PageSourceState.LiveReadFailed && _summary.OldestCachedUtc is not null)
            Refresh();
        else
            Show(_summary);
    }

    /// <summary>A live read started: while it runs, cached rows on screen say so.</summary>
    internal void BeginLive()
    {
        _beforeLive = State;
        if (State is PageSourceState.Cached or PageSourceState.Verified or PageSourceState.PartlyCached or PageSourceState.LiveReadFailed)
            State = PageSourceState.GettingLive;
    }

    /// <summary>The live read failed: the cached rows stay, and the chip warns.</summary>
    internal void LiveFailed()
    {
        if (State == PageSourceState.GettingLive)
            State = PageSourceState.LiveReadFailed;
    }

    /// <summary>The live read was stopped or the page left: back to what it said.</summary>
    internal void LiveStopped()
    {
        if (State == PageSourceState.GettingLive)
            State = _beforeLive;
    }

    /// <summary>The clock moved on: the ages follow.</summary>
    public void Tick() => Refresh();

    private void Refresh()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(AutomationName));
        OnPropertyChanged(nameof(CopyNote));
        OnPropertyChanged(nameof(ShowsCachedData));
    }

    // ── What it says ──────────────────────────────────────────────────────

    /// <summary>"Cached · 2 h ago".</summary>
    public string Text => State switch
    {
        PageSourceState.Live           => $"Live · {Age(_summary.LiveUtc)}",
        PageSourceState.Cached         => $"Cached · {Age(_summary.OldestCachedUtc)}",
        PageSourceState.Verified       => $"Cached · verified {Age(_summary.VerifiedUtc)}",
        PageSourceState.PartlyCached   => "Partly cached",
        PageSourceState.GettingLive    => "Getting live data…",
        PageSourceState.LiveReadFailed => $"Live read failed · showing cached from {Age(_summary.OldestCachedUtc)}",
        _                              => string.Empty,
    };

    /// <summary>What a screen reader says: the state and the age, and what pressing it does.</summary>
    public string AutomationName => State == PageSourceState.None
        ? string.Empty
        : $"Data source: {Text.Replace(" · ", ", ", StringComparison.Ordinal)}. Press to get live data.";

    /// <summary>The exact times, local and UTC, the connection, and what came from the cache.</summary>
    public string ToolTip
    {
        get
        {
            if (State == PageSourceState.None)
                return string.Empty;
            var text = new StringBuilder();
            if (_summary.OldestCachedUtc is { } cached)
                text.AppendLine(CultureInfo.CurrentCulture, $"Cached data, read from the server {When(cached)}.");
            if (_summary.VerifiedUtc is { } verified)
                text.AppendLine(CultureInfo.CurrentCulture, $"Checked against the server {When(verified)}: unchanged.");
            if (_summary.LiveUtc is { } live)
                text.AppendLine(CultureInfo.CurrentCulture, $"{(_summary.OldestCachedUtc is null ? "Read live from the server" : "The rest read live")} {When(live)}.");
            if (!string.IsNullOrWhiteSpace(Connection))
                text.AppendLine(CultureInfo.CurrentCulture, $"Connection: {Connection}");
            foreach (var read in _summary.Reads.Where(r => r.FromCache))
                text.AppendLine(read.Note ?? (read is { Source: CacheSource.Partly, CachedThroughUtc: { } through }
                    ? $"{read.Kind.Title}: intervals that started before {When(through)} from the cache, the rest read live."
                    : $"{read.Kind.Title} from cache"));
            text.Append(State switch
            {
                PageSourceState.GettingLive    => "Getting live data from the server; the cached rows stay until it arrives.",
                PageSourceState.LiveReadFailed => "The live read failed, so the cached rows are still shown. Click to try again.",
                PageSourceState.Live           => "Click to read the server again.",
                _                              => "Click to get live data from the server.",
            });
            return text.ToString();
        }
    }

    /// <summary>
    /// The line Copy All, export and reports add when the page shows cached data (#257); null when
    /// everything is live.
    /// </summary>
    public string? CopyNote => ShowsCachedData && _summary.OldestCachedUtc is { } cached
        ? $"SqlVitals: {(State == PageSourceState.PartlyCached ? "partly cached" : "cached")} data, read from the server {When(cached)}."
        : null;

    // "30/11/2026 10:02 (08:02 UTC)": the user's local time and UTC.
    private static string When(DateTime utc)
    {
        var at = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return $"{at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} ({at.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC)";
    }

    /// <summary>"just now", "5 min ago", "2 h ago", "3 d ago".</summary>
    internal string Age(DateTime? utc)
    {
        if (utc is not { } at)
            return "just now";
        return AgeText(_now().UtcDateTime - DateTime.SpecifyKind(at, DateTimeKind.Utc));
    }

    /// <summary>"just now", "5 min ago", "2 h ago", "3 d ago": how a page says an age, here and beside a part (#258).</summary>
    internal static string AgeText(TimeSpan age) => age.TotalMinutes switch
    {
        < 1             => "just now",
        < 60            => $"{(int)age.TotalMinutes} min ago",
        < 48 * 60       => $"{(int)age.TotalHours} h ago",
        _               => $"{(int)age.TotalDays} d ago",
    };
}
