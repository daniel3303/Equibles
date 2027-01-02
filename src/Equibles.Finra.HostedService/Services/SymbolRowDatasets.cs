using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Contracts;
using Equibles.Finra.Repositories;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>The four tables filed by symbol, as every rule for a reused symbol reads and writes them.</summary>
internal static class SymbolRowDatasets
{
    public static IReadOnlyList<IEarlySymbolRows> Create(
        DbContext dbContext,
        ShortInterestSettlementRepository settlements
    ) =>
        [
            new EarlySymbolRows<DailyShortVolume>(
                dbContext,
                CompanySymbolDataset.DailyShortVolume,
                "daily short-volume",
                nameof(DailyShortVolume.Date),
                1,
                pair =>
                    pair.Left.ShortVolume == pair.Right.ShortVolume
                    && pair.Left.ShortExemptVolume == pair.Right.ShortExemptVolume
                    && pair.Left.TotalVolume == pair.Right.TotalVolume
                    && pair.Left.Market == pair.Right.Market
            ),
            new EarlySymbolRows<ShortInterest>(
                dbContext,
                CompanySymbolDataset.ShortInterest,
                "short-interest",
                nameof(ShortInterest.SettlementDate),
                1,
                pair =>
                    pair.Left.CurrentShortPosition == pair.Right.CurrentShortPosition
                    && pair.Left.PreviousShortPosition == pair.Right.PreviousShortPosition
                    && pair.Left.ChangeInShortPosition == pair.Right.ChangeInShortPosition
                    && pair.Left.AverageDailyVolume == pair.Right.AverageDailyVolume
                    && pair.Left.DaysToCover == pair.Right.DaysToCover
                    // Null says the flag was not read when the row was stored, not that it differs.
                    && (
                        pair.Left.SplitInCycle == null
                        || pair.Right.SplitInCycle == null
                        || pair.Left.SplitInCycle == pair.Right.SplitInCycle
                    ),
                // The import leaves a row with an extension to the writer that owns its dated evidence,
                // and could not file it again.
                row => row.OtcExtensionId == null,
                settlements.Record
            ),
            new EarlySymbolRows<OffExchangeVolume>(
                dbContext,
                CompanySymbolDataset.OffExchangeVolume,
                "weekly off-exchange",
                nameof(OffExchangeVolume.WeekStartDate),
                7,
                pair =>
                    pair.Left.AtsVolume == pair.Right.AtsVolume
                    && pair.Left.AtsTradeCount == pair.Right.AtsTradeCount
                    && pair.Left.NonAtsOtcVolume == pair.Right.NonAtsOtcVolume
                    && pair.Left.NonAtsOtcTradeCount == pair.Right.NonAtsOtcTradeCount
            ),
            new EarlySymbolRows<FailToDeliver>(
                dbContext,
                CompanySymbolDataset.FailsToDeliver,
                "fails-to-deliver",
                nameof(FailToDeliver.SettlementDate),
                1,
                pair =>
                    pair.Left.Quantity == pair.Right.Quantity && pair.Left.Price == pair.Right.Price
            ),
        ];
}
