using Equibles.Core.AutoWiring;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred;
using Equibles.Integrations.Fred.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Fred.HostedService.Services;

/// <summary>
/// Brings a scheduled print in minutes after FRED posts it rather than at the next daily sweep.
/// FRED offers no push or per-series feed, so each curated series of a High or Medium release is
/// asked, on its release day, whether it changed since its last import: a conditional read that
/// costs a bodiless 304 until it has.
/// </summary>
[Service]
public class FredReleaseCheckService
{
    public const FredReleaseImportance MinimumImportance = FredReleaseImportance.Medium;

    // FRED's short frequency code for a daily series, as FredImportService stores it.
    private const string DailyFrequency = "D";

    private static readonly HashSet<string> CuratedFredSeries = CuratedSeriesRegistry
        .Series.Where(s => s.Source == IndicatorSource.Fred)
        .Select(s => s.SeriesId)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FredReleaseCheckService> _logger;
    private readonly IFredClient _fredClient;
    private readonly FredImportService _importService;

    public FredReleaseCheckService(
        IServiceScopeFactory scopeFactory,
        ILogger<FredReleaseCheckService> logger,
        IFredClient fredClient,
        FredImportService importService
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _fredClient = fredClient;
        _importService = importService;
    }

    public async Task<List<DateOnly>> ReleaseDays(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dates = scope.ServiceProvider.GetRequiredService<FredReleaseDateRepository>();
        return await dates
            .GetFredReleaseDays(from, to, MinimumImportance)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Checks once each curated series scheduled on <paramref name="releaseDay"/> that is not in
    /// <paramref name="refreshed"/>, adds the ones this day's release has reached, and returns
    /// whether any is still waiting. An outage page aborts the pass.
    /// </summary>
    public async Task<bool> Check(
        DateOnly releaseDay,
        ISet<string> refreshed,
        CancellationToken cancellationToken
    )
    {
        List<FredSeries> scheduled;
        using (var scope = _scopeFactory.CreateScope())
        {
            var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
            scheduled = await seriesRepo
                .GetReleasingOn(releaseDay, MinimumImportance)
                .ToListAsync(cancellationToken);
        }

        var waiting = scheduled
            .Where(s => CuratedFredSeries.Contains(s.SeriesId) && !refreshed.Contains(s.SeriesId))
            .ToList();
        var windowOpens = FredReleaseWindow.OpensAt(releaseDay);
        foreach (var series in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await Refresh(series, windowOpens, cancellationToken))
                    refreshed.Add(series.SeriesId);
            }
            // One series' failure (a timeout, a bad body, a database fault in its import) must not keep the series
            // after it from being asked, so it is logged and the pass goes on; only an outage page ends the pass.
            catch (Exception ex)
                when (ex is not FredUnavailableException
                    && (
                        ex is not OperationCanceledException
                        || !cancellationToken.IsCancellationRequested
                    )
                )
            {
                _logger.LogWarning(
                    ex,
                    "Failed to check FRED series {SeriesId} for its release, checking again next pass",
                    series.SeriesId
                );
            }
        }

        return waiting.Exists(s => !refreshed.Contains(s.SeriesId));
    }

    // True once the import holds a change FRED made after the day's window opened; an older change
    // the last import missed is imported too, but the day's print is still to come.
    private async Task<bool> Refresh(
        FredSeries series,
        DateTimeOffset windowOpens,
        CancellationToken cancellationToken
    )
    {
        // LastUpdated is when our last import finished, so FRED's 304 means nothing changed since.
        DateTimeOffset? importedAt = series.LastUpdated is { } stamp
            ? new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc))
            : null;
        var modification = await _fredClient.GetSeriesModification(series.SeriesId, importedAt);
        if (!modification.Modified)
            return false;
        if (importedAt is not null && !(modification.LastModified > importedAt))
            return false;

        await _importService.ImportRecent(series, cancellationToken);
        _logger.LogInformation(
            "FRED changed series {SeriesId} at {LastModified}; imported its recent observations",
            series.SeriesId,
            modification.LastModified
        );
        // A daily series changes every day, so a change in the window need not be the scheduled print (the target
        // range moves at 14:00, after its routine morning value): it is checked until the window closes.
        return modification.LastModified >= windowOpens && series.Frequency != DailyFrequency;
    }
}
