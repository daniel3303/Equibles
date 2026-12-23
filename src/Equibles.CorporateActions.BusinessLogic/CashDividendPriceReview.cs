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
/// host runs it on a schedule. Each listing starts from an empty change tracker, so a caller saves its own work first.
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
    /// Moves the stored payments of the span that the prices contradict to the refusals and returns how many moved. One
    /// a second source states with the same amount stays, whatever dates either gave.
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
                ListingId = dividend.Listing.Id,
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
        var refusedListings = await _dividendRepository
            .GetRefusals()
            .Select(refusal => new
            {
                refusal.EquityIssuerId,
                refusal.EquityListingId,
                refusal.Source,
                refusal.Listing.Ticker,
                refusal.Listing.Active,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var changes = 0;
        // One capture takes one source per ex-date. It reads that source's refusals itself, under its lock, so what this
        // loop read earlier, or an earlier capture left tracked, never decides a payment.
        foreach (var refused in refusedListings)
        {
            _dividendRepository.ClearChangeTracker();
            changes += await _captureManager.CaptureRefused(
                refused.EquityIssuerId,
                refused.EquityListingId,
                refused.Ticker,
                retired: !refused.Active,
                refused.Source,
                cancellationToken
            );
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
        _dividendRepository.ClearChangeTracker();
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
                && !IsConfirmed(row, refusals)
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
            CashDividendRefusals.KeepStored(
                _dividendRepository,
                refusals,
                issuerId,
                listingId,
                row,
                close
            );
            // The row may hold the only copy of what the other source stated, which can still confirm a later correction.
            if (
                row.SecondSourceAmountPerShare is { } second
                && prices.Contradiction(row.ExDate, second, row.Currency) is { } secondClose
                && !refusals.Any(refusal =>
                    refusal.ExDate == row.ExDate && refusal.Source != row.Source
                )
            )
                CashDividendRefusals.Keep(
                    _dividendRepository,
                    refusals,
                    issuerId,
                    listingId,
                    CashDividendRefusals.SecondStatement(row, second),
                    secondClose
                );
            refused.Add(row);
        }
        _dividendRepository.Delete(refused);
        await _dividendRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return refused.Count;
    }

    // Both sources must still state the amount: a refusal the row's own source has that day is a later statement of
    // another one.
    private static bool IsConfirmed(
        CashDividend row,
        IReadOnlyCollection<CashDividendRefusal> refusals
    )
    {
        // A chart states no dates, so on a row stored before second amounts were kept a date shows that another source
        // declared a payment that day, of an amount nobody recorded. That row waits until a source states its amount
        // again.
        if (
            row.SecondSourceAmountPerShare == null
            && row.Source == CashDividendSource.ChartFeed
            && (row.RecordDate != null || row.PaymentDate != null)
        )
            return true;
        var ofTheDay = refusals.Where(refusal => refusal.ExDate == row.ExDate).ToList();
        return !ofTheDay.Any(refusal => refusal.Source == row.Source)
            && (
                row.SecondSourceAmountPerShare is { } second
                    && DividendEvents.IsSameAmount(second, row.AmountPerShare)
                || ofTheDay.Any(refusal =>
                    DividendEvents.IsSameAmount(refusal.AmountPerShare, row.AmountPerShare)
                )
            );
    }
}
