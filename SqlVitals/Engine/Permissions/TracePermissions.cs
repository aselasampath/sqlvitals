using SqlVitals.Engine.Repositories;

namespace SqlVitals.Engine.Permissions;

/// <summary>
/// What the server answered about event sessions (#308): who the login is there, and what it may
/// do. A permission is null when the server has none of that name: SQL Server 2017 and 2019 have
/// only the broad ones.
/// </summary>
/// <param name="LoginIsOwn">False when it signs in through a group: a GRANT to its own name would fail.</param>
/// <param name="AlterAny">ALTER ANY EVENT SESSION, which allows all of it.</param>
/// <param name="ViewState">VIEW SERVER STATE; on Azure SQL Database, VIEW DATABASE STATE.</param>
public sealed record TracePermissionProbe(
    int    EngineEdition,
    string Login,
    string DatabaseUser,
    string Database,
    bool   LoginIsOwn,
    bool?  AlterAny,
    bool?  CreateAny,
    bool?  EnableAny,
    bool?  DisableAny,
    bool?  DropAny,
    bool?  ViewState,
    bool?  ViewPerformanceState);

/// <summary>A permission a capture needs and the login lacks.</summary>
/// <param name="Permission">As the GRANT names it: "DROP ANY EVENT SESSION".</param>
/// <param name="For">What it is for: "drop it".</param>
public sealed record TraceNeed(string Permission, string For);

/// <summary>Whether the login can capture calls, and what would let it.</summary>
/// <param name="GrantScript">Grants what's missing and nothing else, for a DBA to run; null when nothing is.</param>
/// <param name="Warning">What the script allows beyond a capture; null with no script.</param>
/// <param name="Database">The connection's database; empty when not known.</param>
/// <param name="AllDatabases">A capture can take in every database: not on Azure SQL Database, whose sessions belong to one.</param>
public sealed record TracePermissionReport(IReadOnlyList<TraceNeed> Missing, string? GrantScript, string? Warning, string Database = "", bool AllDatabases = true)
{
    public static TracePermissionReport Granted { get; } = new([], null, null);

    public bool CanCapture => Missing.Count == 0;
}

/// <summary>A capture wasn't started, and nothing was made on the server: the login lacks a permission.</summary>
public sealed class TracePermissionException(TracePermissionReport report)
    : Exception($"This login can't capture calls. It is missing {string.Join(", ", report.Missing.Select(m => m.Permission))}.")
{
    public TracePermissionReport Report { get; } = report;
}

/// <summary>
/// The least a login needs to capture calls (#308): to create an event session, start it, read it,
/// stop it and drop it. Each is checked on its own, and a broader permission that includes it
/// counts. Without all of them nothing is created, so no session is left that the login can't drop.
/// <para>Pure and static, so it is unit-testable without a server.</para>
/// </summary>
public static class TracePermissions
{
    public static TracePermissionReport Evaluate(TracePermissionProbe probe)
    {
        var azureDb = probe.EngineEdition == ServerCapabilities.AzureSqlDatabaseEdition;
        var kind    = azureDb ? "DATABASE EVENT SESSION" : "EVENT SESSION";
        var state   = azureDb ? "DATABASE" : "SERVER";

        // The narrow ones, where the server has them: the broad one gives them all, less any that
        // was denied, and a login that can't drop a session mustn't make one. On Azure they are accepted but not asked for:
        // that they are enough there is untested, and the broad one is known to be.
        var narrow = probe is { CreateAny: not null, EnableAny: not null, DisableAny: not null, DropAny: not null };
        var offerNarrow = narrow && !azureDb && probe.EngineEdition != ServerCapabilities.ManagedInstanceEdition;

        var missing = new List<TraceNeed>();
        if (narrow ? probe is not { CreateAny: true, EnableAny: true, DisableAny: true, DropAny: true } : probe.AlterAny != true)
        {
            if (offerNarrow || narrow && probe.AlterAny == true)
            {
                Need(probe.CreateAny, $"CREATE ANY {kind}", "create an event session");
                Need(probe.EnableAny, $"ALTER ANY {kind} ENABLE", "start it");
                Need(probe.DisableAny, $"ALTER ANY {kind} DISABLE", "stop it");
                Need(probe.DropAny, $"DROP ANY {kind}", "drop it");
            }
            else
                missing.Add(new($"ALTER ANY {kind}", "create, start and drop an event session"));
        }
        if (probe.ViewState != true && probe.ViewPerformanceState != true)
            missing.Add(new(offerNarrow && probe.ViewPerformanceState is not null ? $"VIEW {state} PERFORMANCE STATE" : $"VIEW {state} STATE", "read it"));

        return missing.Count == 0 ? new([], null, null, probe.Database, !azureDb)
            : new(missing, Script(probe, azureDb, missing), Warning(azureDb, missing), probe.Database, !azureDb);

        void Need(bool? held, string permission, string what)
        {
            if (held != true)
                missing.Add(new(permission, what));
        }
    }

    // As the first-run check writes its own (PermissionCheck.GrantScript).
    private static string Script(TracePermissionProbe probe, bool azureDb, List<TraceNeed> missing)
    {
        var lines = new List<string>();
        if (azureDb)
        {
            lines.Add($"-- SqlVitals: what {probe.DatabaseUser} needs to capture calls in the database {probe.Database}.");
            lines.Add($"-- Run it in {probe.Database}, connected as its owner or an admin (Azure SQL Database has no USE).");
            if (!probe.LoginIsOwn)
            {
                lines.Add($"-- {probe.DatabaseUser} signs in through a Microsoft Entra group and has no user of its own. Grant to the");
                lines.Add("-- group's user instead (every member gets it), or create a user for it first:");
                lines.Add($"-- CREATE USER {PermissionCheck.Bracket(probe.DatabaseUser)} FROM EXTERNAL PROVIDER;");
            }
        }
        else
        {
            lines.Add($"-- SqlVitals: what {probe.Login} needs to capture calls. Run it once, as a DBA.");
            if (!probe.LoginIsOwn)
            {
                lines.Add($"-- {probe.Login} signs in through a Windows group and has no login of its own. Grant to the");
                lines.Add("-- group's login instead (every member gets it), or create a login for it first:");
                lines.Add($"-- CREATE LOGIN {PermissionCheck.Bracket(probe.Login)} FROM WINDOWS;");
            }
            lines.Add(string.Empty);
            lines.Add("USE [master];");
        }
        var grantee = PermissionCheck.Bracket(azureDb ? probe.DatabaseUser : probe.Login);
        lines.AddRange(missing.Select(m => $"GRANT {m.Permission} TO {grantee};"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string Warning(bool azureDb, List<TraceNeed> missing)
    {
        var where = azureDb ? "in the database" : "on the server";
        var broad = missing.Exists(m => m.Permission.StartsWith("ALTER ANY", StringComparison.Ordinal) && m.Permission.EndsWith("SESSION", StringComparison.Ordinal));
        var sessions = missing.Exists(m => m.Permission.EndsWith("SESSION", StringComparison.Ordinal) || m.Permission.Contains("SESSION ", StringComparison.Ordinal));
        return "This gives more than a capture needs. "
               + (!sessions ? ""
                  : $"It covers every event session {where}, not only SqlVitals's, so the login could start, stop or drop someone else's{(broad ? ", or change them" : "")}. ")
               + "A capture shows the SQL and the parameter values that other users send, which can hold personal data. SqlVitals does not run this script.";
    }
}
