using System.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// One short transaction per bar: lock the issuer row, revalidate the listing, then insert the session's row in the
// shared price store, re-derive the venue's own, or fill a feed row that holds no trade. Prices stay in the listing's
// quotation unit, as the daily price feed stores them.
[Service]
public class DelayedTradeBarWriter(
    IServiceScopeFactory scopeFactory,
    ILogger<DelayedTradeBarWriter> logger
)
{
    public async Task<DelayedTradeBarOutcome> Write(
        DelayedTradeListingReference target,
        DelayedTradeSessionBar bar,
        string currencyToken,
        DateOnly localToday,
        CancellationToken cancellationToken,
        ProvisionalBarSettle provisional = null
    )
    {
        if (
            !bar.HasBar
            || !DailyBarGuards.IsValidCandle(
                bar.Open.Value,
                bar.High.Value,
                bar.Low.Value,
                bar.Close.Value,
                bar.Volume
            )
        )
            return DelayedTradeBarOutcome.SkippedInvalid;
        if (!DailyBarGuards.IsSettledDailyBar(bar.SessionDate, localToday))
            return DelayedTradeBarOutcome.Unsettled;

        using var scope = scopeFactory.CreateScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await prices.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var issuer = await issuers.GetForUpdate(target.EquityIssuerId, cancellationToken);
        var listing = Revalidate(issuer, target, bar, currencyToken);
        if (listing == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.SkippedIdentity;
        }

        var stored = await prices
            .GetByListing(listing.Id)
            .SingleOrDefaultAsync(price => price.Date == bar.SessionDate, cancellationToken);
        var sourceKey = VenuePriceSource.Key(listing.MarketIdentifierCode, target.Isin);
        DelayedTradeBarOutcome outcome;
        if (stored == null)
        {
            prices.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = listing.Id,
                    SourceTicker = sourceKey,
                    Date = bar.SessionDate,
                    Open = bar.Open.Value,
                    High = bar.High.Value,
                    Low = bar.Low.Value,
                    Close = bar.Close.Value,
                    AdjustedClose = bar.Close.Value,
                    Volume = bar.Volume,
                }
            );
            outcome = DelayedTradeBarOutcome.Inserted;
        }
        else if (VenuePriceSource.IsVenueOwned(stored))
        {
            var record =
                provisional is { } settle && settle.PriceIds.Contains(stored.Id)
                    ? await ProvisionalRecord(
                        scope.ServiceProvider,
                        settle.MarketCode,
                        stored,
                        cancellationToken
                    )
                    : null;
            var ownsAdjustment =
                record != null && ProvisionalBarRecord.OwnsAdjustment(record, stored);
            if (IsSameBar(stored, bar))
            {
                if (record != null)
                {
                    ProvisionalBarRecord.Confirm(record, stored, ownsAdjustment);
                    await prices.SaveChanges();
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                    await transaction.RollbackAsync(cancellationToken);
                return DelayedTradeBarOutcome.Unchanged;
            }
            if (record != null)
            {
                // The adjusted close of a provisional bar was scaled from its neighbours, so the factor is kept, not the price.
                var adjustedClose = Scaled(bar.Close.Value, stored);
                Overwrite(stored, bar, sourceKey);
                stored.AdjustedClose = adjustedClose;
                ProvisionalBarRecord.Confirm(record, stored, ownsAdjustment);
            }
            else
                Overwrite(stored, bar, sourceKey);
            outcome = DelayedTradeBarOutcome.Rederived;
        }
        // The last trade here is not the closing price a feed bar states, so a session the feed holds as traded keeps its bar.
        // The prints fill what it lacks: no row, a placeholder without volume, or prices no session can have.
        else if (IsTradedFeedBar(stored))
        {
            await transaction.RollbackAsync(cancellationToken);
            return MeetsTheDayOf(stored, bar)
                ? DelayedTradeBarOutcome.KeptFeedBar
                : DelayedTradeBarOutcome.SkippedBasis;
        }
        else
        {
            // A price-feed bar on another split basis belongs to the reconcile; the venue never restates it.
            if (!DailyBarGuards.IsSameSplitBasis(stored.Close, bar.Close.Value))
            {
                await transaction.RollbackAsync(cancellationToken);
                return DelayedTradeBarOutcome.SkippedBasis;
            }
            logger.LogInformation(
                "Venue bar replaces the feed bar for {Listing} on {Date}: venue volume {VenueVolume}, feed volume {FeedVolume}",
                sourceKey,
                bar.SessionDate,
                bar.Volume,
                stored.Volume
            );
            Overwrite(stored, bar, sourceKey);
            outcome = DelayedTradeBarOutcome.OverwroteFeedBar;
        }

        try
        {
            await prices.SaveChanges();
        }
        catch (DbUpdateException exception) when (outcome == DelayedTradeBarOutcome.Inserted)
        {
            // The feed inserted the same session between our read and our write; the next re-derivation overwrites it.
            logger.LogWarning(
                exception,
                "Venue bar for {Listing} on {Date} lost an insert race; left to the next re-derivation",
                sourceKey,
                bar.SessionDate
            );
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.Unchanged;
        }
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    // Fills the missing daily bar of a session the venue's file never settled from the listing's own complete reading
    // of that session. It only ever inserts: any stored bar is kept. The row is keyed as the venue's own, so a later
    // settle of the session overwrites it, its volume included. A series holding feed rows is written only where their
    // basis is proven to be the session's (ProvisionalAdjustedClose).
    public async Task<DelayedTradeBarOutcome> InsertProvisional(
        DelayedTradeListingReference target,
        LatestDelayedTrade reading,
        DateOnly localToday,
        CancellationToken cancellationToken
    )
    {
        if (
            reading.Volume <= 0
            || !DailyBarGuards.IsValidCandle(
                reading.SessionOpen,
                reading.SessionHigh,
                reading.SessionLow,
                reading.LastPrice,
                reading.Volume
            )
        )
            return DelayedTradeBarOutcome.SkippedInvalid;
        if (!DailyBarGuards.IsSettledDailyBar(reading.SessionDate, localToday))
            return DelayedTradeBarOutcome.Unsettled;

        using var scope = scopeFactory.CreateScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await prices.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var issuer = await issuers.GetForUpdate(target.EquityIssuerId, cancellationToken);
        var listing = Revalidate(issuer, target, reading.Mic, reading.Isin, reading.Currency);
        if (listing == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.SkippedIdentity;
        }
        var series = prices.GetByListing(listing.Id);
        if (await series.AnyAsync(price => price.Date == reading.SessionDate, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.Unchanged;
        }
        var adjustedClose = await HasCorporateActionSince(
            scope.ServiceProvider,
            issuer.Id,
            reading.SessionDate,
            localToday,
            cancellationToken
        )
            ? null
            : await ProvisionalAdjustedClose(series, reading, cancellationToken);
        if (adjustedClose == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.SkippedBasis;
        }
        var price = new EquityDailyStockPrice
        {
            EquityListingId = listing.Id,
            SourceTicker = VenuePriceSource.Key(listing.MarketIdentifierCode, target.Isin),
            Date = reading.SessionDate,
            Open = reading.SessionOpen,
            High = reading.SessionHigh,
            Low = reading.SessionLow,
            Close = reading.LastPrice,
            AdjustedClose = adjustedClose.Value,
            Volume = reading.Volume,
        };
        prices.Add(price);
        scope
            .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
            .Add(ProvisionalBarRecord.Of(reading, price));
        await prices.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return DelayedTradeBarOutcome.Inserted;
    }

    // Settles what becomes of a provisional bar once a file of its session is settled. A row another writer took over,
    // rekeyed, replaced or restated is only let go of. One still ours is withdrawn when the file proves it absent, unless
    // its adjusted close was changed elsewhere, and loses its confirmation when the file proves nothing about it.
    // Returns whether it was withdrawn.
    public async Task<bool> ResolveProvisional(
        DelayedTradeImportPartition unresolved,
        Func<EquityDailyStockPrice, ProvisionalBarVerdict> judge,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await prices.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var priceId = ProvisionalBarRecord.PriceId(unresolved);
        var issuerId = await prices
            .GetAllSeries()
            .Where(price => price.Id == priceId)
            .Select(price => (Guid?)price.Listing.Security.EquityIssuerId)
            .SingleOrDefaultAsync(cancellationToken);
        if (issuerId is { } id)
            await scope
                .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
                .GetForUpdate(id, cancellationToken);
        // The feed writes without the issuer's lock, so the row itself is held while its ownership is judged.
        var stored = await prices.GetForUpdate(priceId, cancellationToken);
        var record = await partitions.GetMarker(
            unresolved.Dataset,
            unresolved.PartitionDate,
            unresolved.ScopeKey,
            cancellationToken
        );
        if (record == null)
            return false;
        var owned = stored != null && ProvisionalBarRecord.Owns(record, stored);
        var verdict = owned ? judge(stored) : ProvisionalBarVerdict.Unproven;
        if (verdict == ProvisionalBarVerdict.Priced)
            return false;
        var withdrawn =
            verdict == ProvisionalBarVerdict.Absent
            && ProvisionalBarRecord.OwnsAdjustment(record, stored);
        if (withdrawn)
            prices.Delete(stored);
        if (owned && verdict == ProvisionalBarVerdict.Unproven)
            record.MatchedCount = 0;
        else
            partitions.Delete(record);
        await prices.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        if (withdrawn)
            logger.LogWarning(
                "Provisional daily bar of {Listing} on {Date} is withdrawn: the session's own file states no price for it",
                stored.SourceTicker,
                stored.Date
            );
        return withdrawn;
    }

    // The bar's record while the bar is still as the record left it; one another writer restated is an ordinary bar.
    private static async Task<DelayedTradeImportPartition> ProvisionalRecord(
        IServiceProvider services,
        string marketCode,
        EquityDailyStockPrice stored,
        CancellationToken cancellationToken
    )
    {
        var record = await services
            .GetRequiredService<DelayedTradeImportPartitionRepository>()
            .GetMarker(
                DelayedTradeDataset.ProvisionalBar,
                stored.Date,
                DelayedTradeDataset.ProvisionalBarScope(marketCode, stored.Id),
                cancellationToken
            );
        return record != null && ProvisionalBarRecord.Owns(record, stored) ? record : null;
    }

    // A split from the session's own day on, or a dividend after it, may have restated the stored series since the
    // reading was taken. Any listing of the issuer counts, as sources attribute an action to different ones.
    private static async Task<bool> HasCorporateActionSince(
        IServiceProvider services,
        Guid issuerId,
        DateOnly sessionDate,
        DateOnly localToday,
        CancellationToken cancellationToken
    ) =>
        await services
            .GetRequiredService<StockSplitRepository>()
            .GetEffectiveByStock(issuerId, localToday)
            .AnyAsync(split => split.EffectiveDate >= sessionDate, cancellationToken)
        || await services
            .GetRequiredService<CashDividendRepository>()
            .GetByStock(issuerId)
            .AnyAsync(
                dividend => dividend.ExDate > sessionDate && dividend.ExDate <= localToday,
                cancellationToken
            );

    // The adjusted close a session's bar takes between its stored neighbours, or null when their basis is not proven to
    // be its own. A series only the venue wrote is unadjusted. Otherwise each neighbour's close (a placeholder carries
    // the close before it, on the feed's basis) must lie closer to the session's prices than a sizable split moves
    // them, and both neighbours must carry one adjustment factor; with no later bar to confirm it, only an unadjusted
    // series is certain.
    private static async Task<decimal?> ProvisionalAdjustedClose(
        IQueryable<EquityDailyStockPrice> series,
        LatestDelayedTrade reading,
        CancellationToken cancellationToken
    )
    {
        if (!await series.TickerOwned().AnyAsync(cancellationToken))
            return reading.LastPrice;
        var priced = series.Where(price => price.Close > 0);
        var earlier = await priced
            .Where(price => price.Date < reading.SessionDate)
            .OrderByDescending(price => price.Date)
            .FirstOrDefaultAsync(cancellationToken);
        var later = await priced
            .Where(price => price.Date > reading.SessionDate)
            .OrderBy(price => price.Date)
            .FirstOrDefaultAsync(cancellationToken);
        if (earlier == null || !IsNear(earlier) || (later != null && !IsNear(later)))
            return null;
        if (later == null)
            return earlier.AdjustedClose == earlier.Close ? reading.LastPrice : null;
        var before = Scaled(reading.LastPrice, earlier);
        var after = Scaled(reading.LastPrice, later);
        // Both factors come from closes stored to four decimals, so they agree only to that rounding.
        var rounding = 0.0001m * (1m + reading.LastPrice * (1m / earlier.Close + 1m / later.Close));
        return Math.Abs(before - after) <= rounding ? after : null;

        bool IsNear(EquityDailyStockPrice neighbour) =>
            neighbour.AdjustedClose > 0
            && reading.SessionLow
                < neighbour.Close * (1m + SplitEvents.MinimumCrossSourceRatioShift)
            && reading.SessionHigh * (1m + SplitEvents.MinimumCrossSourceRatioShift)
                > neighbour.Close;
    }

    // The locked graph must still carry exactly the listing the print was matched to.
    internal static EquityListing Revalidate(
        EquityIssuer issuer,
        DelayedTradeListingReference target,
        DelayedTradeSessionBar bar,
        string currencyToken
    ) => Revalidate(issuer, target, bar.Venue, bar.Isin, currencyToken);

    internal static EquityListing Revalidate(
        EquityIssuer issuer,
        DelayedTradeListingReference target,
        string venue,
        string isin,
        string currencyToken
    )
    {
        if (issuer == null)
            return null;
        var claims = issuer
            .Securities.SelectMany(security =>
                security.Listings.Select(listing => (Security: security, Listing: listing))
            )
            .Where(pair =>
                pair.Listing.Active
                && pair.Listing.MarketIdentifierCode == venue
                && pair.Security.Isin == isin
            )
            .ToList();
        if (claims.Count != 1)
            return null;
        var listing = claims[0].Listing;
        if (
            listing.Id != target.EquityListingId
            || listing.IdentityState != EquityIdentityState.Verified
            || !EquityQuotationUnits.Matches(
                currencyToken,
                listing.TradingCurrency,
                listing.QuoteUnitMultiplier
            )
        )
            return null;
        return listing;
    }

    private static bool IsTradedFeedBar(EquityDailyStockPrice stored) =>
        stored.Volume > 0
        && (
            stored.Open is { } open
                ? DailyBarGuards.IsValidPublishedCandle(
                    open,
                    stored.High,
                    stored.Low,
                    stored.Close,
                    stored.Volume
                )
                : DailyBarGuards.IsValidStoredWithheldOpenBar(
                    stored.High,
                    stored.Low,
                    stored.Close,
                    stored.Volume
                )
        );

    // Whether the prints and the feed's bar can be one session on one basis. A last trade and a published close can lie further
    // apart than two closes on one basis do, so it is the prices of the day that have to meet, not the two closes.
    private static bool MeetsTheDayOf(EquityDailyStockPrice stored, DelayedTradeSessionBar bar)
    {
        if (bar.High is not { } high || bar.Low is not { } low)
            return false;
        var lowest = Math.Min(stored.Low, stored.Close);
        var highest = Math.Max(stored.High, stored.Close);
        return high >= lowest && low <= highest
            || DailyBarGuards.IsSameSplitBasis(high, lowest)
            || DailyBarGuards.IsSameSplitBasis(low, highest);
    }

    private static bool IsSameBar(EquityDailyStockPrice stored, DelayedTradeSessionBar bar) =>
        stored.Open == bar.Open
        && stored.High == bar.High
        && stored.Low == bar.Low
        && stored.Close == bar.Close
        && stored.Volume == bar.Volume;

    // The adjusted close follows the close only while the row was unadjusted; a rebased figure is the feed's to keep.
    private static void Overwrite(
        EquityDailyStockPrice stored,
        DelayedTradeSessionBar bar,
        string sourceKey
    )
    {
        if (bar is not { Open: { } open, High: { } high, Low: { } low, Close: { } close })
            throw new InvalidOperationException("A session bar without prices is never written.");
        var unadjusted = stored.AdjustedClose == stored.Close;
        Overwrite(
            stored,
            open,
            high,
            low,
            close,
            unadjusted ? close : stored.AdjustedClose,
            bar.Volume,
            sourceKey
        );
    }

    private static void Overwrite(
        EquityDailyStockPrice stored,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        decimal adjustedClose,
        long volume,
        string sourceKey
    )
    {
        stored.Open = open;
        stored.High = high;
        stored.Low = low;
        stored.Close = close;
        stored.AdjustedClose = adjustedClose;
        stored.Volume = volume;
        stored.SourceTicker = sourceKey;
    }

    // Repairs the daily price feed's bar of one session from the venue's own session results. The feed stays the
    // series' source: only a session it lacks, a zero-volume placeholder or a quartet flattened to one price while
    // the venue's is not is replaced, and the written bar is venue-owned; a healthy feed bar is kept whatever its
    // small differences. The venue never restates an old session after a split, so a series holding feed rows is
    // written only once the session's reference price (close / (1 + change / 100)) is on the basis of the nearest
    // earlier stored traded close; a placeholder's carried close is that close. A series the venue owns needs no proof.
    public async Task<DelayedTradeBarOutcome> Repair(
        DelayedTradeListingReference target,
        SessionResultRow row,
        string venue,
        DateOnly sessionDate,
        DateOnly localToday,
        CancellationToken cancellationToken
    )
    {
        if (
            !row.Traded
            || !DailyBarGuards.IsValidCandle(row.Open, row.High, row.Low, row.Close, row.Volume)
        )
            return DelayedTradeBarOutcome.SkippedInvalid;
        if (!DailyBarGuards.IsSettledDailyBar(sessionDate, localToday))
            return DelayedTradeBarOutcome.Unsettled;

        using var scope = scopeFactory.CreateScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await prices.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var issuer = await issuers.GetForUpdate(target.EquityIssuerId, cancellationToken);
        var listing = Revalidate(issuer, target, venue, row.Isin, row.Currency);
        if (listing == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.SkippedIdentity;
        }

        var series = prices.GetByListing(listing.Id);
        var stored = await series.SingleOrDefaultAsync(
            price => price.Date == sessionDate,
            cancellationToken
        );
        var venueOwned = stored != null && VenuePriceSource.IsVenueOwned(stored);
        if (stored != null && !venueOwned && !IsDamagedFeedBar(stored, row))
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.KeptFeedBar;
        }
        if (venueOwned && IsSameBar(stored, row))
        {
            await transaction.RollbackAsync(cancellationToken);
            return DelayedTradeBarOutcome.Unchanged;
        }

        var sourceKey = VenuePriceSource.Key(listing.MarketIdentifierCode, target.Isin);
        EquityDailyStockPrice earlier = null;
        if (await series.TickerOwned().AnyAsync(cancellationToken))
        {
            var anchor = await series
                .Where(price => price.Date < sessionDate && price.Volume > 0)
                .OrderByDescending(price => price.Date)
                .FirstOrDefaultAsync(cancellationToken);
            if (
                anchor == null
                || row.ReferencePrice is not { } reference
                || !DailyBarGuards.IsSameSplitBasis(anchor.Close, reference)
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                logger.LogDebug(
                    "Session results for {Listing} on {Date} not on the stored basis: reference {Reference}, stored close {Anchor}",
                    sourceKey,
                    sessionDate,
                    row.ReferencePrice,
                    anchor?.Close
                );
                return DelayedTradeBarOutcome.SkippedBasis;
            }
            earlier = await series
                .Where(price => price.Date < sessionDate && price.Close > 0)
                .OrderByDescending(price => price.Date)
                .FirstAsync(cancellationToken);
        }

        DelayedTradeBarOutcome outcome;
        if (stored == null)
        {
            prices.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = listing.Id,
                    SourceTicker = sourceKey,
                    Date = sessionDate,
                    Open = row.Open,
                    High = row.High,
                    Low = row.Low,
                    Close = row.Close,
                    AdjustedClose = earlier == null ? row.Close : Scaled(row.Close, earlier),
                    Volume = row.Volume,
                }
            );
            outcome = DelayedTradeBarOutcome.Inserted;
        }
        else if (venueOwned)
        {
            Overwrite(
                stored,
                row.Open,
                row.High,
                row.Low,
                row.Close,
                stored.AdjustedClose == stored.Close ? row.Close : stored.AdjustedClose,
                row.Volume,
                sourceKey
            );
            outcome = DelayedTradeBarOutcome.Rederived;
        }
        else
        {
            logger.LogInformation(
                "Session results replace the feed bar for {Listing} on {Date}: close {FeedClose} to {VenueClose}, volume {FeedVolume} to {VenueVolume}",
                sourceKey,
                sessionDate,
                stored.Close,
                row.Close,
                stored.Volume,
                row.Volume
            );
            // The replaced row keeps its own adjustment factor; while it was unadjusted that is the plain close.
            Overwrite(
                stored,
                row.Open,
                row.High,
                row.Low,
                row.Close,
                Scaled(row.Close, stored),
                row.Volume,
                sourceKey
            );
            outcome = DelayedTradeBarOutcome.OverwroteFeedBar;
        }

        // A feed insert racing ours throws on the unique index; the session then stays unmarked and is compared again.
        await prices.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    // Writes a retired line's whole history from the venue's archive as the series the venue owns: every traded session
    // up to the line's delisting is a venue-owned bar, its adjusted close on the basis of the line's last session
    // (RetiredLineAdjustment). A session without trades is no bar, and no bar is written after DelistedOn. A series
    // holding any daily price feed bar is left as it is, since the feed's basis is its own. One transaction under the
    // issuer's lock, so a history is stored whole or not at all, and a rerun of the same page changes nothing.
    public async Task<RetiredHistoryWrite> WriteRetiredHistory(
        DelayedTradeListingReference target,
        IReadOnlyList<InstrumentSessionRow> rows,
        DateOnly localToday,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await prices.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var issuer = await issuers.GetForUpdate(target.EquityIssuerId, cancellationToken);
        var listing = RetiredLine(issuer, target);
        var currencies = rows.Select(row => row.Result.Currency).Distinct().ToList();
        if (
            listing is not { DelistedOn: { } delistedOn }
            || currencies.Any(currency =>
                !EquityQuotationUnits.Matches(
                    currency,
                    listing.TradingCurrency,
                    listing.QuoteUnitMultiplier
                )
            )
        )
        {
            await transaction.RollbackAsync(cancellationToken);
            return RetiredHistoryWrite.Refused;
        }

        var stored = await prices.GetByListing(listing.Id).ToListAsync(cancellationToken);
        if (stored.Any(price => !VenuePriceSource.IsVenueOwned(price)))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new RetiredHistoryWrite(0, 0, 0, 0, 0, false, true);
        }
        var byDate = stored.ToDictionary(price => price.Date);
        var (adjusted, events) = RetiredLineAdjustment.Read(rows);
        var sourceKey = VenuePriceSource.Key(listing.MarketIdentifierCode, target.Isin);
        int inserted = 0,
            rederived = 0,
            unchanged = 0,
            invalid = 0;
        foreach (var (date, row) in rows.Where(row => row.Result.Traded))
        {
            var due = date <= delistedOn && DailyBarGuards.IsSettledDailyBar(date, localToday);
            if (
                !due
                || !DailyBarGuards.IsValidCandle(row.Open, row.High, row.Low, row.Close, row.Volume)
            )
            {
                invalid++;
                continue;
            }
            var adjustedClose = adjusted[date];
            if (!byDate.TryGetValue(date, out var bar))
            {
                prices.Add(
                    new EquityDailyStockPrice
                    {
                        EquityListingId = listing.Id,
                        SourceTicker = sourceKey,
                        Date = date,
                        Open = row.Open,
                        High = row.High,
                        Low = row.Low,
                        Close = row.Close,
                        AdjustedClose = adjustedClose,
                        Volume = row.Volume,
                    }
                );
                inserted++;
            }
            else if (IsSameBar(bar, row) && bar.AdjustedClose == adjustedClose)
                unchanged++;
            else
            {
                Overwrite(
                    bar,
                    row.Open,
                    row.High,
                    row.Low,
                    row.Close,
                    adjustedClose,
                    row.Volume,
                    sourceKey
                );
                rederived++;
            }
        }
        await prices.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return new RetiredHistoryWrite(
            inserted,
            rederived,
            unchanged,
            invalid,
            events.Count,
            false,
            false
        );
    }

    // The locked graph must still carry exactly the withdrawn, verified, delisted line of the ISIN on the venue the
    // history was matched to.
    internal static EquityListing RetiredLine(
        EquityIssuer issuer,
        DelayedTradeListingReference target
    )
    {
        var claims = issuer
            ?.Securities.Where(security => security.Isin == target.Isin)
            .SelectMany(security => security.Listings)
            .Where(listing => listing.MarketIdentifierCode == target.MarketIdentifierCode)
            .Where(listing => listing.DelistedOn != null)
            .ToList();
        if (claims is not [var listing])
            return null;
        var matches =
            listing.Id == target.EquityListingId
            && !listing.Active
            && listing.IdentityState == EquityIdentityState.Verified;
        return matches ? listing : null;
    }

    // A zero-volume bar is a placeholder the feed carried from the previous close; a traded bar whose open, high, low
    // and close are one price is a flattened one, unless the venue's session really traded at that single price. A bar
    // without its open was stated with another price there, so it was never flattened.
    internal static bool IsDamagedFeedBar(EquityDailyStockPrice stored, SessionResultRow row)
    {
        if (stored.Volume == 0)
            return true;
        var flat =
            stored.Open == stored.High && stored.High == stored.Low && stored.Low == stored.Close;
        var venueFlatAtStored =
            row.Open == stored.Close
            && row.High == stored.Close
            && row.Low == stored.Close
            && row.Close == stored.Close;
        return flat && !venueFlatAtStored;
    }

    private static decimal Scaled(decimal close, EquityDailyStockPrice factorOf) =>
        factorOf.Close <= 0 || factorOf.AdjustedClose == factorOf.Close
            ? close
            : Math.Round(
                close * factorOf.AdjustedClose / factorOf.Close,
                4,
                MidpointRounding.AwayFromZero
            );

    private static bool IsSameBar(EquityDailyStockPrice stored, SessionResultRow row) =>
        stored.Open == row.Open
        && stored.High == row.High
        && stored.Low == row.Low
        && stored.Close == row.Close
        && stored.Volume == row.Volume;
}
