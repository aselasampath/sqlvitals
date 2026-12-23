using SqlVitals.Engine.Cache;
using SqlVitals.Engine.ConfigChecks;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Security;
using SqlVitals.Engine.Tests.History;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>
/// Config Checks and Security Audit through the cache (#261): the checks are checked against the
/// server's version and start time and what they read that changes while it runs; the audit is
/// kept by age alone. Neither keeps a result with a part that failed for a passing reason.
/// </summary>
public sealed class CachingConfigSecurityRepositoryTests : IDisposable
{
    private static readonly Guid Sales = Guid.Parse("6f0c1a52-1d7e-4f0a-9a43-2b5b8f8c1a01");
    private static readonly Guid Hr    = Guid.Parse("0b6a3c1e-7d0f-4b52-8e33-9c1f2a7d4e02");
    private static readonly DateTimeOffset Noon = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Started = new(2026, 11, 1, 8, 0, 0);

    private readonly CacheTestFiles _files = new();
    private readonly ManualTime _time = new(Noon);
    private CacheSettings _settings = new();
    private readonly ResultCache _cache;
    private readonly FakeConfiguration _config = new();
    private readonly FakeAudit _audit = new();

    public CachingConfigSecurityRepositoryTests() =>
        _cache = new ResultCache(_files.Store(time: _time), () => _settings, _time);

    public void Dispose() => _files.Dispose();

    // A new session: a new connection's repositories, over the same cache.db.
    private CachingConfigurationRepository Config(Guid? connection = null) => new(_config, _cache, connection ?? Sales);

    private CachingSecurityAuditRepository Audit(Guid? connection = null) => new(_audit, _cache, connection ?? Sales);

    // ── The acceptance criteria ───────────────────────────────────────────

    [Fact]
    public async Task WithAValidEntry_OpeningConfigChecks_RunsNoCheckQuery_AndSaysItWasVerified()
    {
        await Config().GetConfigurationChecksAsync();
        _time.Advance(TimeSpan.FromMinutes(20));

        using var scope = CacheScope.Begin(live: false);
        var checks = await Config().GetConfigurationChecksAsync();

        Assert.Equal(1, _config.CheckReads);
        // One cheap query checks it.
        Assert.Equal(2, _config.ValidatorReads);
        Assert.Equal(_config.Checks.Checks, checks.Checks);
        Assert.Equal(_config.Checks.Problem, checks.Problem);
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheKind.ConfigChecks, CacheSource.Verified, Noon.UtcDateTime), (read.Kind, read.Source, read.AsOfUtc));
    }

    [Fact]
    public async Task WithAValidEntry_OpeningSecurityAudit_RunsNoQuery_AndSaysHowOldItIs()
    {
        await Audit().GetSecurityAuditAsync();
        _time.Advance(TimeSpan.FromMinutes(20));

        using var scope = CacheScope.Begin(live: false);
        var audit = await Audit().GetSecurityAuditAsync();

        Assert.Equal(1, _audit.Reads);
        Assert.Equal(_audit.Findings.Findings, audit.Findings);
        Assert.Equal((_audit.Findings.Problem, true), (audit.Problem, audit.Available));
        // Nothing checked it, so it is never "verified": the chip says how old it is.
        var read = Assert.Single(scope.Summary.Reads);
        Assert.Equal((CacheKind.SecurityAudit, CacheSource.Cache, Noon.UtcDateTime), (read.Kind, read.Source, read.AsOfUtc));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ARestartOrANewVersion_ReadsTheConfigChecksAgain(bool restarted, bool upgraded)
    {
        await Config().GetConfigurationChecksAsync();
        if (restarted)
            _config.Row["StartedAt"] = Started.AddDays(30);
        if (upgraded)
            _config.Row["Version"] = "Microsoft SQL Server 2022 (RTM-CU16)";

        using var scope = CacheScope.Begin(live: false);
        await Config().GetConfigurationChecksAsync();

        Assert.Equal(2, _config.CheckReads);
        Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
    }

    [Theory]
    [InlineData("DatabaseName")]     // another default database: another one is "current"
    [InlineData("ServerState")]      // VIEW SERVER STATE granted: the processors and memory can be read
    [InlineData("PerformanceState")] // VIEW SERVER PERFORMANCE STATE granted, on SQL Server 2022 and later
    [InlineData("Options")]          // sp_configure MAXDOP, cost threshold or max server memory
    [InlineData("Databases")]        // a database added or dropped
    [InlineData("DatabaseOptions")]  // auto-shrink, page verify or compatibility level changed
    [InlineData("TempDbFiles")]      // a TempDB data file added
    [InlineData("TempDbFileSizes")]  // a TempDB file grown
    [InlineData("ForeignKeys")]      // a foreign key disabled, or checked again (#293)
    [InlineData("CheckConstraints")]
    [InlineData("SeesAllTables")]    // VIEW DEFINITION granted in the database
    [InlineData("SeesSuspectPages")] // SELECT on msdb.dbo.suspect_pages granted (#289)
    [InlineData("LastChecks")]       // a DBCC CHECKDB finished, or a day passed
    [InlineData("FileGrowth")]       // a file's growth set to a fixed size (#294)
    public async Task AChangeTheChecksWouldSee_WhileTheServerRuns_ReadsThemAgain(string column)
    {
        await Config().GetConfigurationChecksAsync();
        _config.Row[column] = _config.Row[column] switch
        {
            int n    => n + 1,
            string s => s + "x",
            var v    => throw new InvalidOperationException($"{column} is {v}"),
        };

        await Config().GetConfigurationChecksAsync();

        Assert.Equal(2, _config.CheckReads);
    }

    [Theory]
    [InlineData("LogicalProcessors")]     // process affinity changed while the server runs
    [InlineData("NumaNodes")]
    [InlineData("ProcessorsPerNumaNode")]
    [InlineData("PhysicalMemoryMb")]      // memory hot-added
    public async Task WhenTheLoginMayReadThem_AProcessorOrMemoryChange_ReadsTheChecksAgain(string column)
    {
        await Config().GetConfigurationChecksAsync();
        _config.Hardware[column] = (int)_config.Hardware[column]! + 1;

        await Config().GetConfigurationChecksAsync();

        Assert.Equal(2, _config.CheckReads);
    }

    [Fact]
    public async Task WhenTheLoginMayNotReadThem_TheProcessorsAndMemoryArentRead()
    {
        // The checks can't see them either: they say "not checked" until a GRANT, which the validator sees.
        _config.Row["ServerState"] = 0;
        await Config().GetConfigurationChecksAsync();
        _config.Hardware["LogicalProcessors"] = 64;

        await Config().GetConfigurationChecksAsync();

        Assert.Equal((1, 0), (_config.CheckReads, _config.HardwareReads));
    }

    [Fact]
    public async Task AnotherConnection_HasItsOwnEntries()
    {
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();

        await Config(Hr).GetConfigurationChecksAsync();
        await Audit(Hr).GetSecurityAuditAsync();

        Assert.Equal((2, 2), (_config.CheckReads, _audit.Reads));
    }

    // ── Age ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(CacheFreshness.Short, 15)]
    [InlineData(CacheFreshness.Normal, 60)]
    [InlineData(CacheFreshness.Long, 360)]
    public async Task PastTheCatalogSnapshotAge_BothAreReadAgain_EvenWithTheSameValidator(CacheFreshness freshness, int minutes)
    {
        _settings = new CacheSettings(Freshness: freshness);
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();

        _time.Advance(TimeSpan.FromMinutes(minutes));
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();
        Assert.Equal((1, 1), (_config.CheckReads, _audit.Reads));

        _time.Advance(TimeSpan.FromSeconds(1));
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();
        Assert.Equal((2, 2), (_config.CheckReads, _audit.Reads));
    }

    // ── What isn't kept ───────────────────────────────────────────────────

    [Fact]
    public async Task ChecksWithAPartThatFailed_AreShown_ButNotKept()
    {
        _config.Checks = _config.Checks with { PartlyFailed = true };
        var shown = await Config().GetConfigurationChecksAsync();
        Assert.True(shown.PartlyFailed);

        _config.Checks = _config.Checks with { PartlyFailed = false };
        await Config().GetConfigurationChecksAsync();
        await Config().GetConfigurationChecksAsync();

        Assert.Equal(2, _config.CheckReads);
    }

    [Fact]
    public async Task AnAuditWithADatabaseThatFailed_IsShown_ButNotKept()
    {
        _audit.Findings = _audit.Findings with { PartlyFailed = true };
        Assert.True((await Audit().GetSecurityAuditAsync()).PartlyFailed);

        _audit.Findings = _audit.Findings with { PartlyFailed = false };
        await Audit().GetSecurityAuditAsync();
        await Audit().GetSecurityAuditAsync();

        Assert.Equal(2, _audit.Reads);
    }

    [Fact]
    public async Task AValidatorThatCantBeRead_ReadsTheChecksLive_AndKeepsNothingNew()
    {
        _config.ValidatorFails = Failure(1222, "Lock request time out period exceeded.");
        using (var scope = CacheScope.Begin(live: false))
        {
            Assert.Equal(_config.Checks.Checks, (await Config().GetConfigurationChecksAsync()).Checks);
            Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
        }
        Assert.Equal(0, _cache.Store.Count);

        // With an entry: not used while its validator can't be read, and left as it was.
        _config.ValidatorFails = null;
        await Config().GetConfigurationChecksAsync();
        _config.ValidatorFails = Failure(1222, "Lock request time out period exceeded.");
        using (var scope = CacheScope.Begin(live: false))
        {
            await Config().GetConfigurationChecksAsync();
            Assert.Equal(CacheSource.Live, Assert.Single(scope.Summary.Reads).Source);
        }
        Assert.Equal(3, _config.CheckReads);

        _config.ValidatorFails = null;
        await Config().GetConfigurationChecksAsync();
        Assert.Equal(3, _config.CheckReads);
    }

    [Fact]
    public async Task AnAuditTheServerCouldntGive_ForAzure_IsKeptAsItWas()
    {
        _audit.Findings = SecurityFindingList.Unavailable("Azure SQL Database has no sysadmin role.");
        await Audit().GetSecurityAuditAsync();

        var cached = await Audit().GetSecurityAuditAsync();

        Assert.Equal(1, _audit.Reads);
        Assert.False(cached.Available);
        Assert.Empty(cached.Findings);
        Assert.Equal("Azure SQL Database has no sysadmin role.", cached.Problem);
    }

    [Fact]
    public async Task AResultReadBeforeAForget_IsShown_ButNotKeptAfterIt()
    {
        // A permission check (ForgetKinds) while the audit is still reading: what it read was read
        // before a GRANT the check may follow, so it isn't kept for the next open.
        var hold = new TaskCompletionSource();
        _audit.Hold = hold.Task;
        var reading = Audit().GetSecurityAuditAsync();
        await _audit.Reading.Task;

        _cache.ForgetKinds(Sales, [CacheKind.SecurityAudit]);
        hold.SetResult();
        Assert.Equal(_audit.Findings.Findings, (await reading).Findings);
        Assert.Equal(0, _cache.Store.Count);

        // A read that begins after it is kept, as before; another connection's never was forgotten.
        _audit.Hold = null;
        await Audit().GetSecurityAuditAsync();
        await Audit().GetSecurityAuditAsync();
        Assert.Equal(2, _audit.Reads);
        hold = new TaskCompletionSource();
        _audit.Hold = hold.Task;
        _audit.Reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reading = Audit(Hr).GetSecurityAuditAsync();
        await _audit.Reading.Task;
        _cache.ForgetKinds(Sales, [CacheKind.SecurityAudit]);
        hold.SetResult();
        await reading;
        Assert.NotNull(_cache.Store.Get<SecurityFindingList>(new CacheKey(Hr, CacheKind.SecurityAudit)));
    }

    // ── Refresh and Settings ──────────────────────────────────────────────

    [Fact]
    public async Task Refresh_ReadsBothFromTheServer_AndKeepsWhatItRead()
    {
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();
        var newRisk = new SecurityFinding(SecurityCheckKind.Trustworthy, "Sales", "Sales", SecurityFindingStatus.Risk, "TRUSTWORTHY ON", "Why.",
                                          "ALTER DATABASE [Sales] SET TRUSTWORTHY OFF;");
        _audit.Findings = _audit.Findings with { Findings = [newRisk, .. _audit.Findings.Findings] };

        using (var live = CacheScope.Begin(live: true))
        {
            await Config().GetConfigurationChecksAsync();
            Assert.Contains(newRisk, (await Audit().GetSecurityAuditAsync()).Findings);
            Assert.All(live.Summary.Reads, r => Assert.Equal(CacheSource.Live, r.Source));
        }

        Assert.Contains(newRisk, (await Audit().GetSecurityAuditAsync()).Findings);
        Assert.Equal((2, 2), (_config.CheckReads, _audit.Reads));
    }

    [Fact]
    public async Task WithTheCacheOff_BothReadTheServerAsBefore_WithoutTheValidator()
    {
        _settings = new CacheSettings(Enabled: false);

        await Config().GetConfigurationChecksAsync();
        await Config().GetConfigurationChecksAsync();
        await Audit().GetSecurityAuditAsync();
        await Audit().GetSecurityAuditAsync();

        Assert.Equal((2, 0, 2), (_config.CheckReads, _config.ValidatorReads, _audit.Reads));
    }

    [Fact]
    public void BothKinds_AreKnown_ShownAndKeptForTheCatalogSnapshotAge()
    {
        Assert.Contains(CacheKind.ConfigChecks, CacheKind.All);
        Assert.Contains(CacheKind.SecurityAudit, CacheKind.All);
        Assert.All([CacheKind.ConfigChecks, CacheKind.SecurityAudit], k =>
        {
            Assert.Equal(CacheAgeClass.CatalogSnapshot, k.Age);
            Assert.Equal(CacheSensitivity.None, k.Sensitivity);
            Assert.True(k.Shown);
            Assert.False(k.RefreshedInBackground);
        });
        Assert.Equal(CacheKind.All.Count, CacheKind.All.Select(k => k.Name).Distinct().Count());
    }

    // ── The validator ─────────────────────────────────────────────────────

    [Fact]
    public void TheValidator_JoinsTheColumnsInOrder_AsTheInvariantCultureWritesThem()
    {
        var row = FakeConfiguration.NewRow();
        row["TempDbFiles"] = null;
        row.Remove("TempDbFileSizes");

        Assert.Equal("Microsoft SQL Server 2022 (RTM-CU15)|2026-11-01T08:00:00.0000000|Sales|1|0|-1234|12|98765|-|?|-55|66|1|1|777|-888",
                     ConfigurationRepository.Validator(row));
        Assert.Equal("Microsoft SQL Server 2022 (RTM-CU15)|2026-11-01T08:00:00.0000000|Sales|1|0|-1234|12|98765|-|?|-55|66|1|1|777|-888||16|2|8|65536",
                     ConfigurationRepository.Validator(row, FakeConfiguration.NewHardware()));
        // The dictionary's order doesn't matter.
        Assert.Equal(ConfigurationRepository.Validator(row), ConfigurationRepository.Validator(row.Reverse().ToDictionary()));
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(0, 1, true)]       // VIEW SERVER PERFORMANCE STATE alone, from SQL Server 2022
    [InlineData(0, 0, false)]
    [InlineData(null, null, false)] // Azure SQL Database: no server permissions, no processors to read
    public void TheProcessorsAndMemory_AreReadWhenTheLoginMay(int? serverState, int? performanceState, bool reads)
    {
        var row = FakeConfiguration.NewRow();
        row["ServerState"] = serverState;
        row["PerformanceState"] = performanceState;

        Assert.Equal(reads, ConfigurationRepository.ReadsHardware(row));
    }

    [Fact]
    public void TheLogsState_ChangesWithAnyLogsFragmentsOrState_AndNotWithTheOrderTheyCameIn()
    {
        static Dictionary<string, object?> Log(string name, long? fragments, int? error = null, string? state = null) =>
            new() { ["Name"] = name, ["Fragments"] = fragments, ["ErrorNumber"] = error, ["NotOnline"] = state, ["SizeMb"] = 80.0 };

        var before = ConfigurationRepository.LogState([Log("Sales", 1200), Log("HR", 12)]);

        Assert.Equal(before, ConfigurationRepository.LogState([Log("HR", 12), Log("Sales", 1200)]));
        // The fix shrinks a log and grows it back: the same size, with fewer fragments.
        Assert.NotEqual(before, ConfigurationRepository.LogState([Log("Sales", 16), Log("HR", 12)]));
        Assert.NotEqual(before, ConfigurationRepository.LogState([Log("Sales", 1200), Log("HR", null, state: "OFFLINE")]));
        Assert.NotEqual(before, ConfigurationRepository.LogState([Log("Sales", 1200), Log("HR", null, error: 976)]));
    }

    private static WaitStatsException Failure(int number, string message) =>
        new("ConfigurationRepository", "GetConfigurationValidatorAsync", new InvalidOperationException(message), SqlFailure.Classify(number, message));

    /// <summary>The configuration: the checks, the cache-state row, and how often each was read.</summary>
    private sealed class FakeConfiguration : IConfigurationCacheSource
    {
        public ConfigCheckList Checks { get; set; } = new(
            [
                new ConfigCheck(ConfigCheckKind.MaxDop, ConfigCheck.ServerScope, ConfigCheckStatus.Warn, "0", "8", "Why.",
                                "EXEC sp_configure 'max degree of parallelism', 8;\nRECONFIGURE;"),
                new ConfigCheck(ConfigCheckKind.MaxServerMemory, ConfigCheck.ServerScope, ConfigCheckStatus.NotChecked, "", "", "Needs VIEW SERVER STATE."),
                new ConfigCheck(ConfigCheckKind.AutoShrink, "All 12 databases", ConfigCheckStatus.Pass, "OFF", "OFF", "Why."),
            ],
            "This login can't see the processors or memory.");

        public Dictionary<string, object?> Row { get; } = NewRow();
        public Dictionary<string, object?> Hardware { get; } = NewHardware();
        public int CheckReads { get; private set; }
        public int ValidatorReads { get; private set; }
        public int HardwareReads { get; private set; }
        public Exception? ValidatorFails { get; set; }

        public static Dictionary<string, object?> NewHardware() => new()
        {
            ["LogicalProcessors"]     = 16,
            ["NumaNodes"]             = 2,
            ["ProcessorsPerNumaNode"] = 8,
            ["PhysicalMemoryMb"]      = 65536,
        };

        public static Dictionary<string, object?> NewRow() => new()
        {
            ["Version"]         = "Microsoft SQL Server 2022 (RTM-CU15)",
            ["StartedAt"]       = Started,
            ["DatabaseName"]    = "Sales",
            ["ServerState"]     = 1,
            ["PerformanceState"] = 0,
            ["Options"]         = -1234,
            ["Databases"]       = 12,
            ["DatabaseOptions"] = 98765,
            ["TempDbFiles"]     = 8,
            ["TempDbFileSizes"] = 4321,
            ["ForeignKeys"]      = -55,
            ["CheckConstraints"] = 66,
            ["SeesAllTables"]    = 1,
            ["SeesSuspectPages"] = 1,
            ["LastChecks"]       = 777,
            ["FileGrowth"]       = -888,
        };

        public Task<ConfigCheckList> GetConfigurationChecksAsync(SqlVitals.Engine.ConfigChecks.ConfigCheckLimits? limits, CancellationToken cancellationToken = default)
        {
            CheckReads++;
            return Task.FromResult(Checks);
        }

        public Task<string> GetConfigurationValidatorAsync(SqlVitals.Engine.ConfigChecks.ConfigCheckLimits? limits, CancellationToken cancellationToken = default)
        {
            ValidatorReads++;
            if (ValidatorFails is { } failure)
                return Task.FromException<string>(failure);
            if (!ConfigurationRepository.ReadsHardware(Row))
                return Task.FromResult(ConfigurationRepository.Validator(Row));
            HardwareReads++;
            return Task.FromResult(ConfigurationRepository.Validator(Row, Hardware));
        }
    }

    /// <summary>The security audit, and how often it was read.</summary>
    private sealed class FakeAudit : ISecurityAuditRepository
    {
        public SecurityFindingList Findings { get; set; } = new(
            [
                new SecurityFinding(SecurityCheckKind.SaLogin, SecurityFinding.ServerScope, "sa", SecurityFindingStatus.Risk, "Enabled", "Why.",
                                    "ALTER LOGIN [sa] DISABLE;"),
                new SecurityFinding(SecurityCheckKind.SysadminMember, SecurityFinding.ServerScope, @"CONTOSO\dba", SecurityFindingStatus.Review,
                                    "Windows group", "Why."),
                new SecurityFinding(SecurityCheckKind.OrphanedUser, "Sales", "", SecurityFindingStatus.NotChecked, "", "It is RESTORING."),
            ],
            null);

        public int Reads { get; private set; }

        /// <summary>Holds the read until it completes: a read still running.</summary>
        public Task? Hold { get; set; }

        /// <summary>Completed when a read reaches the server.</summary>
        public TaskCompletionSource Reading { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SecurityFindingList> GetSecurityAuditAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            Reading.TrySetResult();
            if (Hold is { } hold)
                await hold;
            return Findings;
        }
    }
}
