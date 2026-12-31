using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Equibles.DelayedTrades.Data.Models;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;

namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// The durable owner of one provisionally inserted daily bar (DelayedTradeDataset.ProvisionalBar), saved with it. It
// names the price row by id and stamps the figures it was left with, so a row another writer took over, replaced or
// restated is no longer provably ours.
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
        };

    public static Guid PriceId(DelayedTradeImportPartition record) =>
        Guid.ParseExact(record.ScopeKey[(record.ScopeKey.LastIndexOf(':') + 1)..], "N");

    public static bool Owns(DelayedTradeImportPartition record, EquityDailyStockPrice price) =>
        VenuePriceSource.IsVenueOwned(price)
        && record.ScopeKey.EndsWith($":{price.Id:N}", StringComparison.Ordinal)
        && record.PartitionDate == price.Date
        && record.FileSha256 == Stamp(price);

    // A file of the session wrote or confirmed the bar. Once that file was the venue's own the bar is settled like any
    // other; the record stays, as a later correction still has to carry the bar's adjustment.
    public static void Confirm(
        DelayedTradeImportPartition record,
        EquityDailyStockPrice price,
        bool authoritative
    )
    {
        record.FileSha256 = Stamp(price);
        if (authoritative)
            record.MatchedCount = 1;
        else
            record.BarsRederived = 1;
    }

    private static string Stamp(EquityDailyStockPrice price) =>
        Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{price.Open:0.0000}|{price.High:0.0000}|{price.Low:0.0000}|{price.Close:0.0000}|{price.Volume}"
                    )
                )
            )
        );
}
