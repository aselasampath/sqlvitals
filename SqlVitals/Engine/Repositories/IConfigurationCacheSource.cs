using SqlVitals.Engine.ConfigChecks;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// What Config Checks' cache (#261) reads besides the page's own read: the cheap state that says
/// whether cached checks still hold. Only the repository that reads the server has it; the page
/// doesn't use it.
/// </summary>
public interface IConfigurationCacheSource : IConfigurationRepository
{
    /// <summary>
    /// One string for what the checks read that can change: the server's version and start time,
    /// the connection's database, whether the login has VIEW SERVER STATE (or VIEW SERVER
    /// PERFORMANCE STATE), the three options, each database's options and last CHECKDB, the files'
    /// growth and the database's constraints, in one query of catalog views; when the login may read
    /// them, the processors and memory, the logs' growths and shrinks and msdb's damaged pages, each
    /// in its own; and the limits, the list of builds and today's date. A failure is thrown: then the
    /// cached checks aren't used.
    /// </summary>
    Task<string> GetConfigurationValidatorAsync(ConfigCheckLimits? limits = null, CancellationToken cancellationToken = default);
}
