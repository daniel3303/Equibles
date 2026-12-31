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
    // passedBy is the marker of the later session the venue's previous-session file settled whole; it proves a new gap,
    // and one already acknowledged stands without it. The session's daily bars are filled from its last readings first,
    // so the report says what was recovered; a gap whose fills failed is reported all the same and only its fills are
    // tried again.
    public async Task<SessionGapResult> AcknowledgeSkipped(
        EquityMarket market,
        DateOnly sessionDate,
        DelayedTradeImportPartition passedBy,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        await using var settleLock = await LockSession(market, sessionDate, cancellationToken);
        await using var scope = scopeFactory.CreateAsyncScope();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        if (await IsSettled(partitions, market, sessionDate, cancellationToken))
            return new SessionGapResult(SessionGapOutcome.Settled, []);
        var gap = await Gap(partitions, market, sessionDate, cancellationToken);
        if (gap is { BarsUnsettled: 0 })
            return new SessionGapResult(SessionGapOutcome.AlreadyAcknowledged, []);

        // Only a new gap reaches the report below, and without a stored gap the witness is always the later marker.
        var witness = passedBy ?? gap ?? throw new ArgumentNullException(nameof(passedBy));
        var fill = NewGap(market, sessionDate, witness.SourceUrl, witness.TermsUrl);
        fill.FileSha256 = witness.FileSha256;
        var failures = await FillDailyBars(
            scope.ServiceProvider,
            market,
            fill,
            utcNow,
            cancellationToken
        );
        if (gap != null)
        {
            gap.MatchedCount = fill.MatchedCount;
            gap.BarsInserted = fill.BarsInserted;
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
            $"{market.Code} session {sessionDate:yyyy-MM-dd} was skipped by the venue: its previous-session file moved on to {witness.PartitionDate:yyyy-MM-dd} and no closing file was kept. "
                + $"{fill.BarsInserted} missing daily bar(s) filled provisionally from complete readings, {fill.BarsUnsettled} to retry; daily bars already stored are unchanged. "
                + "The session's minute bars stay missing, and only the venue's own file of it can settle it."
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

    // Records the sessions seen trading that nothing has settled or acknowledged, drops the records of those that since
    // were, and returns every session still owed. Each date is written under its settle lock, so two workers never race
    // for one row.
    public async Task<IReadOnlyList<DateOnly>> TrackOwed(
        EquityMarket market,
        IEnumerable<DateOnly> owedSessions,
        CancellationToken cancellationToken
    )
    {
        List<DateOnly> tracked;
        await using (var scope = scopeFactory.CreateAsyncScope())
            tracked = await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .GetByScope(DelayedTradeDataset.OwedSession, market.Code)
                .Select(row => row.PartitionDate)
                .ToListAsync(cancellationToken);
        var owed = new List<DateOnly>();
        foreach (var day in tracked.Union(owedSessions).Order().ToList())
        {
            await using var settleLock = await LockSession(market, day, cancellationToken);
            await using var scope = scopeFactory.CreateAsyncScope();
            var partitions =
                scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
            var isOwed =
                !await IsSettled(partitions, market, day, cancellationToken)
                && await Gap(partitions, market, day, cancellationToken) == null;
            if (isOwed)
                owed.Add(day);
            if (isOwed == tracked.Contains(day))
                continue;
            var row = await partitions.GetMarker(
                DelayedTradeDataset.OwedSession,
                day,
                market.Code,
                cancellationToken
            );
            if (isOwed == (row != null))
                continue;
            if (isOwed)
                partitions.Add(NewRow(DelayedTradeDataset.OwedSession, market, day, "", ""));
            else
                partitions.Delete(row);
            await partitions.SaveChanges();
        }
        return owed;
    }

    // Removes the gaps whose session has settled whole since. One settled without a companion file is still a gap, and
    // so is one with a provisional bar the session's last settled file neither prices nor proves absent.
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
        var unproven = partitions
            .GetByMarketItems(DelayedTradeDataset.ProvisionalBar, market.Code)
            .Where(record => record.MatchedCount == 0);
        var recovered = await partitions
            .GetByScope(DelayedTradeDataset.SessionGap, market.Code)
            .Where(gap =>
                whole.Any(marker => marker.PartitionDate == gap.PartitionDate)
                && !unproven.Any(record => record.PartitionDate == gap.PartitionDate)
            )
            .OrderBy(gap => gap.PartitionDate)
            .Select(gap => gap.PartitionDate)
            .ToListAsync(cancellationToken);
        var dates = new List<DateOnly>();
        foreach (var day in recovered)
        {
            await using var settleLock = await LockSession(market, day, cancellationToken);
            if (await Gap(partitions, market, day, cancellationToken) is not { } gap)
                continue;
            partitions.Delete(gap);
            await partitions.SaveChanges();
            dates.Add(day);
        }
        if (dates.Count == 0)
            return [];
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
        var failures = new List<Exception>();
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
        // Counted from the owners saved with each bar, so a bar an earlier, interrupted attempt inserted is reported too.
        var partitions = services.GetRequiredService<DelayedTradeImportPartitionRepository>();
        gap.BarsInserted = await partitions
            .GetByMarketItems(DelayedTradeDataset.ProvisionalBar, market.Code)
            .CountAsync(record => record.PartitionDate == gap.PartitionDate, cancellationToken);
        logger.LogInformation(
            "{Market} {Session}: {Inserted} missing daily bars filled provisionally from {Readings} complete readings ({Identity} identity skips, {Basis} basis skips, {Invalid} invalid, {Failed} failed)",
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
    ) => NewRow(DelayedTradeDataset.SessionGap, market, sessionDate, sourceUrl, termsUrl);

    private static DelayedTradeImportPartition NewRow(
        string dataset,
        EquityMarket market,
        DateOnly sessionDate,
        string sourceUrl,
        string termsUrl
    ) =>
        new()
        {
            Dataset = dataset,
            PartitionDate = sessionDate,
            ScopeKey = market.Code,
            SourceUrl = sourceUrl.TruncateToFit(500),
            TermsUrl = termsUrl.TruncateToFit(500),
        };
}
