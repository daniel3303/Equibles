using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Listings;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.DelayedTrades.BusinessLogic.SessionResults;

// Compares each settled session of a market with the venue's own session results, once: the daily price feed stays
// the source, and the venue's bar repairs what the feed lacks or damaged (DelayedTradeBarWriter.Repair). A date is
// asked some days after it (the feed's own later answers come first), within a bounded horizon, oldest first, a few
// a pass and paced; its marker, a date without a session included, makes every later pass skip it.
//
// The feed also stores a zero-volume placeholder bar on dates the venue held no session at all, at any age, and puts
// it back whenever it replaces a listing's history. So a no-session answer removes the date's feed-owned zero-volume
// bars, and once a local day a closed-date sweep finds every settled date on which the market's listings hold bars and
// none with volume: one marked as no session loses its placeholders again without a request, one never asked joins
// the pass's queue after the horizon's dates (newest first, under the same cap and pacing), one marked as a session is
// left alone. A bar with volume and a venue-owned bar are never removed.
//
// The marker counts the outcomes it has columns for; a healthy feed bar kept as it is and an equal venue bar are the
// matched lines those leave over, and the pass's log line names both.
[Service]
public class SessionResultsRepairService(
    IServiceScopeFactory scopeFactory,
    DelayedTradeBarWriter barWriter,
    SessionResultsSweepState sweepState,
    IOptions<DelayedTradeScraperOptions> options,
    ILogger<SessionResultsRepairService> logger
)
{
    public async Task<SessionResultsRepairPass> Repair(
        EquityMarket market,
        ISessionResultsSource source,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        var settings = options.Value;
        if (settings.SessionResultsSessionsPerPass <= 0)
            return SessionResultsRepairPass.Idle;
        // The venue's table names no venue code, so it can only be read for a market priced on one line.
        var venues = market.RegularLineCodes.ToList();
        if (venues.Count != 1)
        {
            logger.LogWarning(
                "{Market} names session-results source {Source} but is priced on {Count} venue codes; nothing is repaired",
                market.Code,
                source.SourceKey,
                venues.Count
            );
            return new SessionResultsRepairPass(0, 0, "more than one venue code");
        }
        var venue = venues[0];
        var localToday = DelayedTradeClock.LocalDate(utcNow, DelayedTradeClock.Zone(market));
        var last = localToday.AddDays(-Math.Max(1, settings.SessionResultsSettleDays));
        var first = localToday.AddDays(-Math.Max(0, settings.SessionResultsHorizonDays));
        var due = await DueDates(market, first, last, settings, cancellationToken);
        var sweepDue = !sweepState.SweptOn(market.Code, localToday);
        if (due.Count == 0 && !sweepDue && sweepState.Pending(market.Code).Count == 0)
            return SessionResultsRepairPass.Idle;
        var (map, listingIds) = await LoadListings(market, cancellationToken);
        // Nothing could match, so nothing is asked; the dates stay due for when the market has listings.
        if (map.Count == 0)
            return SessionResultsRepairPass.Idle;
        if (sweepDue)
            await SweepClosedDates(market, listingIds, localToday, first, last, cancellationToken);
        var candidates = await DueCandidates(
            market,
            settings.SessionResultsSessionsPerPass - due.Count,
            cancellationToken
        );

        var requested = 0;
        var marked = 0;
        foreach (var date in due.Concat(candidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (requested > 0 && settings.SessionResultsRequestDelaySeconds > 0)
                await Task.Delay(
                    TimeSpan.FromSeconds(settings.SessionResultsRequestDelaySeconds),
                    cancellationToken
                );
            requested++;
            // A candidate the venue refuses today is found again by tomorrow's sweep, rather than asked every pass.
            if (candidates.Contains(date))
                sweepState.Remove(market.Code, date);
            SessionResultsPage page;
            try
            {
                page = await source.Fetch(date, cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                // An unreadable page ends the pass: the next pass asks the same date again.
                logger.LogWarning(
                    exception,
                    "{Market} session results for {Date} unreadable; the date stays due",
                    market.Code,
                    date
                );
                await RecordCapture(
                    market,
                    source,
                    venue,
                    date,
                    DelayedTradeFetchOutcome.Unreadable,
                    null,
                    cancellationToken
                );
                return new SessionResultsRepairPass(
                    requested,
                    marked,
                    $"{date:yyyy-MM-dd} unreadable: {exception.Message}"
                );
            }
            var error = await RepairSession(
                market,
                source,
                venue,
                page,
                map,
                listingIds,
                localToday,
                withinHorizon: date >= first,
                cancellationToken
            );
            if (error != null)
                return new SessionResultsRepairPass(requested, marked, error);
            marked++;
        }
        return new SessionResultsRepairPass(requested, marked, null);
    }

    // The dates in the horizon no marker covers yet, oldest first, at most a pass's worth.
    private async Task<List<DateOnly>> DueDates(
        EquityMarket market,
        DateOnly first,
        DateOnly last,
        DelayedTradeScraperOptions settings,
        CancellationToken cancellationToken
    )
    {
        if (last < first)
            return [];
        using var scope = scopeFactory.CreateScope();
        var markedDates = await scope
            .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
            .GetByScope(DelayedTradeDataset.SessionResultsRepair, market.Code)
            .Where(row => row.PartitionDate >= first && row.PartitionDate <= last)
            .Select(row => row.PartitionDate)
            .ToListAsync(cancellationToken);
        var markedSet = markedDates.ToHashSet();
        var due = new List<DateOnly>();
        for (
            var date = first;
            date <= last && due.Count < settings.SessionResultsSessionsPerPass;
            date = date.AddDays(1)
        )
            if (!markedSet.Contains(date))
                due.Add(date);
        return due;
    }

    // Once a local day: every settled date on which the market's listings hold bars and none with volume. The query
    // projects dates only, filtered by listing id and date, so it walks the (listing, date) index without loading
    // a row. A date marked as no session loses its placeholders here; one never asked, outside the horizon (which asks
    // its own), is left for the passes to ask.
    private async Task SweepClosedDates(
        EquityMarket market,
        IReadOnlyCollection<Guid> listingIds,
        DateOnly localToday,
        DateOnly first,
        DateOnly last,
        CancellationToken cancellationToken
    )
    {
        List<DateOnly> closed;
        Dictionary<DateOnly, int> markers;
        using (var scope = scopeFactory.CreateScope())
        {
            closed = await scope
                .ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>()
                .GetAllSeries()
                .Where(price => listingIds.Contains(price.EquityListingId) && price.Date <= last)
                .GroupBy(price => price.Date)
                .Where(group => group.Max(price => price.Volume) == 0)
                .Select(group => group.Key)
                .ToListAsync(cancellationToken);
            markers = await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .GetByScope(DelayedTradeDataset.SessionResultsRepair, market.Code)
                .Where(row => row.PartitionDate <= last)
                .Select(row => new { row.PartitionDate, row.IsinCount })
                .ToDictionaryAsync(
                    row => row.PartitionDate,
                    row => row.IsinCount,
                    cancellationToken
                );
        }

        var removed = 0;
        var cleared = 0;
        var pending = new List<DateOnly>();
        foreach (var date in closed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (markers.TryGetValue(date, out var isinCount))
            {
                if (!DelayedTradeDataset.IsNoSessionMarker(isinCount))
                    continue;
                var count = await RemovePlaceholders(listingIds, date, cancellationToken);
                removed += count;
                if (count > 0)
                    cleared++;
            }
            else if (date < first)
                pending.Add(date);
        }
        sweepState.Record(market.Code, localToday, pending);
        logger.LogInformation(
            "{Market} closed-date sweep: {Closed} dates with only zero-volume bars, {Removed} placeholder bars removed on {Cleared} dates without a session, {Pending} dates to ask",
            market.Code,
            closed.Count,
            removed,
            cleared,
            pending.Count
        );
    }

    // The sweep's dates still unmarked, newest first, as many as the pass has room for after the horizon's.
    private async Task<List<DateOnly>> DueCandidates(
        EquityMarket market,
        int room,
        CancellationToken cancellationToken
    )
    {
        if (room <= 0)
            return [];
        var pending = sweepState.Pending(market.Code);
        if (pending.Count == 0)
            return [];
        var oldest = pending[^1];
        using var scope = scopeFactory.CreateScope();
        var markedDates = (
            await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .GetByScope(DelayedTradeDataset.SessionResultsRepair, market.Code)
                .Where(row => row.PartitionDate >= oldest)
                .Select(row => row.PartitionDate)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var candidates = new List<DateOnly>();
        foreach (var date in pending)
        {
            if (markedDates.Contains(date))
                sweepState.Remove(market.Code, date);
            else if (candidates.Count < room)
                candidates.Add(date);
        }
        return candidates;
    }

    // The feed's zero-volume bars of the market's listings on a date the venue held no session; a bar with volume
    // and a venue-owned bar stay.
    private async Task<int> RemovePlaceholders(
        IReadOnlyCollection<Guid> listingIds,
        DateOnly date,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var placeholders = await prices
            .GetAllSeries()
            .Where(price =>
                listingIds.Contains(price.EquityListingId)
                && price.Date == date
                && price.Volume == 0
            )
            .TickerOwned()
            .ToListAsync(cancellationToken);
        if (placeholders.Count == 0)
            return 0;
        prices.Delete(placeholders);
        await prices.SaveChanges();
        return placeholders.Count;
    }

    // Returns why the session stays unmarked, or null once it is marked.
    private async Task<string> RepairSession(
        EquityMarket market,
        ISessionResultsSource source,
        string venue,
        SessionResultsPage page,
        DelayedTradeListingMap map,
        IReadOnlyCollection<Guid> listingIds,
        DateOnly localToday,
        bool withinHorizon,
        CancellationToken cancellationToken
    )
    {
        var partition = new DelayedTradeImportPartition
        {
            Dataset = DelayedTradeDataset.SessionResultsRepair,
            ScopeKey = market.Code,
            PartitionDate = page.SessionDate,
            SourceUrl = page.SourceUrl.TruncateToFit(500),
            TermsUrl = source.TermsUrl.TruncateToFit(500),
            FileSha256 = page.Sha256,
            FileBytes = page.Bytes,
            IsinCount = page.Rows.Count,
        };
        await RecordCapture(
            market,
            source,
            venue,
            page.SessionDate,
            page.HasSession ? DelayedTradeFetchOutcome.Served : DelayedTradeFetchOutcome.NoSession,
            page,
            cancellationToken
        );
        if (!page.HasSession)
        {
            // Removed before the marker is written, so a failed removal leaves the date due.
            var removed = await RemovePlaceholders(listingIds, page.SessionDate, cancellationToken);
            await Mark(partition, cancellationToken);
            logger.LogInformation(
                "{Market} session results {Date}: no session, {Removed} placeholder bars removed",
                market.Code,
                page.SessionDate,
                removed
            );
            return null;
        }

        // A line listed twice in one table is refused rather than guessed, as a doubly claimed listing is.
        var listedTwice = page
            .Rows.GroupBy(row => row.Isin, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var traded = 0;
        var kept = 0;
        var unchanged = 0;
        var failures = 0;
        foreach (var row in page.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!row.Traded)
                continue;
            traded++;
            if (listedTwice.Contains(row.Isin) || map.IsAmbiguous(row.Isin, venue))
            {
                partition.AmbiguousCount++;
                continue;
            }
            if (!map.TryResolve(row.Isin, venue, out var listing))
            {
                partition.UnmatchedCount++;
                continue;
            }
            if (
                !EquityQuotationUnits.Matches(
                    row.Currency,
                    listing.TradingCurrency,
                    listing.QuoteUnitMultiplier
                )
            )
            {
                partition.CurrencyMismatchCount++;
                continue;
            }
            partition.MatchedCount++;
            try
            {
                var outcome = await barWriter.Repair(
                    listing,
                    row,
                    venue,
                    page.SessionDate,
                    localToday,
                    cancellationToken
                );
                if (outcome == DelayedTradeBarOutcome.KeptFeedBar)
                    kept++;
                else if (outcome == DelayedTradeBarOutcome.Unchanged)
                    unchanged++;
                else
                    DelayedTradeImportService.Count(partition, outcome);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                failures++;
                logger.LogWarning(
                    exception,
                    "{Market} session results {Date}: repair failed for {Isin}",
                    market.Code,
                    page.SessionDate,
                    row.Isin
                );
            }
        }

        if (failures > 0)
        {
            logger.LogWarning(
                "{Market} session results {Date}: {Failures} writes failed; the date stays due",
                market.Code,
                page.SessionDate,
                failures
            );
            return $"{page.SessionDate:yyyy-MM-dd}: {failures} writes failed";
        }
        // A recent session that traded and matched nothing is a broken map or a changed table, never a repaired
        // session. An older closed date is asked because the market's listings hold no traded bar on it, so a table
        // none of them traded in is its ordinary answer: it is marked, or the sweep would ask it again every day.
        if (withinHorizon && traded > 0 && partition.MatchedCount == 0)
        {
            logger.LogWarning(
                "{Market} session results {Date}: {Traded} traded lines and none matched a verified listing; the date stays due",
                market.Code,
                page.SessionDate,
                traded
            );
            return $"{page.SessionDate:yyyy-MM-dd}: no traded line matched a verified listing";
        }

        await Mark(partition, cancellationToken);
        var refused =
            partition.BarsSkippedBasis
            + partition.BarsSkippedIdentity
            + partition.BarsSkippedInvalid
            + partition.BarsUnsettled;
        logger.Log(
            refused > 0 ? LogLevel.Warning : LogLevel.Information,
            "{Market} session results {Date}: {Rows} lines, {Traded} traded, {Matched} matched, {Inserted} inserted, {Replaced} replaced feed bars, {Rederived} re-derived, {Kept} feed bars kept, {Unchanged} unchanged, {Basis} basis skips, {Identity} identity skips, {Invalid} invalid, {Unsettled} unsettled, {Unmatched} unmatched, {Ambiguous} ambiguous, {CurrencyMismatch} in another unit",
            market.Code,
            page.SessionDate,
            page.Rows.Count,
            traded,
            partition.MatchedCount,
            partition.BarsInserted,
            partition.BarsOverwroteFeedBar,
            partition.BarsRederived,
            kept,
            unchanged,
            partition.BarsSkippedBasis,
            partition.BarsSkippedIdentity,
            partition.BarsSkippedInvalid,
            partition.BarsUnsettled,
            partition.UnmatchedCount,
            partition.AmbiguousCount,
            partition.CurrencyMismatchCount
        );
        return null;
    }

    // The map the venue's lines resolve through, and the ids of every verified listing it is built from: the bars
    // a no-session date and the closed-date sweep look at.
    private async Task<(
        DelayedTradeListingMap Map,
        IReadOnlyCollection<Guid> ListingIds
    )> LoadListings(EquityMarket market, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var listings = await scope
            .ServiceProvider.GetRequiredService<LatestDelayedTradeRepository>()
            .GetVerifiedListings(market.MarketIdentifierCodes)
            .ToListAsync(cancellationToken);
        return (
            DelayedTradeListingMap.Build(listings),
            listings.Select(listing => listing.EquityListingId).Distinct().ToList()
        );
    }

    private async Task Mark(
        DelayedTradeImportPartition partition,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        partition.ImportedAt = DateTime.UtcNow;
        repository.Add(partition);
        await repository.SaveChanges();
    }

    private async Task RecordCapture(
        EquityMarket market,
        ISessionResultsSource source,
        string venue,
        DateOnly sessionDate,
        DelayedTradeFetchOutcome outcome,
        SessionResultsPage page,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = scopeFactory.CreateScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        captures.Add(
            new DelayedTradeFileCapture
            {
                SourceKey = source.SourceKey,
                LocationCode = venue,
                MarketCode = market.Code,
                Window = DelayedTradeWindow.PreviousSession,
                Outcome = outcome,
                SourceUrl = (page?.SourceUrl ?? source.SourceUrl(sessionDate)).TruncateToFit(500),
                TermsUrl = source.TermsUrl.TruncateToFit(500),
                Sha256 = page?.Sha256,
                Bytes = page?.Bytes ?? 0,
                Rows = page?.Rows.Count ?? 0,
                SessionDate = sessionDate,
                FetchedAtUtc = page?.FetchedAtUtc ?? DateTime.UtcNow,
            }
        );
        await captures.SaveChanges();
    }
}
