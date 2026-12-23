using System.IO;
using Microsoft.Extensions.Time.Testing;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Desktop.ViewModels.Pages;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Security;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// Config Checks and Security Audit reading through the cache (#261), on their view models: opened
/// again they show the last results without a query and say how old they are ("Checked 20 min
/// ago"), the age moves on while the page is shown, and Refresh reads the server.
/// </summary>
public sealed class ConfigSecurityCacheViewModelTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Noon));
    private readonly FakeUiDispatcher _ui = new();
    private readonly ResultCache _cache;
    private readonly Source _source = new();

    public ConfigSecurityCacheViewModelTests() =>
        _cache = new ResultCache(new ResultCacheStore(Path.Combine(_dir, "cache.db"), new TestProtector(), _time), () => new CacheSettings(), _time);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* still open */ }
    }

    // The pages as the page factory makes them on a connection read through the cache.
    private ConfigChecksViewModel ConfigChecks()
    {
        var model = new ConfigChecksViewModel(new CachingConfigurationRepository(_source, _cache, Sales), new FakeDialogService(), "SQL01", _time)
            { SourceClock = _time };
        model.Connect("ConfigChecks", new FakeShellStatus(), new RefreshScheduler(_time, _ui));
        return model;
    }

    private SecurityAuditViewModel SecurityAudit()
    {
        var model = new SecurityAuditViewModel(new CachingSecurityAuditRepository(_source, _cache, Sales), new FakeDialogService(), "SQL01", _time)
            { SourceClock = _time };
        model.Connect("SecurityAudit", new FakeShellStatus(), new RefreshScheduler(_time, _ui));
        return model;
    }

    // Opens both pages, then leaves them twenty minutes later: their results are in the cache.
    private async Task OpenedTwentyMinutesAgo()
    {
        var config = ConfigChecks();
        await config.OnNavigatedToAsync();
        config.OnNavigatedFrom();
        var audit = SecurityAudit();
        await audit.OnNavigatedToAsync();
        audit.OnNavigatedFrom();
        _time.Advance(TimeSpan.FromMinutes(20));
    }

    [Fact]
    public async Task ConfigChecks_OpenedAgain_RunsNoCheckQuery_AndSaysHowOldTheChecksAre()
    {
        await OpenedTwentyMinutesAgo();

        var page = ConfigChecks();
        await page.OnNavigatedToAsync();

        Assert.Equal(1, _source.CheckReads);
        Assert.Equal(_source.Checks.Checks.Count, page.Checks.Count);
        Assert.Equal("Checked 20 min ago. Settings as the server was using them then; nothing is changed.", page.ReadNote);
        Assert.Equal(PageSourceState.Verified, page.DataSource.State);
        Assert.Contains("Config checks from cache", page.DataSource.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecurityAudit_OpenedAgain_RunsNoQuery_AndSaysHowOldTheAuditIs()
    {
        await OpenedTwentyMinutesAgo();

        var page = SecurityAudit();
        await page.OnNavigatedToAsync();

        Assert.Equal(1, _source.AuditReads);
        Assert.Equal(_source.Audit.Findings.Count, page.Findings.Count);
        Assert.Equal("Audited 20 min ago. Read from the catalog views; nothing is changed.", page.ReadNote);
        Assert.Equal(PageSourceState.Cached, page.DataSource.State);
        Assert.Equal("Cached · 20 min ago", page.DataSource.Text);
    }

    [Fact]
    public async Task TheAge_MovesOnWhileThePageIsShown_AndNotWithTheFilter()
    {
        await OpenedTwentyMinutesAgo();
        var config = ConfigChecks();
        await config.OnNavigatedToAsync();
        var audit = SecurityAudit();
        await audit.OnNavigatedToAsync();

        _time.Advance(TimeSpan.FromMinutes(45));
        _ui.RunPosted();

        Assert.StartsWith("Checked 1 h ago.", config.ReadNote, StringComparison.Ordinal);
        Assert.StartsWith("Audited 1 h ago.", audit.ReadNote, StringComparison.Ordinal);

        // Filtering what was read doesn't make it newer.
        audit.FilterIndex = SecurityAuditViewModel.RisksFilter;
        config.FilterIndex = ConfigChecksViewModel.WarningsFilter;
        Assert.StartsWith("Audited 1 h ago.", audit.ReadNote, StringComparison.Ordinal);
        Assert.StartsWith("Checked 1 h ago.", config.ReadNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_ReadsTheServer_AndSaysWhen()
    {
        await OpenedTwentyMinutesAgo();
        var config = ConfigChecks();
        await config.OnNavigatedToAsync();
        var audit = SecurityAudit();
        await audit.OnNavigatedToAsync();

        await config.RefreshAsync();
        await audit.RefreshAsync();

        Assert.Equal((2, 2), (_source.CheckReads, _source.AuditReads));
        Assert.Equal($"Checked at {_time.GetLocalNow():HH:mm:ss}. Settings are read as the server is using them now; nothing is changed.", config.ReadNote);
        Assert.StartsWith($"Audited at {_time.GetLocalNow():HH:mm:ss}.", audit.ReadNote, StringComparison.Ordinal);
        Assert.Equal(PageSourceState.Live, config.DataSource.State);
        Assert.Equal(PageSourceState.Live, audit.DataSource.State);

        // The ticks that moved the cached age on leave a live read's time as it is.
        _time.Advance(TimeSpan.FromMinutes(5));
        _ui.RunPosted();
        Assert.StartsWith("Checked at ", config.ReadNote, StringComparison.Ordinal);
    }

    /// <summary>The configuration and the audit as the server has them, and how often each was read.</summary>
    private sealed class Source : IConfigurationCacheSource, ISecurityAuditRepository
    {
        public ConfigCheckList Checks { get; } = new(ConfigCheckList.Sort(
            [
                new ConfigCheck(ConfigCheckKind.MaxDop, ConfigCheck.ServerScope, ConfigCheckStatus.Warn, "0", "8", "Why.",
                                "EXEC sp_configure 'max degree of parallelism', 8;\nRECONFIGURE;"),
                new ConfigCheck(ConfigCheckKind.AutoShrink, "All 12 databases", ConfigCheckStatus.Pass, "OFF", "OFF", "Why."),
            ]), null);

        public SecurityFindingList Audit { get; } = new(SecurityFindingList.Sort(
            [
                new SecurityFinding(SecurityCheckKind.SaLogin, SecurityFinding.ServerScope, "sa", SecurityFindingStatus.Risk, "Enabled", "Why.",
                                    "ALTER LOGIN [sa] DISABLE;"),
                new SecurityFinding(SecurityCheckKind.Trustworthy, "All 12 databases", "", SecurityFindingStatus.Pass, "OFF", "Why."),
            ]), null);

        public int CheckReads { get; private set; }
        public int AuditReads { get; private set; }

        public Task<ConfigCheckList> GetConfigurationChecksAsync(SqlVitals.Engine.ConfigChecks.ConfigCheckLimits? limits, CancellationToken cancellationToken = default)
        {
            CheckReads++;
            return Task.FromResult(Checks);
        }

        public Task<string> GetConfigurationValidatorAsync(SqlVitals.Engine.ConfigChecks.ConfigCheckLimits? limits, CancellationToken cancellationToken = default) =>
            Task.FromResult("Microsoft SQL Server 2022|2026-11-01T08:00:00|Sales|1|-1234|12|98765|8|4321");

        public Task<SecurityFindingList> GetSecurityAuditAsync(CancellationToken cancellationToken = default)
        {
            AuditReads++;
            return Task.FromResult(Audit);
        }
    }
}
