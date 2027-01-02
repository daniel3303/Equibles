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
    public Task<int> RefuseStored(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default
    ) => RefuseStored(startDate, endDate, null, cancellationToken);

    /// <summary>Reviews stored payments with the host's optional listing, admission and write callbacks.</summary>
    public async Task<int> RefuseStored(
        DateOnly startDate,
        DateOnly endDate,
        CashDividendPriceReviewHooks hooks,
        CancellationToken cancellationToken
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
            moved += await ReviewListing(
                group.Key.ListingId,
                hooks,
                () =>
                    RefuseStored(
                        group.Key.EquityIssuerId,
                        group.Key.ListingId,
                        group.Select(dividend => dividend.Id).ToList(),
                        hooks,
                        cancellationToken
                    ),
                cancellationToken
            );
        return moved;
    }

    /// <summary>Captures again each refused payment the prices now allow, or that a second source has come to state, and
    /// returns how many changes the captures made.</summary>
    public Task<int> RestoreAllowed(CancellationToken cancellationToken = default) =>
        RestoreAllowed(null, cancellationToken);

    /// <summary>Reviews refused payments with the host's optional listing lease and source admission.</summary>
    public async Task<int> RestoreAllowed(
        CashDividendPriceReviewHooks hooks,
        CancellationToken cancellationToken
    )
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
            changes += await ReviewListing(
                refused.EquityListingId,
                hooks,
                () =>
                    _captureManager.CaptureRefused(
                        refused.EquityIssuerId,
                        refused.EquityListingId,
                        refused.Ticker,
                        retired: !refused.Active,
                        refused.Source,
                        cancellationToken,
                        hooks?.RestoreAdmission
                    ),
                cancellationToken
            );
        return changes;
    }

    private async Task<int> ReviewListing(
        Guid listingId,
        CashDividendPriceReviewHooks hooks,
        Func<Task<int>> review,
        CancellationToken cancellationToken
    )
    {
        var acquire = hooks?.AcquireListingLease;
        await using var lease =
            acquire == null ? null : await acquire(listingId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (acquire != null && lease == null)
            return 0;

        _dividendRepository.ClearChangeTracker();
        try
        {
            return await review();
        }
        catch
        {
            // A retry must start with the committed rows, including any host writes flushed by the callback.
            _dividendRepository.ClearChangeTracker();
            throw;
        }
    }

    private async Task<int> RefuseStored(
        Guid issuerId,
        Guid listingId,
        IReadOnlyCollection<Guid> dividendIds,
        CashDividendPriceReviewHooks hooks,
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
            if (
                hooks?.AllowRefusal is { } allowRefusal
                && !await allowRefusal(listing, row, cancellationToken)
            )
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
        if (refused.Count > 0 && hooks?.BeforeRefusalCommit is { } beforeCommit)
            await beforeCommit(listing, refused, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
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
        var ofTheDay = refusals.Where(refusal => refusal.ExDate == row.ExDate).ToList();
        if (ofTheDay.Any(refusal => refusal.Source == row.Source))
            return false;
        // A chart states no dates, so on a row stored before second amounts were kept a date shows that another source
        // declared a payment that day, of an amount nobody recorded. That row waits until a source states its amount
        // again.
        if (
            row.SecondSourceAmountPerShare == null
            && row.Source == CashDividendSource.ChartFeed
            && (row.RecordDate != null || row.PaymentDate != null)
        )
            return true;
        return row.SecondSourceAmountPerShare is { } second
                && DividendEvents.IsSameAmount(second, row.AmountPerShare)
            || ofTheDay.Any(refusal =>
                DividendEvents.IsSameAmount(refusal.AmountPerShare, row.AmountPerShare)
            );
    }
}
