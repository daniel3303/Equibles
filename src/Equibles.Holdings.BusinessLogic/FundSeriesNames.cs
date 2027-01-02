using Equibles.CommonStocks.Data.Helpers;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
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

    internal static async Task<IReadOnlyDictionary<HolderSecurityKey, string>> LoadHoldingNames(
        this FundSeriesRepository fundSeriesRepository,
        IEnumerable<HolderSecurityKey> holdings,
        CancellationToken cancellationToken
    )
    {
        var requested = holdings.Where(key => key.ListedTicker != null).ToHashSet();
        if (requested.Count == 0)
            return new Dictionary<HolderSecurityKey, string>();

        var issuerIds = requested.Select(key => (Guid?)key.IssuerId).Distinct().ToArray();
        var tickers = requested.Select(key => key.ListedTicker).Distinct().ToArray();
        var series = await fundSeriesRepository
            .GetAll()
            .Where(fund =>
                fund.EquityIssuerId != null
                && issuerIds.Contains(fund.EquityIssuerId)
                && (
                    fund.ClassTickers.Any(ticker => tickers.Contains(ticker))
                    || fund.ClassTickers.Count == 0 && fund.SeriesId != ""
                )
            )
            .Select(fund => new
            {
                fund.Id,
                IssuerId = fund.EquityIssuerId ?? Guid.Empty,
                IssuerCik = fund.Issuer.Cik,
                fund.RegistrantCik,
                fund.SeriesId,
                fund.SeriesName,
                fund.ClassTickers,
            })
            .ToListAsync(cancellationToken);
        var claims = series
            .SelectMany(fund =>
                fund.ClassTickers.Select(ticker =>
                    (Key: new HolderSecurityKey(fund.IssuerId, ticker), fund.Id, fund.SeriesName)
                )
            )
            .ToList();

        // N-CEN can supply a ticker for a series missing SEC class tickers. Match the report's
        // registrant as well as its series ID so a report filed by a different owner cannot name it.
        var annualSeries = series
            .Where(fund => fund.ClassTickers.Count == 0)
            .Select(fund =>
            {
                var ownerCik = CikNormalizer.Canonicalize(fund.IssuerCik);
                var seriesCik = CikNormalizer.Canonicalize(fund.RegistrantCik);
                var cik =
                    ownerCik == null || seriesCik == null || ownerCik == seriesCik
                        ? ownerCik ?? seriesCik
                        : null;
                return (Cik: cik, Fund: fund);
            })
            .Where(row => row.Cik != null)
            .ToLookup(row => (row.Cik, row.Fund.SeriesId), row => row.Fund);
        if (annualSeries.Count != 0)
        {
            var listings = await fundSeriesRepository
                .GetLatestExchangeListings(
                    annualSeries.Select(group => group.Key.Cik).Distinct().ToArray(),
                    annualSeries.Select(group => group.Key.SeriesId).Distinct().ToArray(),
                    tickers
                )
                .Select(listing => new
                {
                    listing.FundReport.RegistrantCik,
                    listing.FundReport.SeriesId,
                    listing.Ticker,
                })
                .ToListAsync(cancellationToken);
            claims.AddRange(
                listings.SelectMany(listing =>
                    annualSeries[(listing.RegistrantCik, listing.SeriesId)]
                        .Select(fund =>
                            (
                                new HolderSecurityKey(
                                    fund.IssuerId,
                                    TickerNormalizer.NormalizeDashListed(listing.Ticker)
                                ),
                                fund.Id,
                                fund.SeriesName
                            )
                        )
                )
            );
        }

        return claims
            .Where(claim => requested.Contains(claim.Key))
            .Distinct()
            .GroupBy(claim => claim.Key, claim => claim.SeriesName)
            .Where(group => group.Count() == 1 && !string.IsNullOrWhiteSpace(group.Single()))
            .ToDictionary(group => group.Key, group => group.Single());
    }
}
