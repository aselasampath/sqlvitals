using System.Globalization;

namespace SqlVitals.Engine.Monitoring;

/// <summary>A row of msdb.dbo.suspect_pages (#289): a page SQL Server met damaged, or that was since put right.</summary>
/// <param name="FileName">The file's logical name; null when the login can't see the database's files.</param>
/// <param name="EventType">1 an 823 or 824 error, 2 a bad checksum, 3 a torn page; 4 restored, 5 repaired, 7 deallocated.</param>
/// <param name="ErrorCount">How often it was met.</param>
/// <param name="LastSeen">On the server's clock.</param>
public sealed record SuspectPage(string Database, int FileId, string? FileName, long PageId, int EventType, int ErrorCount, DateTime LastSeen)
{
    /// <summary>Still marked damaged; an event type SqlVitals doesn't know counts as damage rather than being passed over.</summary>
    public bool IsDamaged => EventType is not (4 or 5 or 7);

    public string ErrorType => EventType switch
    {
        1 => "823 or 824 error",
        2 => "bad checksum",
        3 => "torn page",
        4 => "restored",
        5 => "repaired",
        7 => "deallocated by DBCC",
        _ => string.Format(CultureInfo.InvariantCulture, "event type {0}", EventType),
    };

    /// <summary>
    /// The pages still damaged, one row each, the database with the most first: a page's newest row
    /// says whether it was restored or repaired since it was last met damaged.
    /// </summary>
    public static IReadOnlyList<SuspectPage> Damaged(IEnumerable<SuspectPage> rows)
    {
        var damaged = rows
            .GroupBy(r => (r.Database, r.FileId, r.PageId))
            // Put right in the same instant it was met: put right.
            .Select(g => g.OrderByDescending(r => r.LastSeen).ThenBy(r => r.IsDamaged).First())
            .Where(r => r.IsDamaged)
            .ToList();
        var counts = damaged.GroupBy(r => r.Database).ToDictionary(g => g.Key, g => g.Count());
        return damaged
            .OrderByDescending(r => counts[r.Database])
            .ThenBy(r => r.Database, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.FileId).ThenBy(r => r.PageId)
            .ToList();
    }
}
