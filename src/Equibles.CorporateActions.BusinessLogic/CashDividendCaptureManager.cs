using System.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.BusinessLogic;

// Captures exact listing payments; earlier issuer-only observations remain independent evidence.
// A U.S. listing without a recorded denomination adopts USD from an explicitly USD payment.
[Service]
public class CashDividendCaptureManager
{
    private readonly CashDividendRepository _dividendRepository;
    private readonly EquityIssuerRepository _stockRepository;

    public CashDividendCaptureManager(
        CashDividendRepository dividendRepository,
        EquityIssuerRepository stockRepository
    )
    {
        _dividendRepository = dividendRepository;
        _stockRepository = stockRepository;
    }

    public Task<int> Capture(
        Guid commonStockId,
        string listedTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken = default
    ) => CaptureListing(commonStockId, null, listedTicker, dividends, cancellationToken);

    public Task<int> CaptureForListing(
        Guid equityIssuerId,
        Guid equityListingId,
        string sourceTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken = default,
        EquityListingSourceBinding expectedSourceBinding = null
    ) =>
        CaptureListing(
            equityIssuerId,
            equityListingId,
            sourceTicker,
            dividends,
            cancellationToken,
            expectedSourceBinding: expectedSourceBinding
        );

    public Task<int> CaptureForHistoricalListing(
        Guid equityIssuerId,
        Guid equityListingId,
        string sourceTicker,
        DateOnly expectedDelistedOn,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken = default
    ) =>
        CaptureListing(
            equityIssuerId,
            equityListingId,
            sourceTicker,
            dividends,
            cancellationToken,
            expectedDelistedOn
        );

    // A listing the install's directory retired, read once more for its last dividends: matched by its id, whatever
    // delisting date the directory recorded (none, when the SEC directory dropped it).
    public Task<int> CaptureForRetiredListing(
        Guid equityIssuerId,
        Guid equityListingId,
        string sourceTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken = default
    ) =>
        CaptureListing(
            equityIssuerId,
            equityListingId,
            sourceTicker,
            dividends,
            cancellationToken,
            retired: true
        );

    private async Task<int> CaptureListing(
        Guid commonStockId,
        Guid? listingId,
        string listedTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken,
        DateOnly? expectedDelistedOn = null,
        EquityListingSourceBinding expectedSourceBinding = null,
        bool retired = false
    )
    {
        if (dividends == null || dividends.Count == 0)
            return 0;

        var combinedDividends = CombineSameDateDividends(dividends);
        if (combinedDividends.Count == 0)
            return 0;

        await using var transaction = await _dividendRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await _stockRepository.BeginDirectoryIdentityWrite(cancellationToken);
        EquityIssuer stock = await _stockRepository.GetForUpdate(commonStockId, cancellationToken);
        var requestedTicker = TickerNormalizer.NormalizeListed(listedTicker);
        var candidates =
            stock
                ?.Securities.SelectMany(security => security.Listings)
                .Where(listing =>
                    (
                        expectedDelistedOn.HasValue
                            ? !listing.Active && listing.DelistedOn == expectedDelistedOn
                            : listing.Active != retired
                    )
                    && listing.Ticker == requestedTicker
                    && (
                        listingId.HasValue
                            ? listing.Id == listingId.Value
                            : listing.MarketCountryCode == "US"
                    )
                )
                .Take(2)
                .ToList()
            ?? [];
        var listing = candidates.Count == 1 ? candidates[0] : null;
        if (
            listing == null
            || (!listingId.HasValue && listing.Id != stock.Presentation?.EquityListingId)
        )
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }

        if (
            expectedSourceBinding != null
            && (
                expectedSourceBinding.EquityListingId != listing.Id
                || expectedSourceBinding.EquityIssuerId != stock.Id
                || !await _stockRepository
                    .GetSecurities()
                    .SelectMany(security => security.Listings)
                    .ForVerifiedSource(expectedSourceBinding)
                    .AnyAsync(cancellationToken)
            )
        )
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }

        if (listing.TradingCurrency == null)
        {
            if (
                !AdoptsUsDollarDenomination(
                    listing,
                    listingId,
                    expectedDelistedOn,
                    combinedDividends
                )
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                return 0;
            }
            // Saved before the payments so the database denomination check sees it.
            listing.TradingCurrency = "USD";
            await _stockRepository.SaveChanges();
        }

        var existing = await _dividendRepository
            .GetByListing(listing.Id)
            .ToListAsync(cancellationToken);
        var changes = 0;

        foreach (var dividend in combinedDividends)
        {
            if (
                dividend.Currency != listing.TradingCurrency
                || expectedDelistedOn.HasValue && dividend.ExDate > expectedDelistedOn.Value
            )
                continue;
            var match = existing.SingleOrDefault(d => d.ExDate == dividend.ExDate);
            if (match == null && IsUndatedCopyOfDeclared(existing, dividend))
                continue;
            if (match == null)
            {
                _dividendRepository.Add(
                    new CashDividend
                    {
                        EquityIssuerId = stock.Id,
                        EquityListingId = listing.Id,
                        Currency = dividend.Currency,
                        ExDate = dividend.ExDate,
                        AmountPerShare = dividend.AmountPerShare,
                        RecordDate = dividend.RecordDate,
                        PaymentDate = dividend.PaymentDate,
                        Source = dividend.Source,
                        Kinds = dividend.Kinds,
                        ReturnOfCapitalPerShare = dividend.ReturnOfCapitalPerShare,
                    }
                );
                changes++;
            }
            else if (
                match.Currency == dividend.Currency
                && CanSupersede(match.Source, dividend.Source)
            )
            {
                var amountChanged = match.AmountPerShare != dividend.AmountPerShare;
                var sourceChanged = match.Source != dividend.Source;
                var datesChanged = ApplyDeclaredDates(match, dividend, replace: true);
                var kindsChanged = ApplyStatedKinds(
                    match,
                    dividend,
                    dividend.AmountPerShare,
                    amountChanged
                );
                if (!amountChanged && !sourceChanged)
                {
                    if (datesChanged || kindsChanged)
                        changes++;
                    continue;
                }

                if (amountChanged)
                {
                    match.AmountPerShare = dividend.AmountPerShare;
                    match.SupersededPriceExDate = null;
                    match.PriceAdjustmentAppliedAmountPerShare = null;
                    match.PriceAdjustmentAppliedTime = null;
                }

                // A provider that now states the payment, or a new amount, may be served on the next
                // full fetch, so an earlier unserved verdict no longer holds.
                match.PriceAdjustmentUnservedTime = null;
                match.Source = dividend.Source;
                changes++;
            }
            else if (match.Currency == dividend.Currency)
            {
                var datesFilled = ApplyDeclaredDates(match, dividend, replace: false);
                // A lower source classifies a row it may not restate only where both state one amount.
                var kindsFilled =
                    match.Kinds == CashDividendKinds.None
                    && DividendEvents.IsSameAmount(dividend.AmountPerShare, match.AmountPerShare)
                    && ApplyStatedKinds(
                        match,
                        dividend,
                        match.AmountPerShare,
                        amountChanged: false
                    );
                if (datesFilled || kindsFilled)
                    changes++;
            }
        }

        if (changes > 0)
            await _dividendRepository.SaveChanges();

        await transaction.CommitAsync(cancellationToken);
        return changes;
    }

    // A daily payer can declare the same amount on adjacent days. Only reconciliation's verified
    // obsolete ex-date identifies a price-feed copy, including when history arrives out of order.
    private static bool IsUndatedCopyOfDeclared(
        IReadOnlyCollection<CashDividend> existing,
        CapturedDividend dividend
    ) =>
        dividend.Source == CashDividendSource.ChartFeed
        && dividend.RecordDate == null
        && dividend.PaymentDate == null
        && existing.Any(row =>
            row.SupersededPriceExDate == dividend.ExDate
            && row.Currency == dividend.Currency
            && DividendEvents.IsSameAmount(dividend.AmountPerShare, row.AmountPerShare)
        );

    // A stated record or payment date replaces the stored one from a source that may supersede the row
    // and fills an empty one from any other source; an unstated date never clears a stored one, since a
    // source that states amounts alone would otherwise erase what the exchange declared.
    private static bool ApplyDeclaredDates(
        CashDividend match,
        CapturedDividend dividend,
        bool replace
    )
    {
        var changed = false;
        if (
            dividend.RecordDate.HasValue
            && (replace ? match.RecordDate != dividend.RecordDate : match.RecordDate == null)
        )
        {
            match.RecordDate = dividend.RecordDate;
            changed = true;
        }
        if (
            dividend.PaymentDate.HasValue
            && (replace ? match.PaymentDate != dividend.PaymentDate : match.PaymentDate == null)
        )
        {
            match.PaymentDate = dividend.PaymentDate;
            changed = true;
        }
        return changed;
    }

    // Stated kinds replace the stored ones with the capital part they measure, and never touch the price adjustment,
    // which depends on the amount alone. A capture that states none keeps the stored ones unless it changes the amount
    // they described.
    private static bool ApplyStatedKinds(
        CashDividend match,
        CapturedDividend dividend,
        decimal keptAmount,
        bool amountChanged
    )
    {
        if (dividend.Kinds == CashDividendKinds.None)
        {
            if (!amountChanged || match.Kinds == CashDividendKinds.None)
                return false;
            (match.Kinds, match.ReturnOfCapitalPerShare) = (CashDividendKinds.None, null);
            return true;
        }
        // The row may keep an amount a rounding source holds a fraction off the classifying one's: a payment that is
        // all capital stays all capital, and no capital part exceeds the kept amount.
        var capital =
            dividend.ReturnOfCapitalPerShare == dividend.AmountPerShare
                ? keptAmount
                : Math.Min(dividend.ReturnOfCapitalPerShare ?? 0m, keptAmount);
        if (match.Kinds == dividend.Kinds && match.ReturnOfCapitalPerShare == capital)
            return false;
        (match.Kinds, match.ReturnOfCapitalPerShare) = (dividend.Kinds, capital);
        return true;
    }

    // A current U.S. listing trades in dollars; an explicitly USD payment on that exact listing records
    // the denomination its dividends need, while the unproven quotation scale stays unknown.
    private static bool AdoptsUsDollarDenomination(
        EquityListing listing,
        Guid? listingId,
        DateOnly? expectedDelistedOn,
        IReadOnlyCollection<CapturedDividend> dividends
    ) =>
        listingId.HasValue
        && !expectedDelistedOn.HasValue
        && listing.MarketCountryCode == "US"
        && listing.QuoteUnitMultiplier is null or 1m
        && dividends.All(dividend => dividend.Currency == "USD");

    // Manual values are operator-owned. The chart feed supplies the adjusted price history, so its
    // dividend amount must remain stable against a later generic external-reference refresh.
    private static bool CanSupersede(
        CashDividendSource currentSource,
        CashDividendSource incomingSource
    ) =>
        incomingSource == currentSource
        || SourcePriority(incomingSource) > SourcePriority(currentSource);

    private static int SourcePriority(CashDividendSource source) =>
        source switch
        {
            CashDividendSource.External => 0,
            CashDividendSource.ChartFeed => 1,
            // Above the chart feed, so an install that switched to its Equibles account takes the account's corrections.
            CashDividendSource.EquiblesApi => 2,
            CashDividendSource.Manual => 3,
            _ => int.MinValue,
        };

    internal static List<CapturedDividend> CombineSameDateDividends(
        IReadOnlyCollection<CapturedDividend> dividends
    ) =>
        dividends
            .GroupBy(dividend => dividend.ExDate)
            .Where(group =>
                group.All(dividend =>
                    dividend.AmountPerShare > 0
                    && dividend.Currency is { Length: 3 }
                    && dividend.Currency.All(character => character is >= 'A' and <= 'Z')
                    && IsConsistentlyClassified(dividend)
                )
                && group
                    .Select(dividend => dividend.Currency)
                    .Distinct(StringComparer.Ordinal)
                    .Count() == 1
            )
            .Select(CombineSameDateDividend)
            .ToList();

    private static CapturedDividend CombineSameDateDividend(
        IGrouping<DateOnly, CapturedDividend> dividends
    )
    {
        var sources = dividends.Select(dividend => dividend.Source).Distinct().ToList();
        if (sources.Count != 1)
        {
            throw new InvalidOperationException(
                $"Cash dividends on {dividends.Key:yyyy-MM-dd} must come from one source per capture batch."
            );
        }

        // A day is classified only when every payment of it is: a part of unknown kind could be capital too.
        var classified = dividends.All(dividend => dividend.Kinds != CashDividendKinds.None);
        return new CapturedDividend
        {
            ExDate = dividends.Key,
            AmountPerShare = dividends.Sum(dividend => dividend.AmountPerShare),
            Source = sources[0],
            Currency = dividends.First().Currency,
            RecordDate = SharedDate(dividends.Select(dividend => dividend.RecordDate)),
            PaymentDate = SharedDate(dividends.Select(dividend => dividend.PaymentDate)),
            Kinds = classified
                ? dividends.Aggregate(
                    CashDividendKinds.None,
                    (kinds, dividend) => kinds | dividend.Kinds
                )
                : CashDividendKinds.None,
            ReturnOfCapitalPerShare = classified
                ? dividends.Sum(dividend => dividend.ReturnOfCapitalPerShare ?? 0m)
                : null,
        };
    }

    // The capital part is stated with the kinds and lies within the amount; a source that classifies nothing states
    // neither.
    private static bool IsConsistentlyClassified(CapturedDividend dividend) =>
        dividend.Kinds == CashDividendKinds.None
            ? dividend.ReturnOfCapitalPerShare == null
            : dividend.ReturnOfCapitalPerShare is { } capital
                && capital >= 0
                && capital <= dividend.AmountPerShare;

    // Components summed into one payment keep a date only when every stated one agrees.
    private static DateOnly? SharedDate(IEnumerable<DateOnly?> dates)
    {
        var stated = dates.Where(date => date.HasValue).Distinct().ToList();
        return stated.Count == 1 ? stated[0] : null;
    }
}
