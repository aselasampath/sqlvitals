using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Repositories;

/// <summary>The health checks read every few minutes rather than every sample (#174): disk, backups, Agent jobs, damaged pages.</summary>
public interface IServerChecksRepository
{
    /// <summary>
    /// Free space on each volume holding database files, the databases past their backup RPO, the
    /// Agent jobs that failed since the last read and the pages still marked damaged. Never throws for Azure SQL Database or a
    /// part the login can't read: that part is null, with why.
    /// </summary>
    Task<ServerCheckFigures> GetServerChecksAsync(ServerChecksRequest request, CancellationToken cancellationToken = default);
}
