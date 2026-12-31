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
                (left, right) =>
                    left.ShortVolume == right.ShortVolume
                    && left.ShortExemptVolume == right.ShortExemptVolume
                    && left.TotalVolume == right.TotalVolume
                    && left.Market == right.Market
            ),
            new EarlySymbolRows<ShortInterest>(
                dbContext,
                CompanySymbolDataset.ShortInterest,
                "short-interest",
                nameof(ShortInterest.SettlementDate),
                1,
                (left, right) =>
                    left.CurrentShortPosition == right.CurrentShortPosition
                    && left.PreviousShortPosition == right.PreviousShortPosition
                    && left.ChangeInShortPosition == right.ChangeInShortPosition
                    && left.AverageDailyVolume == right.AverageDailyVolume
                    && left.DaysToCover == right.DaysToCover
                    // Null says the flag was not read when the row was stored, not that it differs.
                    && (
                        left.SplitInCycle == null
                        || right.SplitInCycle == null
                        || left.SplitInCycle == right.SplitInCycle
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
                (left, right) =>
                    left.AtsVolume == right.AtsVolume
                    && left.AtsTradeCount == right.AtsTradeCount
                    && left.NonAtsOtcVolume == right.NonAtsOtcVolume
                    && left.NonAtsOtcTradeCount == right.NonAtsOtcTradeCount
            ),
            new EarlySymbolRows<FailToDeliver>(
                dbContext,
                CompanySymbolDataset.FailsToDeliver,
                "fails-to-deliver",
                nameof(FailToDeliver.SettlementDate),
                1,
                (left, right) => left.Quantity == right.Quantity && left.Price == right.Price
            ),
        ];
}
