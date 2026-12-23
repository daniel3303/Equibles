using System.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// Judges stored payments and refused ones against the closes as they stand now. Prices arrive after a payment does, and
/// a split restates them, so what <see cref="CashDividendCaptureManager"/> decided at capture is asked again here; the
/// host runs it on a schedule.
/// </summary>
[Service]
public class CashDividendPriceReview
{
    private readonly CashDividendRepository _dividendRepository;
    private readonly EquityIssuerRepository _stockRepository;
    private readonly CashDividendCaptureManager _captureManager;

    public CashDividendPriceReview(
        CashDividendRepository dividendRepository,
        EquityIssuerRepository stockRepository,
        CashDividendCaptureManager captureManager
    )
    {
        _dividendRepository = dividendRepository;
        _stockRepository = stockRepository;
        _captureManager = captureManager;
    }

    /// <summary>
    /// Moves the stored payments of the span that the prices contradict to the refusals and returns how many moved. A
    /// chart payment with a stated record or payment date stays: a chart states none, so another source declared a
    /// payment that day, and the capture compares the two amounts when that source states it again.
    /// </summary>
    public async Task<int> RefuseStored(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default
    )
    {
        var suspects = await _dividendRepository
            .GetNotBelowPreviousClose(startDate, endDate)
            .Select(dividend => new
            {
                dividend.Id,
                dividend.EquityIssuerId,
                ListingId = dividend.EquityListingId.Value,
            })
            .ToListAsync(cancellationToken);
        var moved = 0;
        foreach (
            var group in suspects.GroupBy(dividend => (dividend.EquityIssuerId, dividend.ListingId))
        )
            moved += await RefuseStored(
                group.Key.EquityIssuerId,
                group.Key.ListingId,
                group.Select(dividend => dividend.Id).ToList(),
                cancellationToken
            );
        return moved;
    }

    /// <summary>Captures again each refused payment the prices now allow, or that a second source has come to state, and
    /// returns how many changes the captures made.</summary>
    public async Task<int> RestoreAllowed(CancellationToken cancellationToken = default)
    {
        var listings = await _dividendRepository
            .GetRefusals()
            .Select(refusal => new
            {
                refusal.EquityIssuerId,
                refusal.EquityListingId,
                refusal.Listing.Ticker,
                refusal.Listing.Active,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var changes = 0;
        foreach (var listing in listings)
        {
            var refusals = await _dividendRepository
                .GetRefusalsByListing(listing.EquityListingId)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            // One capture takes one source per ex-date, and judges each payment as it judged it first.
            foreach (var source in refusals.GroupBy(refusal => refusal.Source))
            {
                var payments = source.Select(CashDividendRefusals.AsCaptured).ToList();
                changes += listing.Active
                    ? await _captureManager.CaptureForListing(
                        listing.EquityIssuerId,
                        listing.EquityListingId,
                        listing.Ticker,
                        payments,
                        cancellationToken
                    )
                    : await _captureManager.CaptureForRetiredListing(
                        listing.EquityIssuerId,
                        listing.EquityListingId,
                        listing.Ticker,
                        payments,
                        cancellationToken
                    );
            }
        }
        return changes;
    }

    private async Task<int> RefuseStored(
        Guid issuerId,
        Guid listingId,
        IReadOnlyCollection<Guid> dividendIds,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await _dividendRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        // The capture's own locks, in its order: nothing restates a payment between the judgement and the move.
        await _stockRepository.BeginDirectoryIdentityWrite(cancellationToken);
        var issuer = await _stockRepository.GetForUpdate(issuerId, cancellationToken);
        var listing = issuer
            ?.Securities.SelectMany(security => security.Listings)
            .SingleOrDefault(candidate => candidate.Id == listingId);
        if (listing == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }

        var refusals = await _dividendRepository
            .GetRefusalsByListing(listingId)
            .ToListAsync(cancellationToken);
        var suspects = (await _dividendRepository.GetForUpdate(dividendIds, cancellationToken))
            .Where(row =>
                row.EquityListingId == listingId
                && row.ConvertedFromCurrency == null
                && CashDividendPriceWitness.IsJudged(row.Source)
                && !(
                    row.Source == CashDividendSource.ChartFeed
                    && (row.RecordDate != null || row.PaymentDate != null)
                )
                && !refusals.Any(refusal =>
                    refusal.ExDate == row.ExDate
                    && refusal.Source != row.Source
                    && DividendEvents.IsSameAmount(refusal.AmountPerShare, row.AmountPerShare)
                )
            )
            .ToList();
        var prices = await CashDividendPriceWitness.Read(
            _dividendRepository,
            listing,
            suspects.Select(row => row.ExDate).ToList(),
            cancellationToken
        );
        var refused = new List<CashDividend>();
        foreach (var row in suspects)
        {
            if (prices.Contradiction(row.ExDate, row.AmountPerShare, row.Currency) is not { } close)
                continue;
            CashDividendRefusals.Keep(
                _dividendRepository,
                refusals,
                issuerId,
                listingId,
                CashDividendRefusals.AsCaptured(row),
                close
            );
            refused.Add(row);
        }
        _dividendRepository.Delete(refused);
        await _dividendRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return refused.Count;
    }
}
