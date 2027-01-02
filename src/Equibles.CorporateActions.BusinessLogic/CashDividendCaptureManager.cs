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
    /// <summary>
    /// A source can date one payment up to a week off the declared ex-date, so a stated payment this near a converted
    /// one is the same payment and replaces it.
    /// </summary>
    public const int ConvertedPaymentWindowDays = 7;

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

    /// <param name="admission">
    /// Called once, under the issuer lock and before any payment is written, to choose the payments captured; not called
    /// when the listing cannot take the capture. A capture it admits nothing to leaves the listing unchanged.
    /// </param>
    public Task<int> CaptureForListing(
        Guid equityIssuerId,
        Guid equityListingId,
        string sourceTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken = default,
        EquityListingSourceBinding expectedSourceBinding = null,
        CashDividendAdmission admission = null
    ) =>
        CaptureListing(
            equityIssuerId,
            equityListingId,
            sourceTicker,
            dividends,
            cancellationToken,
            expectedSourceBinding: expectedSourceBinding,
            admission: admission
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

    /// <summary>
    /// Captures again what one source's refusals of the listing hold, read once the listing is locked: a correction that
    /// source made in the meantime has replaced or removed its refusal, so no earlier amount comes back over it.
    /// </summary>
    internal Task<int> CaptureRefused(
        Guid equityIssuerId,
        Guid equityListingId,
        string sourceTicker,
        bool retired,
        CashDividendSource source,
        CancellationToken cancellationToken,
        Func<EquityListing, CashDividendSource, CashDividendAdmission> restoreAdmission
    ) =>
        CaptureListing(
            equityIssuerId,
            equityListingId,
            sourceTicker,
            [],
            cancellationToken,
            retired: retired,
            refusedSource: source,
            restoreAdmission: restoreAdmission
        );

    private async Task<int> CaptureListing(
        Guid commonStockId,
        Guid? listingId,
        string listedTicker,
        IReadOnlyCollection<CapturedDividend> dividends,
        CancellationToken cancellationToken,
        DateOnly? expectedDelistedOn = null,
        EquityListingSourceBinding expectedSourceBinding = null,
        bool retired = false,
        CashDividendAdmission admission = null,
        CashDividendSource? refusedSource = null,
        Func<EquityListing, CashDividendSource, CashDividendAdmission> restoreAdmission = null
    )
    {
        if (restoreAdmission != null && !refusedSource.HasValue)
            throw new ArgumentException("Restore admission needs a source.", nameof(refusedSource));

        var combinedDividends = CombineSameDateDividends(dividends ?? []);
        if (combinedDividends.Count == 0 && refusedSource == null)
            return 0;

        await using var transaction = await _dividendRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await _stockRepository.BeginDirectoryIdentityWrite(cancellationToken);
        EquityIssuer stock = await _stockRepository.GetForUpdate(commonStockId, cancellationToken);
        if (stock == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }
        var requestedTicker = TickerNormalizer.NormalizeListed(listedTicker);
        var candidates = stock
            .Securities.SelectMany(security => security.Listings)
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
            .ToList();
        var listing = candidates.Count == 1 ? candidates[0] : null;
        if (
            listing == null
            || (!listingId.HasValue && listing.Id != UsEquityDirectory.MainLine(stock)?.Id)
        )
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }

        var refusals = await _dividendRepository
            .GetRefusalsByListing(listing.Id)
            .ToListAsync(cancellationToken);
        if (refusedSource != null)
            combinedDividends = CombineSameDateDividends(
                refusals
                    .Where(refusal => refusal.Source == refusedSource)
                    .Select(CashDividendRefusals.AsCaptured)
                    .ToList()
            );
        if (combinedDividends.Count == 0)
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
        var accepted = combinedDividends
            .Where(dividend =>
                dividend.Currency == listing.TradingCurrency
                && (!expectedDelistedOn.HasValue || dividend.ExDate <= expectedDelistedOn.Value)
            )
            .ToList();
        // A payment the admission refuses is still stated on its ex-date, so no neighbour takes over a converted row there.
        var statedDates = accepted
            .Where(dividend => dividend.Conversion == null)
            .Select(dividend => dividend.ExDate)
            .ToHashSet();
        if (restoreAdmission != null && refusedSource is { } admissionSource)
            admission = restoreAdmission(listing, admissionSource);
        if (admission != null)
        {
            var admitted = await admission(existing, accepted, cancellationToken);
            accepted = accepted.Where(admitted.Contains).ToList();
            if (accepted.Count == 0)
            {
                // Undoes the denomination adopted above: no payment captured here states it.
                await transaction.RollbackAsync(cancellationToken);
                if (refusedSource.HasValue)
                    _dividendRepository.ClearChangeTracker();
                return 0;
            }
        }
        var excludedRefusals =
            restoreAdmission != null && refusedSource is { } evidenceSource
                ? await GetExcludedRefusals(
                    listing,
                    evidenceSource,
                    existing,
                    accepted,
                    refusals,
                    restoreAdmission,
                    cancellationToken
                )
                : null;
        // Asked before a confirming refusal can lend a copy its dates, which would pass it for a payment of its own.
        var copies = accepted
            .Where(dividend => IsUndatedCopyOfDeclared(existing, dividend))
            .ToHashSet();
        var contradictedRows = new HashSet<CashDividend>();
        var provenSecondAmounts = new Dictionary<CapturedDividend, decimal>();
        var evidenceChanged = await RefuseContradicted(
            listing,
            stock.Id,
            existing,
            accepted,
            refusals,
            contradictedRows,
            provenSecondAmounts,
            excludedRefusals,
            cancellationToken
        );
        var replacedConversions = ConvertedRowsStatedNearby(
            existing,
            accepted,
            statedDates,
            copies
        );
        var changes = 0;

        foreach (var dividend in accepted)
        {
            var match = existing.SingleOrDefault(d => d.ExDate == dividend.ExDate);
            // The source corrected itself, so it no longer states what was refused, even where the correction is not
            // stored. A converted amount is no statement of its source, so it takes no refusal out here or below.
            if (dividend.Conversion == null)
                evidenceChanged |= DropRefusals(
                    refusals,
                    dividend.ExDate,
                    refusal =>
                        refusal.Source == dividend.Source && !IsSamePayment(refusal, dividend)
                );
            if (dividend.Conversion != null && HasStatedPaymentNearby(existing, accepted, dividend))
                continue;
            if (match == null && copies.Contains(dividend))
                continue;
            var otherAmount = provenSecondAmounts.TryGetValue(dividend, out var secondStated)
                ? secondStated
                : AmountRefusedFromAnotherSource(refusals, dividend, excludedRefusals);
            if (match == null && replacedConversions.TryGetValue(dividend, out var converted))
            {
                ReplaceConverted(converted, dividend);
                converted.SecondSourceAmountPerShare = otherAmount;
                evidenceChanged |= DropStored(refusals, dividend, excludedRefusals);
                changes++;
            }
            else if (match == null)
            {
                var row = new CashDividend
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = listing.Id,
                    Currency = dividend.Currency,
                    ExDate = dividend.ExDate,
                    AmountPerShare = dividend.AmountPerShare,
                    RecordDate = dividend.RecordDate,
                    PaymentDate = dividend.PaymentDate,
                    Source = dividend.Source,
                    SecondSourceAmountPerShare = otherAmount,
                    Kinds = dividend.Kinds,
                    ReturnOfCapitalPerShare = dividend.ReturnOfCapitalPerShare,
                    InKindPerShare = dividend.InKindPerShare,
                };
                ApplyConversion(row, dividend.Conversion);
                _dividendRepository.Add(row);
                evidenceChanged |= DropStored(refusals, dividend, excludedRefusals);
                changes++;
            }
            else if (
                match.Currency == dividend.Currency
                && (contradictedRows.Contains(match) || CanSupersede(match, dividend))
            )
            {
                var amountChanged = match.AmountPerShare != dividend.AmountPerShare;
                var sourceChanged = match.Source != dividend.Source;
                // A refusal is later than the amount its source has in the row, so it speaks for that source first.
                var secondAmount =
                    otherAmount
                    ?? (
                        !sourceChanged ? match.SecondSourceAmountPerShare
                        : match.ConvertedFromCurrency == null ? match.AmountPerShare
                        : null
                    );
                evidenceChanged |= match.SecondSourceAmountPerShare != secondAmount;
                match.SecondSourceAmountPerShare = secondAmount;
                evidenceChanged |= DropStored(refusals, dividend, excludedRefusals);
                var conversionChanged = ApplyConversion(match, dividend.Conversion);
                var datesChanged = ApplyDeclaredDates(match, dividend, replace: true);
                var kindsChanged = ApplyStatedKinds(
                    match,
                    dividend,
                    dividend.AmountPerShare,
                    amountChanged
                );
                if (!amountChanged && !sourceChanged && !conversionChanged)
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
                // full fetch, so an earlier unserved verdict no longer holds; a converted one stays unserved.
                match.PriceAdjustmentUnservedTime =
                    match.ConvertedFromCurrency == null
                        ? null
                        : match.PriceAdjustmentUnservedTime ?? DateTime.UtcNow;
                match.Source = dividend.Source;
                changes++;
            }
            else if (match.Currency == dividend.Currency && dividend.Conversion == null)
            {
                evidenceChanged |= NoteSecondAmount(match, dividend);
                // The row holds this source's statement now, but not that of a third one that agrees with it.
                evidenceChanged |= DropRefusals(
                    refusals,
                    dividend.ExDate,
                    refusal => refusal.Source == dividend.Source
                );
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

        if (changes > 0 || evidenceChanged)
            await _dividendRepository.SaveChanges();

        await transaction.CommitAsync(cancellationToken);
        return changes;
    }

    // A second source can restore a refused payment through corroboration, so it needs admission under its own source.
    private static async Task<HashSet<CashDividendRefusal>> GetExcludedRefusals(
        EquityListing listing,
        CashDividendSource source,
        IReadOnlyCollection<CashDividend> existing,
        IReadOnlyCollection<CapturedDividend> accepted,
        IReadOnlyCollection<CashDividendRefusal> refusals,
        Func<EquityListing, CashDividendSource, CashDividendAdmission> restoreAdmission,
        CancellationToken cancellationToken
    )
    {
        var dates = accepted.Select(dividend => dividend.ExDate).ToHashSet();
        var otherSources = refusals
            .Where(refusal =>
                refusal.Source != source
                && refusal.Currency == listing.TradingCurrency
                && dates.Contains(refusal.ExDate)
            )
            .GroupBy(refusal => refusal.Source);
        var excluded = new HashSet<CashDividendRefusal>();
        foreach (var group in otherSources)
        {
            var admission = restoreAdmission(listing, group.Key);
            if (admission == null)
                continue;
            var statements = group.ToDictionary(
                refusal => refusal,
                CashDividendRefusals.AsCaptured
            );
            var admitted = await admission(existing, statements.Values, cancellationToken);
            excluded.UnionWith(
                statements.Where(pair => !admitted.Contains(pair.Value)).Select(pair => pair.Key)
            );
        }
        return excluded;
    }

    // Takes out of the capture each payment the listing's own prices contradict and keeps it as evidence. A payment a
    // second source states with the same amount stands whatever the price. A stored payment the prices contradict yields
    // to any amount they allow, since the source that outranks it may still be ahead of the prices with a split. What a
    // refusal knew of an accepted payment (its dates and kinds) passes to the payment here; the refusal itself goes only
    // when a row is written with its amount, since an accepted payment can still be skipped. True where the evidence
    // changed.
    private async Task<bool> RefuseContradicted(
        EquityListing listing,
        Guid issuerId,
        IReadOnlyCollection<CashDividend> existing,
        List<CapturedDividend> accepted,
        List<CashDividendRefusal> refusals,
        HashSet<CashDividend> contradictedRows,
        Dictionary<CapturedDividend, decimal> provenSecondAmounts,
        IReadOnlySet<CashDividendRefusal> excludedRefusals,
        CancellationToken cancellationToken
    )
    {
        var held = existing.ToDictionary(row => row.ExDate);
        var unproven = accepted
            .Where(dividend =>
                dividend.Conversion == null
                && CashDividendPriceWitness.IsJudged(dividend.Source)
                && !(
                    held.TryGetValue(dividend.ExDate, out var row)
                    && row.ConvertedFromCurrency == null
                    && !refusals.Any(refusal =>
                        refusal.ExDate == row.ExDate && refusal.Source == row.Source
                    )
                    && (
                        dividend.Source == row.Source
                            ? dividend.AmountPerShare == row.AmountPerShare
                            : DividendEvents.IsSameAmount(
                                dividend.AmountPerShare,
                                row.AmountPerShare
                            )
                    )
                )
            )
            .ToList();
        var prices = await CashDividendPriceWitness.Read(
            _dividendRepository,
            listing,
            unproven.Select(dividend => dividend.ExDate).ToList(),
            cancellationToken
        );
        var changed = false;
        foreach (var dividend in unproven)
        {
            held.TryGetValue(dividend.ExDate, out var row);
            var corroboration = refusals.FirstOrDefault(refusal =>
                refusal.ExDate == dividend.ExDate
                && refusal.Source != dividend.Source
                && IsSamePayment(refusal, dividend)
                && excludedRefusals?.Contains(refusal) != true
            );
            if (
                corroboration == null
                && !IsSecondAmount(row, dividend)
                && prices.Contradiction(dividend.ExDate, dividend.AmountPerShare, dividend.Currency)
                    is { } close
            )
            {
                accepted.Remove(dividend);
                changed |= Keep(dividend, close);
                if (row != null)
                    changed |= NoteSecondAmount(row, dividend);
                continue;
            }
            if (corroboration != null && !CanSupersede(corroboration.Source, dividend.Source))
            {
                var proven = CashDividendRefusals.AsCaptured(corroboration);
                if (row == null || (row.Currency == dividend.Currency && CanSupersede(row, proven)))
                {
                    // A lower source proves the refused statement of the source that outranks it, so the higher
                    // source's amount and ownership are stored whichever arrived first.
                    CompleteFrom(proven, dividend);
                    accepted[accepted.IndexOf(dividend)] = proven;
                    provenSecondAmounts[proven] = dividend.AmountPerShare;
                    DropRefusals(
                        refusals,
                        dividend.ExDate,
                        refusal => refusal.Source == dividend.Source
                    );
                    changed = true;
                    continue;
                }
            }
            if (corroboration != null)
                CompleteFrom(dividend, CashDividendRefusals.AsCaptured(corroboration));
            if (
                row != null
                && row.Currency == dividend.Currency
                && row.Source != dividend.Source
                && CashDividendPriceWitness.IsJudged(row.Source)
                && row.ConvertedFromCurrency == null
                && prices.Contradiction(row.ExDate, row.AmountPerShare, row.Currency)
                    is { } rowClose
            )
            {
                contradictedRows.Add(row);
                changed |= CashDividendRefusals.KeepStored(
                    _dividendRepository,
                    refusals,
                    issuerId,
                    listing.Id,
                    row,
                    rowClose
                );
            }
        }
        return changed;

        bool Keep(CapturedDividend refused, (DateOnly Date, decimal Close) close) =>
            CashDividendRefusals.Keep(
                _dividendRepository,
                refusals,
                issuerId,
                listing.Id,
                refused,
                close
            );
    }

    // The row now holds the payment and what the other source stated of it.
    private bool DropStored(
        List<CashDividendRefusal> refusals,
        CapturedDividend dividend,
        IReadOnlySet<CashDividendRefusal> excludedRefusals
    ) =>
        dividend.Conversion == null
        && DropRefusals(
            refusals,
            dividend.ExDate,
            refusal =>
                excludedRefusals?.Contains(refusal) != true
                && (refusal.Source == dividend.Source || IsSamePayment(refusal, dividend))
        );

    private bool DropRefusals(
        List<CashDividendRefusal> refusals,
        DateOnly exDate,
        Func<CashDividendRefusal, bool> settled
    )
    {
        var dropped = refusals
            .Where(refusal => refusal.ExDate == exDate && settled(refusal))
            .ToList();
        _dividendRepository.DeleteRefusals(dropped);
        return refusals.RemoveAll(dropped.Contains) > 0;
    }

    private static decimal? AmountRefusedFromAnotherSource(
        IReadOnlyCollection<CashDividendRefusal> refusals,
        CapturedDividend dividend,
        IReadOnlySet<CashDividendRefusal> excludedRefusals
    ) =>
        refusals
            .FirstOrDefault(refusal =>
                refusal.ExDate == dividend.ExDate
                && refusal.Source != dividend.Source
                && refusal.Currency == dividend.Currency
                && excludedRefusals?.Contains(refusal) != true
            )
            ?.AmountPerShare;

    private static bool IsSamePayment(CashDividendRefusal refusal, CapturedDividend dividend) =>
        refusal.Currency == dividend.Currency
        && DividendEvents.IsSameAmount(dividend.AmountPerShare, refusal.AmountPerShare);

    // The second amount of a row is another source's only for the source the row itself is from.
    private static bool IsSecondAmount(CashDividend row, CapturedDividend dividend) =>
        row?.SecondSourceAmountPerShare is { } second
        && row.Source == dividend.Source
        && row.Currency == dividend.Currency
        && DividendEvents.IsSameAmount(dividend.AmountPerShare, second);

    // Each stated payment with no stored row on its ex-date takes the nearest converted row within the window that no
    // payment of this capture states on its own ex-date; the closest pairs are settled first, so a daily payer's
    // neighbouring payments never move a row a closer one owns.
    private static Dictionary<CapturedDividend, CashDividend> ConvertedRowsStatedNearby(
        IReadOnlyCollection<CashDividend> existing,
        IReadOnlyCollection<CapturedDividend> dividends,
        IReadOnlySet<DateOnly> statedDates,
        IReadOnlySet<CapturedDividend> copies
    )
    {
        var storedDates = existing.Select(row => row.ExDate).ToHashSet();
        var pairs =
            from dividend in dividends
            where
                dividend.Conversion == null
                && !storedDates.Contains(dividend.ExDate)
                && !copies.Contains(dividend)
            from row in existing
            where
                row.ConvertedFromCurrency != null
                && row.Currency == dividend.Currency
                && !statedDates.Contains(row.ExDate)
            let distance = Math.Abs(row.ExDate.DayNumber - dividend.ExDate.DayNumber)
            where distance <= ConvertedPaymentWindowDays
            orderby distance, row.ExDate, dividend.ExDate
            select (dividend, row);
        var replaced = new Dictionary<CapturedDividend, CashDividend>();
        var taken = new HashSet<CashDividend>();
        // Filtered as it is read, so a pair settled earlier rules out both of its sides.
        foreach (
            var (dividend, row) in pairs.Where(pair =>
                !replaced.ContainsKey(pair.dividend) && !taken.Contains(pair.row)
            )
        )
        {
            replaced[dividend] = row;
            taken.Add(row);
        }
        return replaced;
    }

    // A converted amount fills only a payment no source states: never beside a stated one the window calls the same,
    // stored or arriving in this capture.
    private static bool HasStatedPaymentNearby(
        IReadOnlyCollection<CashDividend> existing,
        IReadOnlyCollection<CapturedDividend> captured,
        CapturedDividend dividend
    ) =>
        existing
            .Where(row => row.ConvertedFromCurrency == null)
            .Select(row => (row.Currency, row.ExDate))
            .Concat(
                captured
                    .Where(other => other.Conversion == null)
                    .Select(other => (other.Currency, other.ExDate))
            )
            .Any(stated =>
                stated.Currency == dividend.Currency
                && Math.Abs(stated.ExDate.DayNumber - dividend.ExDate.DayNumber)
                    <= ConvertedPaymentWindowDays
            );

    // The stated payment takes the converted row over in place, with its own ex-date, and queues the price check the
    // converted amount never did.
    private static void ReplaceConverted(CashDividend row, CapturedDividend dividend)
    {
        row.ExDate = dividend.ExDate;
        row.AmountPerShare = dividend.AmountPerShare;
        row.Source = dividend.Source;
        ApplyConversion(row, null);
        ApplyDeclaredDates(row, dividend, replace: true);
        ApplyStatedKinds(row, dividend, dividend.AmountPerShare, amountChanged: true);
        row.SupersededPriceExDate = null;
        row.PriceAdjustmentAppliedAmountPerShare = null;
        row.PriceAdjustmentAppliedTime = null;
        row.PriceAdjustmentUnservedTime = null;
    }

    // A converted payment is one no price feed states, so it is recorded as unserved and never queues a price check.
    private static bool ApplyConversion(CashDividend row, CashDividendConversion conversion)
    {
        if (
            row.ConvertedFromCurrency == conversion?.FromCurrency
            && row.ConvertedFromAmountPerShare == conversion?.FromAmountPerShare
            && row.ConversionRate == conversion?.Rate
            && row.ConversionRateDate == conversion?.RateDate
        )
            return false;
        row.ConvertedFromCurrency = conversion?.FromCurrency;
        row.ConvertedFromAmountPerShare = conversion?.FromAmountPerShare;
        row.ConversionRate = conversion?.Rate;
        row.ConversionRateDate = conversion?.RateDate;
        if (conversion != null)
            row.PriceAdjustmentUnservedTime ??= DateTime.UtcNow;
        return true;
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

    // Whether the second source agrees decides if a payment the prices contradict stands, so its latest amount is kept
    // even where it may not restate the row.
    private static bool NoteSecondAmount(CashDividend row, CapturedDividend dividend)
    {
        if (
            row.Source == dividend.Source
            || row.Currency != dividend.Currency
            || row.SecondSourceAmountPerShare == dividend.AmountPerShare
        )
            return false;
        row.SecondSourceAmountPerShare = dividend.AmountPerShare;
        return true;
    }

    // The two state one payment, so what the other source declared of it fills what this one leaves unstated.
    internal static void CompleteFrom(CapturedDividend dividend, CapturedDividend other)
    {
        dividend.RecordDate ??= other.RecordDate;
        dividend.PaymentDate ??= other.PaymentDate;
        (dividend.Kinds, dividend.ReturnOfCapitalPerShare, dividend.InKindPerShare) =
            CashDividendParts
                .Of(other)
                .Within(dividend.AmountPerShare, other.AmountPerShare)
                .RestatedBy(CashDividendParts.Of(dividend), amountChanged: false);
    }

    // The stated parts never touch the price adjustment, which depends on the amount alone.
    private static bool ApplyStatedKinds(
        CashDividend match,
        CapturedDividend dividend,
        decimal keptAmount,
        bool amountChanged
    )
    {
        var held = CashDividendParts.Of(match);
        var parts = held.RestatedBy(
            CashDividendParts.Of(dividend).Within(keptAmount, dividend.AmountPerShare),
            amountChanged
        );
        if (parts == held)
            return false;
        (match.Kinds, match.ReturnOfCapitalPerShare, match.InKindPerShare) = parts;
        return true;
    }

    // A current U.S. listing trades in dollars; an explicitly USD payment on that exact listing records
    // the denomination its dividends need, while the unproven quotation scale stays unknown. A converted amount
    // states no denomination, since its converter chose the currency, so it neither proves nor vetoes it.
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
        && dividends.All(dividend => dividend.Currency == "USD")
        && dividends.Any(dividend => dividend.Conversion == null);

    // A stated amount replaces a converted one from any source, and a converted amount never replaces a stated one.
    private static bool CanSupersede(CashDividend match, CapturedDividend dividend) =>
        (match.ConvertedFromCurrency == null, dividend.Conversion == null) switch
        {
            (false, true) => true,
            (true, false) => false,
            _ => CanSupersede(match.Source, dividend.Source),
        };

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
                && IsConsistentlyConverted(group.ToList())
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
            InKindPerShare = CombinedInKind(dividends.ToList(), classified),
            Conversion = dividends.First().Conversion is { } conversion
                ? new CashDividendConversion
                {
                    FromCurrency = conversion.FromCurrency,
                    FromAmountPerShare = dividends.Sum(dividend =>
                        dividend.Conversion.FromAmountPerShare
                    ),
                    Rate = conversion.Rate,
                    RateDate = conversion.RateDate,
                }
                : null,
        };
    }

    // The day is all cash only when every payment of it is established as cash; one of open form leaves it open, though a
    // part known to be shares still counts.
    private static decimal? CombinedInKind(
        IReadOnlyList<CapturedDividend> dividends,
        bool classified
    )
    {
        if (dividends.All(dividend => dividend.InKindPerShare == 0m))
            return 0m;
        var inShares = dividends.Sum(dividend => dividend.InKindPerShare ?? 0m);
        return classified && inShares > 0m ? inShares : null;
    }

    // A day sums into one payment only when none of its parts is converted or all were converted at one rate from one
    // other currency: a stated part beside a converted one would pass the sum for stated.
    private static bool IsConsistentlyConverted(IReadOnlyList<CapturedDividend> dividends)
    {
        var first = dividends[0].Conversion;
        if (first == null)
            return dividends.All(dividend => dividend.Conversion == null);
        return dividends.All(dividend =>
            dividend.Conversion is { } conversion
            && conversion.FromCurrency == first.FromCurrency
            && conversion.FromCurrency is { Length: 3 }
            && conversion.FromCurrency.All(character => character is >= 'A' and <= 'Z')
            && conversion.FromCurrency != dividend.Currency
            && conversion.FromAmountPerShare > 0
            && conversion.Rate > 0
            && conversion.Rate == first.Rate
            && conversion.RateDate != default
            && conversion.RateDate == first.RateDate
        );
    }

    // The capital part is stated with the kinds, and so is a part in shares, which only its own kind names; together
    // they lie within the amount. A source that classifies nothing states neither, but may know the payment is all cash.
    private static bool IsConsistentlyClassified(CapturedDividend dividend) =>
        dividend.Kinds == CashDividendKinds.None
            ? dividend.ReturnOfCapitalPerShare == null && (dividend.InKindPerShare ?? 0m) == 0m
            : dividend.ReturnOfCapitalPerShare is { } capital
                && capital >= 0
                && (dividend.InKindPerShare ?? 0m) >= 0
                && capital + (dividend.InKindPerShare ?? 0m) <= dividend.AmountPerShare
                && dividend.Kinds.HasFlag(CashDividendKinds.DistributionInShares)
                    == dividend.InKindPerShare > 0;

    // Components summed into one payment keep a date only when every stated one agrees.
    private static DateOnly? SharedDate(IEnumerable<DateOnly?> dates)
    {
        var stated = dates.Where(date => date.HasValue).Distinct().ToList();
        return stated.Count == 1 ? stated[0] : null;
    }
}
