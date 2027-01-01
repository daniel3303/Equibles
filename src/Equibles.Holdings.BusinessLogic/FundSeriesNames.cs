using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

public static class FundSeriesNames
{
    /// <summary>
    /// The fund behind each listing its trust files under one issuer, by the class tickers SEC
    /// assigns the issuer's own series. A ticker two series claim, or none does, has no entry.
    /// </summary>
    public static async Task<IReadOnlyDictionary<(Guid IssuerId, string Ticker), string>> LoadNames(
        this FundSeriesRepository fundSeriesRepository,
        IEnumerable<(Guid IssuerId, string Ticker)> listings,
        CancellationToken cancellationToken = default
    )
    {
        var requested = listings.Where(listing => listing.Ticker != null).Distinct().ToList();
        if (requested.Count == 0)
            return new Dictionary<(Guid, string), string>();
        var series = await fundSeriesRepository
            .GetByIssuerClassTickers(
                requested.Select(listing => listing.IssuerId).Distinct().ToList(),
                requested.Select(listing => listing.Ticker).Distinct().ToList()
            )
            .Select(fund => new
            {
                fund.EquityIssuerId,
                fund.SeriesName,
                fund.ClassTickers,
            })
            .ToListAsync(cancellationToken);
        var byListing = series
            .SelectMany(fund =>
                fund.ClassTickers.Select(ticker =>
                    (IssuerId: fund.EquityIssuerId.Value, Ticker: ticker, fund.SeriesName)
                )
            )
            .ToLookup(fund => (fund.IssuerId, fund.Ticker), fund => fund.SeriesName);
        return requested
            .Select(listing => (Listing: listing, Names: byListing[listing].ToList()))
            .Where(match => match.Names.Count == 1 && !string.IsNullOrWhiteSpace(match.Names[0]))
            .ToDictionary(match => match.Listing, match => match.Names[0]);
    }
}
