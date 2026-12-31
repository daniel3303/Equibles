using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Listings;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.DelayedTrades.BusinessLogic.SkippedSessions;

// The sessions no file will settle any more. Each is acknowledged once per market and date, in the same save as its
// report, so a restart never repeats it and a failed save is retried whole. An acknowledged session is not a settled
// one: a file that turns up later still settles it, over any bar filled here, and that settle clears the gap.
[Service]
public class SkippedSessionService(
    IServiceScopeFactory scopeFactory,
    DelayedTradeBarWriter barWriter,
    ILogger<SkippedSessionService> logger
)
{
    // passedBy is the marker of the later session the venue's previous-session file settled whole. The session's daily
    // bars are filled from its last readings first, so the report says what was recovered; a gap whose fills failed is
    // reported all the same and only its fills are tried again.
    public async Task<SessionGapResult> AcknowledgeSkipped(
        EquityMarket market,
        DateOnly sessionDate,
        DelayedTradeImportPartition passedBy,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(passedBy);
        await using var settleLock = await LockSession(market, sessionDate, cancellationToken);
        await using var scope = scopeFactory.CreateAsyncScope();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        if (await IsSettled(partitions, market, sessionDate, cancellationToken))
            return new SessionGapResult(SessionGapOutcome.Settled, []);
        var gap = await Gap(partitions, market, sessionDate, cancellationToken);
        if (gap is { BarsUnsettled: 0 })
            return new SessionGapResult(SessionGapOutcome.AlreadyAcknowledged, []);

        var fill = NewGap(market, sessionDate, passedBy.SourceUrl, passedBy.TermsUrl);
        fill.FileSha256 = passedBy.FileSha256;
        var failures = await FillDailyBars(
            scope.ServiceProvider,
            market,
            fill,
            utcNow,
            cancellationToken
        );
        if (gap != null)
        {
            gap.BarsInserted += fill.BarsInserted;
            gap.BarsUnsettled = fill.BarsUnsettled;
            gap.BarsSkippedBasis = fill.BarsSkippedBasis;
            gap.BarsSkippedIdentity = fill.BarsSkippedIdentity;
            gap.BarsSkippedInvalid = fill.BarsSkippedInvalid;
            await partitions.SaveChanges();
            return new SessionGapResult(SessionGapOutcome.AlreadyAcknowledged, failures);
        }

        await Report(
            scope.ServiceProvider,
            partitions,
            fill,
            $"DelayedTradesGap({market.Code})",
            $"{market.Code} session {sessionDate:yyyy-MM-dd} was skipped by the venue: its previous-session file moved on to {passedBy.PartitionDate:yyyy-MM-dd} and no closing file was kept. "
                + $"Daily bars filled provisionally: {fill.BarsInserted} of {fill.MatchedCount} complete readings ({fill.BarsUnsettled} to retry). "
                + "Minute bars and every other daily bar stay missing; only the venue's own file of that session can settle it."
        );
        return new SessionGapResult(SessionGapOutcome.Acknowledged, failures);
    }

    // A session that left the closing-file retention unsettled; a gap already acknowledged expires silently.
    public async Task<SessionGapOutcome> AcknowledgeExpired(
        EquityMarket market,
        DateOnly sessionDate,
        int retentionDays,
        CancellationToken cancellationToken
    )
    {
        await using var settleLock = await LockSession(market, sessionDate, cancellationToken);
        await using var scope = scopeFactory.CreateAsyncScope();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        if (await IsSettled(partitions, market, sessionDate, cancellationToken))
            return SessionGapOutcome.Settled;
        if (await Gap(partitions, market, sessionDate, cancellationToken) != null)
            return SessionGapOutcome.AlreadyAcknowledged;
        await Report(
            scope.ServiceProvider,
            partitions,
            NewGap(market, sessionDate, sourceUrl: "", termsUrl: ""),
            $"DelayedTradesStale({market.Code})",
            $"{market.Code} owed session {sessionDate:yyyy-MM-dd} expired unsettled past {retentionDays}-day closing-session retention."
        );
        return SessionGapOutcome.Acknowledged;
    }

    // Removes the gaps whose session has settled whole since; one settled without a companion file is still a gap.
    public async Task<IReadOnlyList<DateOnly>> ClearRecovered(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        var whole = partitions
            .GetByScope(DelayedTradeDataset.SettledBars, market.Code)
            .Where(marker => marker.UnreadFileCount == 0);
        var recovered = await partitions
            .GetByScope(DelayedTradeDataset.SessionGap, market.Code)
            .Where(gap => whole.Any(marker => marker.PartitionDate == gap.PartitionDate))
            .OrderBy(gap => gap.PartitionDate)
            .ToListAsync(cancellationToken);
        if (recovered.Count == 0)
            return [];
        partitions.Delete(recovered);
        await partitions.SaveChanges();
        var dates = recovered.Select(gap => gap.PartitionDate).ToList();
        logger.LogInformation(
            "{Market}: skipped session(s) {Sessions} have settled; their gaps are cleared",
            market.Code,
            string.Join(", ", dates.Select(day => day.ToString("yyyy-MM-dd")))
        );
        return dates;
    }

    // The readings that survive are of the listings that have not traded since. One is used only when the session's own
    // current-session capture carries its file's hash and address, and only for the listing it was stored under, still
    // the one verified active claim of its ISIN and venue in its currency. gap takes the counts.
    private async Task<IReadOnlyList<Exception>> FillDailyBars(
        IServiceProvider services,
        EquityMarket market,
        DelayedTradeImportPartition gap,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        var repository = services.GetRequiredService<LatestDelayedTradeRepository>();
        var readings = await repository
            .GetByMarket(market.Code)
            .AsNoTracking()
            .Where(reading =>
                reading.SessionDate == gap.PartitionDate
                && reading.IsSessionComplete
                && reading.SourceKey == market.DelayedTradeSource
            )
            .OrderBy(reading => reading.EquityListingId)
            .ToListAsync(cancellationToken);
        if (readings.Count == 0)
            return [];
        var files = await services
            .GetRequiredService<DelayedTradeFileCaptureRepository>()
            .GetServedSessionFiles(
                market.Code,
                market.DelayedTradeSource,
                market.DelayedTradeLocationCode,
                gap.PartitionDate,
                cancellationToken
            );
        var listings = DelayedTradeListingMap.Build(
            await repository
                .GetVerifiedListings(market.MarketIdentifierCodes)
                .ToListAsync(cancellationToken)
        );
        var localToday = DelayedTradeClock.LocalDate(utcNow, DelayedTradeClock.Zone(market));
        var failures = new List<Exception>();
        gap.MatchedCount = readings.Count;
        foreach (var reading in readings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !files.Contains((reading.SourceUrl, reading.FileSha256))
                || !listings.TryResolve(reading.Isin, reading.Mic, out var listing)
                || listing.EquityListingId != reading.EquityListingId
                || listing.TradingCurrency != reading.Currency
            )
            {
                gap.BarsSkippedIdentity++;
                continue;
            }
            try
            {
                DelayedTradeImportService.Count(
                    gap,
                    await barWriter.InsertProvisional(
                        listing,
                        reading,
                        localToday,
                        cancellationToken
                    )
                );
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                gap.BarsUnsettled++;
                failures.Add(exception);
                logger.LogWarning(
                    exception,
                    "{Market} {Session}: provisional daily bar failed for {Isin} on {Venue}",
                    market.Code,
                    gap.PartitionDate,
                    reading.Isin,
                    reading.Mic
                );
            }
        }
        logger.LogInformation(
            "{Market} {Session}: {Inserted} of {Readings} complete readings filled a missing daily bar ({Identity} identity skips, {Basis} basis skips, {Invalid} invalid, {Failed} failed)",
            market.Code,
            gap.PartitionDate,
            gap.BarsInserted,
            readings.Count,
            gap.BarsSkippedIdentity,
            gap.BarsSkippedBasis,
            gap.BarsSkippedInvalid,
            gap.BarsUnsettled
        );
        return failures;
    }

    // One save writes the report and the acknowledgement: neither can stand without the other.
    private async Task Report(
        IServiceProvider services,
        DelayedTradeImportPartitionRepository partitions,
        DelayedTradeImportPartition gap,
        string context,
        string message
    )
    {
        partitions.Add(gap);
        await services
            .GetRequiredService<ErrorManager>()
            .Create(ErrorSource.DelayedTradeScraper, context, message, null);
        logger.LogWarning("{Report}", message);
    }

    private async Task<IAsyncDisposable> LockSession(
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            return await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .AcquireSessionSettleLock(market.Code, sessionDate, scope, cancellationToken);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> IsSettled(
        DelayedTradeImportPartitionRepository partitions,
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    ) =>
        await partitions.GetMarker(
            DelayedTradeDataset.SettledBars,
            sessionDate,
            market.Code,
            cancellationToken
        ) != null;

    private static Task<DelayedTradeImportPartition> Gap(
        DelayedTradeImportPartitionRepository partitions,
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    ) =>
        partitions.GetMarker(
            DelayedTradeDataset.SessionGap,
            sessionDate,
            market.Code,
            cancellationToken
        );

    private static DelayedTradeImportPartition NewGap(
        EquityMarket market,
        DateOnly sessionDate,
        string sourceUrl,
        string termsUrl
    ) =>
        new()
        {
            Dataset = DelayedTradeDataset.SessionGap,
            PartitionDate = sessionDate,
            ScopeKey = market.Code,
            SourceUrl = sourceUrl.TruncateToFit(500),
            TermsUrl = termsUrl.TruncateToFit(500),
        };
}
