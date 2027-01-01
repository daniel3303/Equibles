using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Judges each row's filed price against the issuer's stored bar of its day. Filers type totals or
/// share counts into the per-share field and EDGAR does not check it. The stored bars are on
/// today's split basis and the filed price on its day's, so the judgement carries the splits. A row
/// without a bar yet, or with an unsettled split basis, stays pending (null) for the backfill.
/// </summary>
internal sealed class InsiderRowPricing
{
    private const int CloseLookbackDays = 10;

    private readonly EquityDailyStockPriceRepository _dailyStockPriceRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly InsiderTransactionPriceValidator _validator;

    public InsiderRowPricing(
        EquityDailyStockPriceRepository dailyStockPriceRepository,
        StockSplitRepository stockSplitRepository,
        InsiderTransactionPriceValidator validator
    )
    {
        _dailyStockPriceRepository = dailyStockPriceRepository;
        _stockSplitRepository = stockSplitRepository;
        _validator = validator;
    }

    /// <summary>Judges one issuer's rows from their as-filed price; returns how many it repaired.</summary>
    public async Task<int> Apply(
        IReadOnlyCollection<InsiderTransaction> rows,
        Guid issuerId,
        string primaryTicker,
        IReadOnlyCollection<string> secondaryTickers
    )
    {
        if (rows.Count == 0)
            return 0;

        var minDate = rows.Min(row => row.TransactionDate).AddDays(-CloseLookbackDays);
        var maxDate = rows.Max(row => row.TransactionDate);
        var bars = await _dailyStockPriceRepository
            .GetPrimarySeries()
            .Where(p =>
                p.Listing.Security.EquityIssuerId == issuerId
                && p.Date >= minDate
                && p.Date <= maxDate
                && p.Volume > 0
            )
            .Select(p => new
            {
                p.Date,
                p.Close,
                p.Low,
                p.High,
            })
            .OrderByDescending(p => p.Date)
            .ToListAsync();
        var splits = await _stockSplitRepository
            .GetEffectiveByStock(issuerId, DateOnly.FromDateTime(DateTime.UtcNow))
            .ToListAsync();

        var repaired = 0;
        foreach (var row in rows)
        {
            var barRow = bars.FirstOrDefault(bar => bar.Date <= row.TransactionDate);
            var evaluation = _validator.Evaluate(
                row.ReportedPricePerShare,
                row.Shares,
                row.SecurityKind,
                row.SecurityTitle,
                InsiderDailyBars.Build(
                    barRow?.Close,
                    barRow?.Low,
                    barRow?.High,
                    row.TransactionDate,
                    splits,
                    primaryTicker,
                    secondaryTickers
                ),
                row.Notes,
                row.UnderlyingShares,
                row.ExercisePrice
            );
            row.PricePerShare = evaluation.EffectivePrice;
            row.IsPriceValid = evaluation.IsPriceValid;
            row.PriceWasRepaired = evaluation.WasRepaired;
            if (evaluation.WasRepaired)
                repaired++;
        }
        return repaired;
    }
}
