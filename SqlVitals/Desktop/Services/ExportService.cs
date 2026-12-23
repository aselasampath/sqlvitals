using System.Globalization;
using System.IO;
using System.Text;
using SqlVitals.Engine.Cache;
using SqlVitals.Engine.Errors;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.QueryStore;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Desktop.Services;

/// <summary>
/// Fetches selected counter groups and writes a structured text report
/// suitable for pasting into an AI chat session.
/// </summary>
public class ExportService(IWaitStatsRepository repo)
{
    // ── Public counter group names (match checkboxes in ExportPage) ───
    public const string GroupTopWaits         = "Top Wait Types";
    public const string GroupActiveWaits      = "Active Waits (live)";
    public const string GroupSignalVsRes      = "Signal vs Resource Wait";
    public const string GroupTempdb           = "TempDB Pressure";
    public const string GroupMemoryGrants     = "Memory Grants";
    public const string GroupQueryStore       = "Query Store Health";
    public const string GroupIndexHealth      = "Missing / Unused Indexes";
    public const string GroupResourceQueries  = "Resource-Intensive Queries";
    public const string GroupIndexUsage       = "Index Usage Patterns";
    public const string GroupIndexFrag        = "Index Fragmentation";
    public const string GroupImplicitConv     = "Implicit Conversions";
    public const string GroupStaleStats       = "Stale Statistics";
    public const string GroupDbStorage        = "Database Storage & Configuration";
    public const string GroupSpTrace          = "Stored Procedure Activity";

    public static readonly string[] AllGroups =
    [
        GroupTopWaits, GroupActiveWaits,
        GroupSignalVsRes, GroupTempdb, GroupMemoryGrants,
        GroupQueryStore, GroupIndexHealth, GroupResourceQueries, GroupIndexUsage,
        GroupIndexFrag, GroupImplicitConv, GroupStaleStats, GroupDbStorage, GroupSpTrace,
    ];

    // ── Entry point ────────────────────────────────────────────────────
    public async Task ExportAsync(IEnumerable<string> selectedGroups, string filePath,
        IProgress<string>? progress = null)
    {
        var groups = selectedGroups.ToHashSet();
        var sb = new StringBuilder();
        // The caching repositories say here what came from the cache (#257), so the report can.
        using var scope = CacheScope.Begin(live: false);

        WriteHeader(sb);

        // Fire all selected queries concurrently
        var tasks = new List<(string Group, Task<string> Work)>();

        if (groups.Contains(GroupTopWaits))         tasks.Add((GroupTopWaits,         FetchTopWaits()));
        if (groups.Contains(GroupActiveWaits))      tasks.Add((GroupActiveWaits,      FetchActiveWaits()));
        if (groups.Contains(GroupSignalVsRes))      tasks.Add((GroupSignalVsRes,      FetchSignalVsResource()));
        if (groups.Contains(GroupTempdb))           tasks.Add((GroupTempdb,           FetchTempDb()));
        if (groups.Contains(GroupMemoryGrants))     tasks.Add((GroupMemoryGrants,     FetchMemoryGrants()));
        if (groups.Contains(GroupQueryStore))       tasks.Add((GroupQueryStore,       FetchQueryStore()));
        if (groups.Contains(GroupIndexHealth))      tasks.Add((GroupIndexHealth,      FetchIndexHealth()));
        if (groups.Contains(GroupResourceQueries))  tasks.Add((GroupResourceQueries,  FetchResourceQueries()));
        if (groups.Contains(GroupIndexUsage))       tasks.Add((GroupIndexUsage,       FetchIndexUsage()));
        if (groups.Contains(GroupIndexFrag))        tasks.Add((GroupIndexFrag,        FetchIndexFrag()));
        if (groups.Contains(GroupImplicitConv))     tasks.Add((GroupImplicitConv,     FetchImplicitConv()));
        if (groups.Contains(GroupStaleStats))       tasks.Add((GroupStaleStats,       FetchStaleStats()));
        if (groups.Contains(GroupDbStorage))        tasks.Add((GroupDbStorage,        FetchDatabaseStorage()));
        if (groups.Contains(GroupSpTrace))          tasks.Add((GroupSpTrace,          FetchSpActivity()));

        await Task.WhenAll(tasks.Select(t => t.Work));

        if (CacheNote(scope.Summary) is { } note)
            sb.AppendLine(note);

        foreach (var (group, task) in tasks)
        {
            progress?.Report($"Writing: {group}");
            sb.AppendLine(await task);
        }

        WriteFooter(sb);
        // Pasted into an AI chat: no password, token or webhook URL a query's text or a message carries (#175).
        await File.WriteAllTextAsync(filePath, Secrets.Redact(sb.ToString()), Encoding.UTF8);
    }

    // ── Header / Footer ────────────────────────────────────────────────
    private static void WriteHeader(StringBuilder sb)
    {
        sb.AppendLine("=============================================================");
        sb.AppendLine("  SQL SERVER PERFORMANCE DIAGNOSTIC REPORT");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("  Tool: SQL Database Monitor");
        sb.AppendLine("=============================================================");
        sb.AppendLine();
        sb.AppendLine("HOW TO USE THIS FILE WITH AI:");
        sb.AppendLine("  Paste the contents into ChatGPT, Copilot, or Claude and ask:");
        sb.AppendLine("  'Analyse this SQL Server diagnostic report and identify the");
        sb.AppendLine("   top performance issues with recommended actions.'");
        sb.AppendLine();
    }

    /// <summary>
    /// What came from SqlVitals' cache rather than the server (#257), with when it was read: a
    /// report must never pass off cached figures as current. Null when everything was read live.
    /// </summary>
    internal static string? CacheNote(CacheReadSummary summary)
    {
        var cached = summary.Reads.Where(r => r.FromCache).ToList();
        if (cached.Count == 0)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine("DATA SOURCE: some of these results came from SqlVitals' local cache, not from the server just now:");
        foreach (var read in cached)
            sb.AppendLine(CultureInfo.InvariantCulture,
                          $"  {read.Kind.Title}: read from the server {read.AsOfUtc:yyyy-MM-dd HH:mm} UTC{(read.Note is { } n ? $" ({n})" : "")}");
        return sb.ToString();
    }

    private static void WriteFooter(StringBuilder sb)
    {
        sb.AppendLine("=============================================================");
        sb.AppendLine("  END OF REPORT");
        sb.AppendLine("=============================================================");
    }

    // ── Section helpers ────────────────────────────────────────────────
    private static string Section(string title) =>
        $"\n{'─',61}\n  {title.ToUpperInvariant()}\n{'─',61}\n";

    private static string Kv(string key, object? value, string? note = null)
    {
        var line = $"  {key,-40} {value}";
        return note is not null ? $"{line}   ({note})" : line;
    }

    private static string Table<T>(IList<T> rows, params (string Header, Func<T, object?> Value)[] cols)
    {
        if (rows.Count == 0) return "  (no data)\n";

        var widths = cols.Select((c, i) =>
            Math.Max(c.Header.Length,
                rows.Take(200).Max(r => (c.Value(r)?.ToString() ?? "").Length))).ToArray();

        var sb = new StringBuilder();

        // Header
        for (int i = 0; i < cols.Length; i++)
            sb.Append("  " + cols[i].Header.PadRight(widths[i]) + "  ");
        sb.AppendLine();
        for (int i = 0; i < cols.Length; i++)
            sb.Append("  " + new string('-', widths[i]) + "  ");
        sb.AppendLine();

        // Rows (cap at 50 to keep file AI-friendly)
        foreach (var row in rows.Take(50))
        {
            for (int i = 0; i < cols.Length; i++)
                sb.Append("  " + (cols[i].Value(row)?.ToString() ?? "").PadRight(widths[i]) + "  ");
            sb.AppendLine();
        }
        if (rows.Count > 50) sb.AppendLine(CultureInfo.InvariantCulture, $"  ... ({rows.Count - 50} more rows truncated)");
        return sb.ToString();
    }

    // ── Fetch methods ──────────────────────────────────────────────────
    private async Task<string> FetchTopWaits()
    {
        var sb = new StringBuilder(Section(GroupTopWaits));
        try
        {
            var rows = (await repo.GetTopWaitTypesAsync()).ToList();
            sb.Append(Table(rows,
                ("Rank",        r => r.WaitRank),
                ("Wait Type",   r => r.WaitType),
                ("Category",    r => r.WaitCategory),
                ("Wait Sec",    r => r.WaitTimeSec.ToString("N1", CultureInfo.InvariantCulture)),
                ("Avg ms/Task", r => r.AvgWaitMsPerTask.ToString("N2", CultureInfo.InvariantCulture)),
                ("Signal %",    r => r.SignalWaitPct.ToString("N1", CultureInfo.InvariantCulture)),
                ("% of Total",  r => r.PctOfTotal.ToString("N1", CultureInfo.InvariantCulture)),
                ("Cum %",       r => r.CumulativePct.ToString("N1", CultureInfo.InvariantCulture))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchActiveWaits()
    {
        var sb = new StringBuilder(Section(GroupActiveWaits));
        try
        {
            var rows = (await repo.GetActiveWaitsAsync()).ToList();
            if (rows.Count == 0) { sb.AppendLine("  (no active waits)"); return sb.ToString(); }
            sb.Append(Table(rows,
                ("Session", r => r.SessionId),
                ("Blocking", r => r.BlockingSessionId > 0 ? r.BlockingSessionId.ToString(CultureInfo.InvariantCulture) : ""),
                ("Wait Type", r => r.WaitType),
                ("Wait Sec",  r => r.WaitTimeSec.ToString("N1", CultureInfo.InvariantCulture)),
                ("Category",  r => r.WaitCategory),
                ("DB",        r => r.DatabaseName),
                ("Login",     r => r.LoginName),
                ("Query",     r => r.QueryText?.Substring(0, Math.Min(80, r.QueryText?.Length ?? 0)))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    // Cumulative totals rather than the SP Trace page's live window: an exported report is
    // a one-shot snapshot with no baseline to difference against.
    private async Task<string> FetchSpActivity()
    {
        var sb = new StringBuilder(Section(GroupSpTrace));
        try
        {
            var rows = (await repo.GetProcedureStatsTotalsAsync(25)).ToList();
            if (rows.Count == 0) { sb.AppendLine("  (no cached procedure statistics)"); return sb.ToString(); }

            sb.AppendLine("  Totals since each plan was cached — not since server start.");
            sb.AppendLine();
            sb.Append(Table(rows,
                ("Procedure",  r => r.FullName),
                ("Executions", r => r.ExecCount.ToString("N0", CultureInfo.InvariantCulture)),
                ("Avg ms",     r => r.AvgDurationMs.ToString("N1", CultureInfo.InvariantCulture)),
                ("Total ms",   r => r.TotalDurationMs.ToString("N0", CultureInfo.InvariantCulture)),
                ("Max ms",     r => r.MaxDurationMs.ToString("N0", CultureInfo.InvariantCulture)),
                ("Avg CPU ms", r => r.AvgCpuMs.ToString("N1", CultureInfo.InvariantCulture)),
                ("Avg Reads",  r => r.AvgLogicalReads.ToString("N0", CultureInfo.InvariantCulture)),
                ("Last Run",   r => r.LastExecutionTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "")));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchSignalVsResource()
    {
        var sb = new StringBuilder(Section(GroupSignalVsRes));
        try
        {
            var r = await repo.GetSignalVsResourceAsync();
            if (r is null) { sb.AppendLine("  (no data)"); return sb.ToString(); }
            sb.AppendLine(Kv("CPU Pressure Level",      r.CPUPressureLevel, r.CPUPressureLevel != "NORMAL" ? "ALERT" : null));
            sb.AppendLine(Kv("CPU Pressure Description", r.CPUPressureDescription));
            sb.AppendLine(Kv("Total Wait (sec)",         r.TotalWaitSec.ToString("N1", CultureInfo.InvariantCulture)));
            sb.AppendLine(Kv("Signal Wait (CPU) %",      r.ServerSignalWaitPct.ToString("N1", CultureInfo.InvariantCulture), r.ServerSignalWaitPct > 25 ? "CRITICAL: >25%" : r.ServerSignalWaitPct > 10 ? "WARNING: >10%" : null));
            sb.AppendLine(Kv("Resource Wait (I/O) %",    r.ServerResourceWaitPct.ToString("N1", CultureInfo.InvariantCulture)));
            sb.AppendLine(Kv("Signal Wait (sec)",        r.TotalSignalSec.ToString("N1", CultureInfo.InvariantCulture)));
            sb.AppendLine(Kv("Resource Wait (sec)",      r.TotalResourceSec.ToString("N1", CultureInfo.InvariantCulture)));
            sb.AppendLine(Kv("Server Start Time",        r.ServerStartTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchTempDb()
    {
        var sb = new StringBuilder(Section(GroupTempdb));
        try
        {
            var (files, sessions, counters) = await repo.GetTempDbPressureAsync();
            sb.AppendLine("  -- Counters --");
            foreach (var c in counters)
                sb.AppendLine(Kv(c.CounterName, c.CounterValue));
            sb.AppendLine();
            sb.AppendLine("  -- Files --");
            sb.Append(Table(files.ToList(),
                ("File",         f => (object?)f.FileName),
                ("Type",         f => (object?)f.FileType),
                ("Size MB",      f => (object?)f.FileSizeMB.ToString("N0", CultureInfo.InvariantCulture)),
                ("Used MB",      f => (object?)f.SpaceUsedMB.ToString("N0", CultureInfo.InvariantCulture)),
                ("Free MB",      f => (object?)f.FreeSpaceMB.ToString("N0", CultureInfo.InvariantCulture)),
                ("% Used",       f => (object?)f.UsedPct.ToString("N1", CultureInfo.InvariantCulture))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchMemoryGrants()
    {
        var sb = new StringBuilder(Section(GroupMemoryGrants));
        try
        {
            var (grants, clerks, counters) = await repo.GetMemoryGrantsAsync();
            sb.AppendLine("  -- Counters --");
            foreach (var c in counters)
                sb.AppendLine(Kv(c.CounterName, c.CounterValue));
            sb.AppendLine();
            var gl = grants.ToList();
            if (gl.Count > 0)
            {
                sb.AppendLine("  -- Active Grants --");
                sb.Append(Table(gl,
                    ("Session",      g => (object?)g.SessionId),
                    ("DB",           g => g.DatabaseName),
                    ("Req KB",       g => (object?)g.RequestedMemoryKB),
                    ("Granted KB",   g => (object?)g.GrantedMemoryKB),
                    ("Used KB",      g => (object?)g.UsedMemoryKB),
                    ("Wait ms",      g => (object?)g.WaitTimeMs),
                    ("Status",       g => g.RequestStatus)));
            }
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchQueryStore()
    {
        var sb = new StringBuilder(Section(GroupQueryStore));
        try
        {
            var (health, topQueries) = await repo.GetQueryStoreAsync();
            if (health is not null)
            {
                sb.AppendLine(Kv("Database",        health.DatabaseName));
                sb.AppendLine(Kv("State",          health.ActualState, health.ActualState != health.DesiredState ? $"set to {health.DesiredState}" : null));
                sb.AppendLine(Kv("Storage Used MB", health.CurrentStorageSizeMB));
                sb.AppendLine(Kv("Storage Max MB",  health.MaxStorageSizeMB));
                sb.AppendLine(Kv("Storage %",       health.StorageUsedPct.ToString("N1", CultureInfo.InvariantCulture)));
                sb.AppendLine(Kv("Queries",         health.TotalQueries));
                sb.AppendLine(Kv("Plans",           health.TotalPlans));
                sb.AppendLine(Kv("Forced Plans",    health.ForcedPlans));
                sb.AppendLine(Kv("Capture Mode",    health.CaptureMode));
                sb.AppendLine(Kv("Size Cleanup",    health.SizeCleanupMode));
                sb.AppendLine(Kv("Stale After Days", health.StaleQueryThresholdDays));
                sb.AppendLine(Kv("Interval Minutes", health.IntervalLengthMin));
                if (health.WaitStatsCaptureMode is { } waits)
                    sb.AppendLine(Kv("Wait Stats Capture", waits));
                sb.AppendLine();

                var checks = QueryStoreChecks.Run(health);
                sb.AppendLine(CultureInfo.InvariantCulture, $"  -- Settings Checks: {QueryStoreChecks.Worst(checks)} --");
                if (checks.Count == 0)
                    sb.AppendLine("  (no findings)");
                foreach (var c in checks)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"  {c.LevelText,-8} {c.Title}: {c.Reason}");
                sb.AppendLine();

                // On its own, so a failure here still leaves the top queries below.
                if (health.IsEnabled)
                {
                    try { await AppendQueryStoreProblemsAsync(sb, health); }
                    catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); sb.AppendLine(); }
                }
            }
            var tq = topQueries.ToList();
            if (tq.Count > 0)
            {
                sb.AppendLine("  -- Top Queries --");
                sb.Append(Table(tq,
                    ("Query ID",     q => (object?)q.QueryId),
                    ("Executions",   q => (object?)q.TotalExecutions),
                    ("Total CPU ms", q => (object?)q.TotalCpuMs.ToString("N0", CultureInfo.InvariantCulture)),
                    ("Avg CPU ms",   q => (object?)q.AvgCpuMs.ToString("N2", CultureInfo.InvariantCulture)),
                    ("Forced Plan",  q => (object?)(q.IsForcedPlan ? "YES" : ""))));
            }
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    // Forced plans that fail, and where queries waited, over the last 24 hours (#111).
    private async Task AppendQueryStoreProblemsAsync(StringBuilder sb, QueryStoreHealth health)
    {
        var period = QueryStorePeriod.Last24Hours;

        var failing = (await repo.GetQueryStoreForcedPlansAsync(period)).Plans.Rows.Where(p => p.ForceFailures > 0).ToList();
        sb.AppendLine("  -- Forced Plans With Failures --");
        if (failing.Count == 0)
            sb.AppendLine("  (none)");
        else
            sb.Append(Table(failing,
                ("Query ID",    p => (object?)p.QueryId),
                ("Plan ID",     p => (object?)p.PlanId),
                ("Forced By",   p => (object?)p.ForcedBy),
                ("Failures",    p => (object?)p.ForceFailures),
                ("Last Reason", p => (object?)p.LastFailureText)));
        sb.AppendLine();

        if (health.WaitStatsCaptureMode is null)
            return;   // SQL Server 2016 records no waits in Query Store
        var waits = (await repo.GetQueryStoreWaitCategoriesAsync(period)).Rows.Take(5).ToList();
        sb.AppendLine("  -- Top 5 Wait Categories (last 24 h) --");
        if (waits.Count == 0)
            sb.AppendLine(health.WaitStatsCaptureMode == "OFF" ? "  (wait stats capture is off)" : "  (no waits recorded)");
        else
            sb.Append(Table(waits,
                ("Category",  w => (object?)w.Name),
                ("Wait ms",   w => (object?)w.WaitMs.ToString("N0", CultureInfo.InvariantCulture)),
                ("% of All",  w => (object?)w.PctOfAll.ToString("N1", CultureInfo.InvariantCulture))));
        sb.AppendLine();
    }

    private async Task<string> FetchIndexHealth()
    {
        var sb = new StringBuilder(Section(GroupIndexHealth));
        try
        {
            var (missing, unused) = await repo.GetIndexHealthAsync();
            var ml = missing.OrderByDescending(m => m.ImpactScore).ToList();
            if (ml.Count > 0)
            {
                sb.AppendLine("  -- Missing Indexes --");
                sb.Append(Table(ml,
                    ("Table",        m => m.TableName),
                    ("Impact Score", m => m.ImpactScore.ToString("N0", CultureInfo.InvariantCulture)),
                    ("Seeks",        m => m.UserSeeks),
                    ("Severity",     m => m.Severity),
                    ("Existing",     m => m.Comparison),
                    ("Eq Cols",      m => m.EqualityColumns),
                    ("Include Cols", m => m.IncludedColumns)));
            }
            var ul = unused.OrderByDescending(u => u.UserUpdates).ToList();
            if (ul.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  -- Unused Indexes (zero reads) --");
                sb.Append(Table(ul,
                    ("Table",     u => u.TableName),
                    ("Index",     u => u.IndexName),
                    ("Updates",   u => u.UserUpdates),
                    ("Seeks",     u => u.UserSeeks),
                    ("Scans",     u => u.UserScans)));
            }
            var dl = (await repo.GetDuplicateIndexesAsync()).ToList();
            if (dl.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  -- Duplicate and Overlapping Indexes --");
                sb.Append(Table(dl,
                    ("Table",    d => d.TableName),
                    ("Index",    d => d.IndexName),
                    ("Finding",  d => d.Redundancy),
                    ("Keep",     d => d.KeepIndex),
                    ("Size KB",  d => d.SizeKb),
                    ("Reads",    d => d.Reads),
                    ("Writes",   d => d.Writes),
                    ("Keys",     d => d.KeyColumns),
                    ("Included", d => d.IncludedColumns)));
            }
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchResourceQueries()
    {
        var sb = new StringBuilder(Section(GroupResourceQueries));
        try
        {
            var (byReads, byCpu, byHighestReads) = await repo.GetResourceIntensiveQueriesAsync();
            sb.AppendLine("  -- Top by Logical Reads --");
            var rr = byReads.ToList();
            sb.Append(Table(rr,
                ("DB",           r => r.DatabaseName),
                ("Object",       r => r.ObjectName),
                ("Exec Count",   r => r.ExecutionCount),
                ("Total Reads",  r => r.TotalLogicalReads),
                ("Avg Reads",    r => r.AvgLogicalReads),
                ("Avg CPU µs",   r => r.AvgCPUTime),
                ("Avg Elapsed µs", r => r.AvgElapsedTime),
                ("Last Exec",    r => r.LastExecutionTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                ("Query",        r => r.QueryText?.Substring(0, Math.Min(60, r.QueryText?.Length ?? 0)))));

            sb.AppendLine();
            sb.AppendLine("  -- Top by CPU Time --");
            var cr = byCpu.ToList();
            sb.Append(Table(cr,
                ("DB",           r => r.DatabaseName),
                ("Object",       r => r.ObjectName),
                ("Exec Count",   r => r.ExecutionCount),
                ("Total CPU µs", r => r.TotalCPUTime),
                ("Avg CPU µs",   r => r.AvgCPUTime),
                ("Avg Reads",    r => r.AvgLogicalReads),
                ("Avg Elapsed µs", r => r.AvgElapsedTime),
                ("Query",        r => r.QueryText?.Substring(0, Math.Min(60, r.QueryText?.Length ?? 0)))));

            sb.AppendLine();
            sb.AppendLine("  -- Top by Highest Logical Reads (All Databases) --");
            var hr = byHighestReads.ToList();
            sb.Append(Table(hr,
                ("DB",           r => r.DatabaseName),
                ("Object",       r => r.ObjectName),
                ("Exec Count",   r => r.ExecutionCount),
                ("Total Reads",  r => r.TotalLogicalReads),
                ("Last Reads",   r => r.LastLogicalReads),
                ("Avg Reads",    r => r.AvgLogicalReads),
                ("Avg CPU µs",   r => r.AvgCPUTime),
                ("Avg Elapsed µs", r => r.AvgElapsedTime),
                ("Query",        r => r.QueryText?.Substring(0, Math.Min(60, r.QueryText?.Length ?? 0)))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchIndexUsage()
    {
        var sb = new StringBuilder(Section(GroupIndexUsage));
        try
        {
            var rows = (await repo.GetIndexUsagePatternsAsync()).ToList();
            sb.Append(Table(rows,
                ("Table",    r => r.TableName),
                ("Index",    r => r.IndexName),
                ("Type",     r => r.IndexType),
                ("Seeks",    r => r.UserSeeks),
                ("Scans",    r => r.UserScans),
                ("Lookups",  r => r.UserLookups),
                ("Updates",  r => r.UserUpdates),
                ("Health",   r => r.IndexHealth)));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchIndexFrag()
    {
        var sb = new StringBuilder(Section(GroupIndexFrag));
        try
        {
            var rows = (await repo.GetIndexFragmentationAsync()).ToList();
            if (rows.Count == 0) { sb.AppendLine("  (no indexes require action)"); return sb.ToString(); }
            sb.Append(Table(rows,
                ("Table",     r => r.TableName),
                ("Index",     r => r.IndexName),
                ("Frag %",    r => r.FragmentationPercent.ToString("F1", CultureInfo.InvariantCulture)),
                ("Pages",     r => r.PageCount),
                ("Density %", r => r.AvgPageSpaceUsed.ToString("F1", CultureInfo.InvariantCulture)),
                ("Action",    r => r.RecommendedAction)));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchImplicitConv()
    {
        var sb = new StringBuilder(Section(GroupImplicitConv));
        try
        {
            var rows = (await repo.GetImplicitConversionsAsync()).ToList();
            if (rows.Count == 0) { sb.AppendLine("  (no implicit conversions found)"); return sb.ToString(); }
            sb.Append(Table(rows,
                ("DB",       r => r.DatabaseName),
                ("Object",   r => r.ObjectName),
                ("Exec",     r => r.ExecutionCount),
                ("Plan KB",  r => r.PlanSizeKB),
                ("Query",    r => r.QueryText?.Substring(0, Math.Min(80, r.QueryText?.Length ?? 0)))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchStaleStats()
    {
        var sb = new StringBuilder(Section(GroupStaleStats));
        try
        {
            var rows = (await repo.GetStaleStatisticsAsync()).ToList();
            if (rows.Count == 0) { sb.AppendLine("  (no stale statistics)"); return sb.ToString(); }
            sb.Append(Table(rows,
                ("Table",         r => r.TableName),
                ("Statistics",    r => r.StatisticsName),
                ("Last Updated",  r => r.LastUpdated?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "Never"),
                ("Days Old",      r => r.DaysOld),
                ("Rows",          r => r.RowsInTable),
                ("Modifications", r => r.ModificationsSinceLastUpdate),
                ("Threshold",     r => r.Threshold?.ToString("N0", CultureInfo.InvariantCulture)),
                ("Past It",       r => r.IsPastThreshold ? "Yes" : "No"),
                ("Sample %",      r => r.SamplePct.ToString("F1", CultureInfo.InvariantCulture))));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }

    private async Task<string> FetchDatabaseStorage()
    {
        var sb = new StringBuilder(Section(GroupDbStorage));
        try
        {
            var (config, files, tempFiles, tables) = await repo.GetDatabaseStorageAsync();

            // ── Server configuration ──────────────────────────────────
            sb.AppendLine("  -- Server Configuration --");
            foreach (var c in config.OrderBy(x => x.ParameterName))
                sb.AppendLine(Kv(c.ParameterName, c.CurrentValue));
            sb.AppendLine();

            // ── Database file summary (aggregate per DB) ──────────────
            sb.AppendLine("  -- Database File Summary --");
            var dbGroups = files.GroupBy(f => f.DatabaseName).OrderBy(g => g.Key);
            var dbSummary = dbGroups.Select(g => new
            {
                Database   = g.Key,
                Recovery   = g.First().RecoveryModel,
                Compat     = g.First().CompatibilityLevel,
                DataMB     = g.Where(f => f.FileType == "ROWS").Sum(f => f.FileSizeMB),
                LogMB      = g.Where(f => f.FileType == "LOG") .Sum(f => f.FileSizeMB),
                OtherMB    = g.Where(f => f.FileType != "ROWS" && f.FileType != "LOG").Sum(f => f.FileSizeMB),
                TotalMB    = g.Sum(f => f.FileSizeMB),
                QS         = g.First().QueryStoreOn ? "Yes" : "No",
                Encrypted  = g.First().Encrypted    ? "Yes" : "No",
            }).ToList();
            sb.Append(Table(dbSummary,
                ("Database",   r => (object?)r.Database),
                ("Recovery",   r => (object?)r.Recovery),
                ("Compat",     r => (object?)r.Compat),
                ("Data MB",    r => (object?)r.DataMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("Log MB",     r => (object?)r.LogMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("Other MB",   r => (object?)r.OtherMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("Total MB",   r => (object?)r.TotalMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("QS On",      r => (object?)r.QS),
                ("Encrypted",  r => (object?)r.Encrypted)));
            sb.AppendLine();

            // ── TempDB file summary ───────────────────────────────────
            sb.AppendLine("  -- TempDB Files --");
            var tempList = tempFiles.ToList();
            sb.Append(Table(tempList,
                ("File",     t => (object?)t.FileName),
                ("Type",     t => (object?)t.FileType),
                ("Size MB",  t => (object?)t.SizeMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("Used MB",  t => (object?)t.UsedMB.ToString("N2", CultureInfo.InvariantCulture)),
                ("Free MB",  t => (object?)t.FreeMB.ToString("N2", CultureInfo.InvariantCulture))));
            sb.AppendLine();

            // ── Top tables ────────────────────────────────────────────
            sb.AppendLine("  -- Top 20 Tables by Storage --");
            var tbl = tables.ToList();
            sb.Append(Table(tbl,
                ("Schema",    r => (object?)r.SchemaName),
                ("Table",     r => (object?)r.TableName),
                ("Rows",      r => (object?)r.RowCount.ToString("N0", CultureInfo.InvariantCulture)),
                ("Data MB",   r => (object?)r.DataSizeMB.ToString("N3", CultureInfo.InvariantCulture)),
                ("Index MB",  r => (object?)r.IndexSizeMB.ToString("N3", CultureInfo.InvariantCulture)),
                ("Total MB",  r => (object?)r.TotalSizeMB.ToString("N3", CultureInfo.InvariantCulture)),
                ("Indexes",   r => (object?)r.IndexCount),
                ("Type",      r => (object?)r.TableType)));
        }
        catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR: {ex.Message}"); }
        return sb.ToString();
    }
}
