using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Congress.HostedService.Services;

/// <summary>
/// Holds Senate eFD fetches for a day after eFD denies this host, so a lasting block costs one
/// Errors row a day instead of one per lane per worker start. The denial's Errors row is the
/// record: the outage stays visible, and deleting the row lets the next cycle try again.
/// </summary>
[Service]
public class SenateAccessGate
{
    internal const string ErrorContext = "Congress.SenateAccessDenied";
    internal static readonly TimeSpan HoldInterval = TimeSpan.FromDays(1);
    private static readonly SemaphoreSlim RecordLock = new(1, 1);

    private readonly ErrorRepository _errorRepository;
    private readonly ILogger<SenateAccessGate> _logger;

    public SenateAccessGate(ErrorRepository errorRepository, ILogger<SenateAccessGate> logger)
    {
        _errorRepository = errorRepository;
        _logger = logger;
    }

    // Fails open: a lookup fault attempts the fetch rather than hiding a source that recovered.
    public virtual async Task ThrowIfHeld(CancellationToken ct)
    {
        DateTime? deniedAt;
        try
        {
            deniedAt = await FindRecentDenial(_errorRepository, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the last Senate eFD denial; fetching anyway");
            return;
        }

        if (deniedAt is { } at)
            throw new SenateAccessDeniedException(
                $"Senate eFD denied access at {at:u}; the next attempt is after "
                    + $"{at + HoldInterval:u}",
                observed: false
            );
    }

    private static Task<DateTime?> FindRecentDenial(
        ErrorRepository errorRepository,
        CancellationToken ct
    )
    {
        var since = DateTime.UtcNow - HoldInterval;
        return errorRepository
            .GetBySource(ErrorSource.CongressScraper)
            .Where(error => error.Context == ErrorContext && error.CreationTime > since)
            .MaxAsync(error => (DateTime?)error.CreationTime, ct);
    }

    /// <summary>
    /// Records a denial eFD answered as one Errors row, which holds both Senate lanes; a held
    /// attempt or a concurrent second lane within <see cref="HoldInterval"/> is only logged.
    /// </summary>
    internal static async Task Record(
        SenateAccessDeniedException denial,
        ErrorReporter errorReporter,
        ILogger logger,
        string lane,
        ErrorRepository errorRepository = null,
        CancellationToken ct = default
    )
    {
        if (!denial.Observed)
        {
            logger.LogInformation("{Lane} skipped: {Reason}", lane, denial.Message);
            return;
        }

        await RecordLock.WaitAsync(ct);
        try
        {
            if (errorRepository != null)
            {
                DateTime? deniedAt = null;
                try
                {
                    deniedAt = await FindRecentDenial(errorRepository, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Could not read the last Senate eFD denial; recording anyway"
                    );
                }

                if (deniedAt is { } at)
                {
                    logger.LogInformation(
                        "{Lane} denial already recorded at {DeniedAt:u}: {Reason}",
                        lane,
                        at,
                        denial.Message
                    );
                    return;
                }
            }

            logger.LogWarning("{Lane} failed: {Reason}", lane, denial.Message);
            await errorReporter.Report(ErrorSource.CongressScraper, ErrorContext, denial);
        }
        finally
        {
            RecordLock.Release();
        }
    }
}
