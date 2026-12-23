using System.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// Coordinates full price-history reconciliation after captured splits or cash dividends change.
/// </summary>
[Service]
public class CorporateActionPriceReconciliationManager
{
    // How long a split counts as new. The provider restates a history within days of the split, so one it still
    // refuses after this is left to the fair order.
    private const int NewSplitDays = 14;

    private readonly StockSplitRepository _splitRepository;
    private readonly CashDividendRepository _dividendRepository;
    private readonly EquityIssuerRepository _stockRepository;
    private readonly CorporateActionPriceReconciliationCursorRepository _cursorRepository;

    public CorporateActionPriceReconciliationManager(
        StockSplitRepository splitRepository,
        CashDividendRepository dividendRepository,
        EquityIssuerRepository stockRepository,
        CorporateActionPriceReconciliationCursorRepository cursorRepository
    )
    {
        _splitRepository = splitRepository;
        _dividendRepository = dividendRepository;
        _stockRepository = stockRepository;
        _cursorRepository = cursorRepository;
    }

    /// <summary>
    /// Returns distinct exact listed series with at least one unreconciled corporate action.
    /// Both action types retain their exact captured listing; unknown ownership remains unresolved.
    /// Actions stay pending through their effective date so the provider history is not stamped
    /// before that session has settled and incorporated the adjustment.
    /// A capped selection takes the series in turn, after those with a new split in up to half its places.
    /// </summary>
    public Task<PendingPriceReconciliationSelection> SelectPendingSeries(
        int maxPerCycle,
        DateOnly settledBefore,
        CancellationToken cancellationToken = default
    ) => SelectPendingSeries(maxPerCycle, settledBefore, DateOnly.MinValue, cancellationToken);

    /// <summary>
    /// As above, for a reconciler whose history fetch starts at <paramref name="historyFloor"/>: a
    /// dividend on or before it is never selected, as that fetch can neither serve it nor adjust a
    /// bar before it, so each such payment would cost a fetch to settle nothing. A lowered floor
    /// admits it again.
    /// </summary>
    public Task<PendingPriceReconciliationSelection> SelectPendingSeries(
        int maxPerCycle,
        DateOnly settledBefore,
        DateOnly historyFloor,
        CancellationToken cancellationToken = default
    ) => SelectPendingSeries(maxPerCycle, settledBefore, historyFloor, null, cancellationToken);

    /// <summary>
    /// As above, for a reconciler that fetches only the <paramref name="served"/> markets' histories; null serves every
    /// market.
    /// </summary>
    public async Task<PendingPriceReconciliationSelection> SelectPendingSeries(
        int maxPerCycle,
        DateOnly settledBefore,
        DateOnly historyFloor,
        PriceReconciliationMarkets served,
        CancellationToken cancellationToken = default
    )
    {
        await using var transaction = await _stockRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var cursor = await GetCursorForUpdate(
            CorporateActionPriceReconciliationCursor.DefaultName,
            cancellationToken
        );
        var splits = await LoadPendingSplits(settledBefore, cancellationToken, served: served);
        var dividends = await LoadPendingDividends(
            settledBefore,
            historyFloor,
            cancellationToken,
            served: served
        );
        var pendingSeries = splits
            .Keys.Concat(dividends.Keys)
            .Distinct()
            .OrderBy(key => key.EquityListingId)
            .Select(key => new PendingPriceReconciliationSeries(
                key.EquityIssuerId,
                key.ListedTicker,
                splits.TryGetValue(key, out var pendingSplits) ? pendingSplits : [],
                dividends.TryGetValue(key, out var pendingDividends) ? pendingDividends : [],
                key.EquityListingId
            ))
            .ToList();
        var newSplits = await TakeNewSplits(
            pendingSeries,
            maxPerCycle / 2,
            settledBefore,
            cancellationToken
        );
        var fairOrder = RotateAfterCursor(pendingSeries.Except(newSplits).ToList(), cursor);
        if (maxPerCycle > 0)
            fairOrder = fairOrder.Take(maxPerCycle - newSplits.Count).ToList();
        if (fairOrder.Count > 0)
        {
            cursor.LastEquityListingId = fairOrder[^1].EquityListingId;
            cursor.UpdatedAt = DateTime.UtcNow;
        }

        var selected = newSplits.Concat(fairOrder).ToList();
        if (selected.Count > 0)
            await _cursorRepository.SaveChanges();

        await transaction.CommitAsync(cancellationToken);

        return new PendingPriceReconciliationSelection(
            selected,
            pendingSeries.Count,
            pendingSeries.Count - selected.Count
        );
    }

    /// <summary>
    /// The pending actions of one listing, as <see cref="SelectPendingSeries(int, DateOnly, DateOnly, CancellationToken)"/>
    /// selects them, without reading the whole install's queue or moving its cursor.
    /// </summary>
    public async Task<IReadOnlyList<PendingPriceReconciliationSeries>> SelectPendingSeries(
        EquityListing listing,
        DateOnly settledBefore,
        DateOnly historyFloor,
        CancellationToken cancellationToken = default
    )
    {
        var splits = await LoadPendingSplits(settledBefore, cancellationToken, listing.Id);
        var dividends = await LoadPendingDividends(
            settledBefore,
            historyFloor,
            cancellationToken,
            listing.Id
        );
        return splits
            .Keys.Concat(dividends.Keys)
            .Distinct()
            .Select(key => new PendingPriceReconciliationSeries(
                key.EquityIssuerId,
                key.ListedTicker,
                splits.TryGetValue(key, out var pendingSplits) ? pendingSplits : [],
                dividends.TryGetValue(key, out var pendingDividends) ? pendingDividends : [],
                key.EquityListingId
            ))
            .ToList();
    }

    /// <summary>
    /// The series with a new split, whose readers see no price before it until it is certified. Each gets one such turn a
    /// day, whatever came of it, so a split the provider keeps refusing cannot hold the places; the fair order still
    /// reaches it.
    /// </summary>
    private async Task<List<PendingPriceReconciliationSeries>> TakeNewSplits(
        IReadOnlyList<PendingPriceReconciliationSeries> pendingSeries,
        int places,
        DateOnly settledBefore,
        CancellationToken cancellationToken
    )
    {
        var newSince = settledBefore.AddDays(-NewSplitDays);
        var waiting = pendingSeries
            .Where(series => series.Splits.Any(split => split.EffectiveDate >= newSince))
            .ToList();
        if (places <= 0 || waiting.Count == 0)
            return [];

        // Every selection locks the fair order's row first, so no two can add this one together.
        var cursor = await GetCursorForUpdate(
            CorporateActionPriceReconciliationCursor.NewSplitsName,
            cancellationToken
        );
        // The caller's day, never the clock's: a cycle that asks again after midnight still belongs to the day it started,
        // whose newest splits are not eligible for it yet.
        var day = settledBefore.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (cursor.UpdatedAt > day)
            return [];
        var last = cursor.UpdatedAt == day ? cursor.LastEquityListingId : null;
        var taken = waiting
            .Where(series => last == null || series.EquityListingId.CompareTo(last.Value) > 0)
            .Take(places)
            .ToList();
        if (taken.Count > 0)
        {
            cursor.LastEquityListingId = taken[^1].EquityListingId;
            cursor.UpdatedAt = day;
        }
        return taken;
    }

    private async Task<CorporateActionPriceReconciliationCursor> GetCursorForUpdate(
        string name,
        CancellationToken cancellationToken
    )
    {
        var cursor = await _cursorRepository.GetForUpdate(name, cancellationToken);
        if (cursor != null)
            return cursor;

        cursor = new CorporateActionPriceReconciliationCursor { Name = name };
        _cursorRepository.Add(cursor);
        await _cursorRepository.SaveChanges();
        return cursor;
    }

    private static List<PendingPriceReconciliationSeries> RotateAfterCursor(
        IReadOnlyList<PendingPriceReconciliationSeries> pendingSeries,
        CorporateActionPriceReconciliationCursor cursor
    )
    {
        if (pendingSeries.Count == 0 || cursor.LastEquityListingId == null)
            return pendingSeries.ToList();
        var start =
            pendingSeries
                .Select((series, index) => new { Series = series, Index = index })
                .FirstOrDefault(item =>
                    item.Series.EquityListingId.CompareTo(cursor.LastEquityListingId.Value) > 0
                )
                ?.Index
            ?? 0;
        return pendingSeries.Skip(start).Concat(pendingSeries.Take(start)).ToList();
    }

    /// <summary>
    /// Stamps only selected actions whose source state is unchanged after the provider fetch.
    /// </summary>
    public Task<int> StampApplied(
        PendingPriceReconciliationSeries selectedSeries,
        DateTime appliedTime,
        CancellationToken cancellationToken = default
    ) =>
        StampAppliedCore(
            selectedSeries,
            [],
            false,
            DateOnly.MinValue,
            appliedTime,
            cancellationToken
        );

    /// <summary>
    /// Stamps unchanged selected splits plus dividends whose current state exactly matches the
    /// same provider response that supplied the replacement adjusted-price series.
    /// </summary>
    public Task<int> StampApplied(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CapturedDividend> priceSeriesDividends,
        DateOnly settledBefore,
        DateTime appliedTime,
        CancellationToken cancellationToken = default,
        DateOnly? servedThrough = null
    )
    {
        return StampAppliedCore(
            selectedSeries,
            priceSeriesDividends,
            true,
            settledBefore,
            appliedTime,
            cancellationToken,
            servedThrough: servedThrough
        );
    }

    public Task<int> StampAppliedHistorical(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CapturedDividend> priceSeriesDividends,
        DateOnly settledBefore,
        DateTime appliedTime,
        Guid historicalListingId,
        DateOnly expectedDelistedOn,
        CancellationToken cancellationToken = default,
        DateOnly? servedThrough = null
    )
    {
        return StampAppliedCore(
            selectedSeries,
            priceSeriesDividends,
            true,
            settledBefore,
            appliedTime,
            cancellationToken,
            expectedDelistedOn: expectedDelistedOn,
            expectedHistoricalListingId: historicalListingId,
            servedThrough: servedThrough
        );
    }

    /// <summary>
    /// Stamps actions only when the locked issuer still has the listing state that bounded the
    /// provider response. This prevents a delisting or reactivation race from certifying stale
    /// price history.
    /// </summary>
    public Task<int> StampApplied(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CapturedDividend> priceSeriesDividends,
        DateOnly settledBefore,
        DateTime appliedTime,
        bool expectedActive,
        DateOnly? expectedDelistedOn,
        CancellationToken cancellationToken = default,
        DateOnly? servedThrough = null
    )
    {
        return StampAppliedCore(
            selectedSeries,
            priceSeriesDividends,
            true,
            settledBefore,
            appliedTime,
            cancellationToken,
            expectedActive,
            expectedDelistedOn,
            servedThrough: servedThrough
        );
    }

    /// <summary>
    /// Clears reconciliation markers whose stored price boundary proves that the replacement did
    /// not put the series on one split basis. The next selection pass retries those exact series.
    /// </summary>
    public async Task<int> RequeueAppliedSplits(
        IReadOnlyCollection<AppliedSplitMarkerSnapshot> auditedMarkers,
        CancellationToken cancellationToken = default
    )
    {
        if (auditedMarkers.Count == 0)
            return 0;

        var appliedTimesById = auditedMarkers
            .GroupBy(marker => marker.SplitId)
            .ToDictionary(group => group.Key, group => group.Last().AppliedTime);

        await using var transaction = await _stockRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var splits = await _splitRepository.GetForUpdate(appliedTimesById.Keys, cancellationToken);
        var applied = splits
            .Where(split =>
                split.PriceAdjustmentAppliedTime == appliedTimesById.GetValueOrDefault(split.Id)
            )
            .ToList();

        foreach (var split in applied)
            split.PriceAdjustmentAppliedTime = null;

        if (applied.Count > 0)
            await _splitRepository.SaveChanges();

        await transaction.CommitAsync(cancellationToken);
        return applied.Count;
    }

    private async Task<int> StampAppliedCore(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CapturedDividend> priceSeriesDividends,
        bool requirePriceSeriesDividendMatch,
        DateOnly settledBefore,
        DateTime appliedTime,
        CancellationToken cancellationToken,
        bool? expectedActive = null,
        DateOnly? expectedDelistedOn = null,
        Guid? expectedHistoricalListingId = null,
        DateOnly? servedThrough = null
    )
    {
        await using var transaction = await _stockRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await _stockRepository.BeginDirectoryIdentityWrite(cancellationToken);
        EquityIssuer stock = await _stockRepository.GetForUpdate(
            selectedSeries.EquityIssuerId,
            cancellationToken
        );
        var listing = stock
            ?.Securities.SelectMany(security => security.Listings)
            .SingleOrDefault(candidate => candidate.Id == selectedSeries.EquityListingId);
        if (
            listing == null
            || listing.Ticker != selectedSeries.ListedTicker
            || (
                expectedActive.HasValue
                && (
                    listing.Active != expectedActive.Value
                    || listing.DelistedOn != expectedDelistedOn
                )
            )
        )
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }
        if (expectedHistoricalListingId.HasValue)
        {
            // The retiring history queue still carries the original delisting evidence ID.
            var historical = await _stockRepository.GetDelistedListingForUpdate(
                expectedHistoricalListingId.Value,
                cancellationToken
            );
            if (
                historical == null
                || historical.EquityIssuerId != stock.Id
                || historical.ListedTicker != listing.Ticker
                || listing.Active
                || historical.DelistedOn != expectedDelistedOn
                || listing.DelistedOn != expectedDelistedOn
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                return 0;
            }
        }
        var unchangedSplits = await LoadUnchangedSplits(selectedSeries, cancellationToken);
        var dividendsToStamp = requirePriceSeriesDividendMatch
            ? await LoadResponseMatchedDividends(
                selectedSeries,
                priceSeriesDividends,
                settledBefore,
                cancellationToken
            )
            : await LoadUnchangedDividends(selectedSeries, cancellationToken);
        ApplyMarkers(unchangedSplits, dividendsToStamp, appliedTime);
        var unserved =
            requirePriceSeriesDividendMatch && servedThrough is { } served
                ? await LoadUnservedDividends(
                    selectedSeries,
                    dividendsToStamp,
                    served,
                    cancellationToken
                )
                : [];
        foreach (var dividend in unserved)
            dividend.PriceAdjustmentUnservedTime = appliedTime;

        var stamped = unchangedSplits.Count + dividendsToStamp.Count;
        if (stamped > 0 || unserved.Count > 0)
            await _stockRepository.SaveChanges();

        await transaction.CommitAsync(cancellationToken);
        return stamped;
    }

    private async Task<
        Dictionary<PriceReconciliationKey, IReadOnlyList<PendingSplitSnapshot>>
    > LoadPendingSplits(
        DateOnly settledBefore,
        CancellationToken cancellationToken,
        Guid? listingId = null,
        PriceReconciliationMarkets served = null
    )
    {
        var pending = _splitRepository
            .GetPendingPriceAdjustment()
            .Where(split => split.EquityListingId != null && split.EffectiveDate < settledBefore)
            .Where(split => listingId == null || split.EquityListingId == listingId);
        if (served != null)
        {
            var (countries, markets) = Markets(served);
            pending = pending.Where(split =>
                countries.Contains(split.Listing.MarketCountryCode)
                || markets.Contains(split.Listing.MarketIdentifierCode)
            );
        }
        var rows = await pending
            .Select(split => new
            {
                split.Id,
                split.EquityIssuerId,
                PriceSeriesTicker = split.Listing.Ticker,
                split.EquityListingId,
                split.EffectiveDate,
                split.Numerator,
                split.Denominator,
                split.Source,
            })
            .ToListAsync(cancellationToken);

        return rows.GroupBy(row => new PriceReconciliationKey(
                row.EquityIssuerId,
                row.PriceSeriesTicker,
                row.EquityListingId.Value
            ))
            .ToDictionary(
                group => group.Key,
                group =>
                    (IReadOnlyList<PendingSplitSnapshot>)
                        group
                            .OrderBy(row => row.EffectiveDate)
                            .ThenBy(row => row.Id)
                            .Select(row => new PendingSplitSnapshot(
                                row.Id,
                                row.EffectiveDate,
                                row.Numerator,
                                row.Denominator,
                                row.Source,
                                row.EquityListingId
                            ))
                            .ToList()
            );
    }

    private async Task<
        Dictionary<PriceReconciliationKey, IReadOnlyList<PendingDividendSnapshot>>
    > LoadPendingDividends(
        DateOnly settledBefore,
        DateOnly historyFloor,
        CancellationToken cancellationToken,
        Guid? listingId = null,
        PriceReconciliationMarkets served = null
    )
    {
        var pending = _dividendRepository
            .GetPendingPriceAdjustment()
            .Where(dividend => listingId == null || dividend.EquityListingId == listingId)
            .Where(dividend =>
                dividend.EquityListingId != null
                && dividend.Currency != null
                && dividend.ExDate < settledBefore
                && dividend.ExDate > historyFloor
                && dividend.PriceAdjustmentUnservedTime == null
            );
        if (served != null)
        {
            var (countries, markets) = Markets(served);
            pending = pending.Where(dividend =>
                countries.Contains(dividend.Listing.MarketCountryCode)
                || markets.Contains(dividend.Listing.MarketIdentifierCode)
            );
        }
        var rows = await pending
            .Select(dividend => new
            {
                dividend.Id,
                dividend.EquityIssuerId,
                dividend.EquityListingId,
                dividend.Currency,
                ListedTicker = dividend.Listing.Ticker,
                dividend.ExDate,
                dividend.AmountPerShare,
                dividend.Source,
                dividend.SupersededPriceExDate,
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => new PriceReconciliationKey(
                row.EquityIssuerId,
                row.ListedTicker,
                row.EquityListingId.Value
            ))
            .ToDictionary(
                group => group.Key,
                group =>
                    (IReadOnlyList<PendingDividendSnapshot>)
                        group
                            .OrderBy(row => row.ExDate)
                            .ThenBy(row => row.Id)
                            .Select(row => new PendingDividendSnapshot(
                                row.Id,
                                row.ExDate,
                                row.AmountPerShare,
                                row.Source,
                                row.EquityListingId.Value,
                                row.Currency,
                                row.SupersededPriceExDate
                            ))
                            .ToList()
            );
    }

    private static (string[] Countries, string[] Markets) Markets(
        PriceReconciliationMarkets served
    ) => ([.. served.CountryCodes], [.. served.MarketIdentifierCodes]);

    private async Task<List<StockSplit>> LoadUnchangedSplits(
        PendingPriceReconciliationSeries selectedSeries,
        CancellationToken cancellationToken
    )
    {
        var selectedById = selectedSeries.Splits.ToDictionary(split => split.Id);
        var locked = await _splitRepository.GetForUpdate(selectedById.Keys, cancellationToken);

        return locked
            .Where(split =>
                split.EquityIssuerId == selectedSeries.EquityIssuerId
                && split.EquityListingId == selectedSeries.EquityListingId
                // Keep the selection and stamping predicates identical so a legacy premature
                // marker can be replaced with a post-effective marker after the provider fetch.
                && !split.IsPriceAdjustmentApplied()
            )
            .Where(split =>
            {
                if (!selectedById.TryGetValue(split.Id, out var selected))
                    return false;

                return split.EffectiveDate == selected.EffectiveDate
                    && split.EquityListingId == selected.EquityListingId
                    && split.Numerator == selected.Numerator
                    && split.Denominator == selected.Denominator
                    && split.Source == selected.Source;
            })
            .ToList();
    }

    private async Task<List<CashDividend>> LoadUnchangedDividends(
        PendingPriceReconciliationSeries selectedSeries,
        CancellationToken cancellationToken
    )
    {
        var selectedById = selectedSeries.Dividends.ToDictionary(dividend => dividend.Id);
        var locked = await _dividendRepository.GetForUpdate(selectedById.Keys, cancellationToken);

        return locked
            .Where(dividend =>
                dividend.EquityIssuerId == selectedSeries.EquityIssuerId
                && dividend.EquityListingId == selectedSeries.EquityListingId
                && (
                    dividend.PriceAdjustmentAppliedTime == null
                    || dividend.PriceAdjustmentAppliedAmountPerShare != dividend.AmountPerShare
                )
            )
            .Where(dividend =>
            {
                if (!selectedById.TryGetValue(dividend.Id, out var selected))
                    return false;

                return dividend.ExDate == selected.ExDate
                    && dividend.AmountPerShare == selected.AmountPerShare
                    && dividend.Source == selected.Source
                    && dividend.EquityListingId == selected.EquityListingId
                    && dividend.Currency == selected.Currency
                    && dividend.SupersededPriceExDate == selected.SupersededPriceExDate;
            })
            .ToList();
    }

    private async Task<List<CashDividend>> LoadResponseMatchedDividends(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CapturedDividend> priceSeriesDividends,
        DateOnly settledBefore,
        CancellationToken cancellationToken
    )
    {
        // A converted payment is in no provider's adjusted history, whatever a response lists beside its prices, so it
        // is never stamped applied and stays unserved.
        var stated = priceSeriesDividends.Where(dividend => dividend.Conversion == null).ToList();
        if (stated.Count == 0)
            return [];

        var expectedByDate = CashDividendCaptureManager
            .CombineSameDateDividends(stated)
            .Where(dividend => dividend.ExDate < settledBefore)
            .ToDictionary(dividend => dividend.ExDate);
        if (expectedByDate.Count == 0)
            return [];

        var expectedDates = expectedByDate.Keys.ToList();
        var candidateIds = await _dividendRepository
            .GetByListing(selectedSeries.EquityListingId)
            .Where(dividend =>
                expectedDates.Contains(dividend.ExDate)
                || (
                    dividend.SupersededPriceExDate.HasValue
                    && expectedDates.Contains(dividend.SupersededPriceExDate.Value)
                )
            )
            .Select(dividend => dividend.Id)
            .ToListAsync(cancellationToken);
        // Applied rows stay among the candidates so a date one of them owns is never claimed again.
        var locked = (await _dividendRepository.GetForUpdate(candidateIds, cancellationToken))
            .Where(dividend => dividend.EquityListingId == selectedSeries.EquityListingId)
            .ToList();

        var matched = locked
            .Where(IsPricePending)
            .Where(dividend =>
                dividend.ConvertedFromCurrency == null
                && expectedByDate.TryGetValue(dividend.ExDate, out var expected)
                && dividend.AmountPerShare == expected.AmountPerShare
                && dividend.Currency == expected.Currency
            )
            .ToList();
        matched.AddRange(
            MatchRecordedAliases(selectedSeries, locked, expectedByDate, settledBefore)
        );
        return matched;
    }

    // The provider's history serves some payments a few days off the declared ex-date. Retiring
    // that copy recorded its date on the surviving row, and only that explicit alias is matched
    // here, never a nearby date: a response payment on it stamps the survivor when nothing else
    // can own that payment.
    private static IEnumerable<CashDividend> MatchRecordedAliases(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CashDividend> locked,
        IReadOnlyDictionary<DateOnly, CapturedDividend> expectedByDate,
        DateOnly settledBefore
    )
    {
        var ownedDates = locked.Select(dividend => dividend.ExDate).ToHashSet();
        return locked
            .Where(dividend => dividend.SupersededPriceExDate.HasValue)
            .GroupBy(dividend => dividend.SupersededPriceExDate.GetValueOrDefault())
            .Where(claims =>
                expectedByDate.ContainsKey(claims.Key)
                && claims.Count() == 1
                && !ownedDates.Contains(claims.Key)
            )
            .Select(claims => (Dividend: claims.Single(), Expected: expectedByDate[claims.Key]))
            .Where(claim =>
                IsPricePending(claim.Dividend)
                && claim.Dividend.EquityIssuerId == selectedSeries.EquityIssuerId
                && claim.Dividend.ExDate < settledBefore
                && !expectedByDate.ContainsKey(claim.Dividend.ExDate)
                && claim.Dividend.ConvertedFromCurrency == null
                && claim.Dividend.Currency == claim.Expected.Currency
                && claim.Expected.Source == CashDividendSource.ChartFeed
                && claim.Expected.RecordDate == null
                && claim.Expected.PaymentDate == null
                && DividendEvents.IsSameAmount(
                    claim.Expected.AmountPerShare,
                    claim.Dividend.AmountPerShare
                )
            )
            .Select(claim => claim.Dividend);
    }

    private static bool IsPricePending(CashDividend dividend) =>
        dividend.PriceAdjustmentAppliedTime == null
        || dividend.PriceAdjustmentAppliedAmountPerShare != dividend.AmountPerShare;

    // A selected dividend the provider's replacement left out although it served bars past the
    // same-event window after its ex-date: refetching the same provider only repeats that answer.
    // A dividend a source has only just announced is left pending, since providers list it days late.
    private async Task<List<CashDividend>> LoadUnservedDividends(
        PendingPriceReconciliationSeries selectedSeries,
        IReadOnlyCollection<CashDividend> stamped,
        DateOnly servedThrough,
        CancellationToken cancellationToken
    )
    {
        var stampedIds = stamped.Select(dividend => dividend.Id).ToHashSet();
        return (await LoadUnchangedDividends(selectedSeries, cancellationToken))
            .Where(dividend =>
                !stampedIds.Contains(dividend.Id)
                && dividend.PriceAdjustmentUnservedTime == null
                && dividend.ExDate.AddDays(SplitEvents.SameEventWindowDays) <= servedThrough
            )
            .ToList();
    }

    private static void ApplyMarkers(
        IReadOnlyCollection<StockSplit> splits,
        IReadOnlyCollection<CashDividend> dividends,
        DateTime appliedTime
    )
    {
        foreach (var split in splits)
            split.PriceAdjustmentAppliedTime = appliedTime;

        foreach (var dividend in dividends)
        {
            dividend.PriceAdjustmentAppliedAmountPerShare = dividend.AmountPerShare;
            dividend.PriceAdjustmentAppliedTime = appliedTime;
            dividend.PriceAdjustmentUnservedTime = null;
        }
    }
}
