using SqlVitals.Engine.Errors;

namespace SqlVitals.Engine.Cache;

/// <summary>
/// A validator read at most once per cached call (#257, #258): to check the entry, or to keep with
/// a new one, whichever comes first. A query error reading it (a timeout, an engine without the
/// view, no row where one was expected) is no validator: the result is read live and not reused. A
/// failure to reach the server is thrown, so the caller doesn't wait for it twice. A read that
/// answers null (#260: the table is locked now) is no validator either.
/// </summary>
internal sealed class ValidatorRead(Func<CancellationToken, Task<string?>> read)
{
    private Task<string?>? _read;

    public Task<string?> ValidatorAsync(CancellationToken cancellationToken) => _read ??= ReadAsync(cancellationToken);

    private async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken);
        }
        catch (WaitStatsException ex) when (!cancellationToken.IsCancellationRequested && !IsConnectionFailure(ex.Failure.Number))
        {
            return null;
        }
        catch (InvalidOperationException) when (!cancellationToken.IsCancellationRequested)
        {
            // The identity query answered no row: nothing to check against, but the result itself may read fine.
            return null;
        }
    }

    // SqlClient's errors for a server it couldn't reach or sign in to: the next query would fail the same way.
    internal static bool IsConnectionFailure(int number) =>
        number is -1 or 2 or 53 or 64 or 121 or 233 or 4060 or 10053 or 10054 or 10060 or 10061 or 11001 or 18456 or 40613 or 0;
}
