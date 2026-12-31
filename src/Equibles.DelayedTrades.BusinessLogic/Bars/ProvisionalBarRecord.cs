using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Equibles.DelayedTrades.Data.Models;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;

namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// The durable owner of one provisionally inserted daily bar (DelayedTradeDataset.ProvisionalBar), saved with it. It
// names the price row by id and stamps its listing, source key and figures, so a row another writer took over, rekeyed,
// replaced or restated is no longer ours. FileBytes holds the adjusted close as left, in the store's ten-thousandths: one
// another writer has changed since bars a withdrawal for good, while a correction still carries its factor.
public static class ProvisionalBarRecord
{
    public static DelayedTradeImportPartition Of(
        LatestDelayedTrade reading,
        EquityDailyStockPrice price
    ) =>
        new()
        {
            Dataset = DelayedTradeDataset.ProvisionalBar,
            PartitionDate = price.Date,
            ScopeKey = DelayedTradeDataset.ProvisionalBarScope(reading.MarketCode, price.Id),
            SourceUrl = reading.SourceUrl,
            TermsUrl = reading.TermsUrl,
            FileSha256 = Stamp(price),
            FileBytes = Adjustment(price),
        };

    public static Guid PriceId(DelayedTradeImportPartition record) =>
        Guid.ParseExact(record.ScopeKey[(record.ScopeKey.LastIndexOf(':') + 1)..], "N");

    public static bool Owns(DelayedTradeImportPartition record, EquityDailyStockPrice price) =>
        VenuePriceSource.IsVenueOwned(price)
        && record.ScopeKey.EndsWith($":{price.Id:N}", StringComparison.Ordinal)
        && record.PartitionDate == price.Date
        && record.FileSha256 == Stamp(price);

    // Whether the adjusted close too is still the one this lane wrote; only then may the row be withdrawn.
    public static bool OwnsAdjustment(
        DelayedTradeImportPartition record,
        EquityDailyStockPrice price
    ) => record.FileBytes == Adjustment(price);

    // The file being settled wrote or confirmed the bar. The record stays: a later file can still correct or cancel it.
    public static void Confirm(
        DelayedTradeImportPartition record,
        EquityDailyStockPrice price,
        bool ownsAdjustment
    )
    {
        record.FileSha256 = Stamp(price);
        record.FileBytes = ownsAdjustment ? Adjustment(price) : AdjustedElsewhere;
        record.MatchedCount = 1;
    }

    private const long AdjustedElsewhere = -1;

    private static long Adjustment(EquityDailyStockPrice price) =>
        (long)(price.AdjustedClose * 10_000m);

    private static string Stamp(EquityDailyStockPrice price) =>
        Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{price.EquityListingId:N}|{price.SourceTicker}|{price.Open:0.0000}|{price.High:0.0000}|{price.Low:0.0000}|{price.Close:0.0000}|{price.Volume}"
                    )
                )
            )
        );
}
