using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.EquiblesApi.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.HostedService.Services;

/// <summary>
/// Company websites the Equibles account's stock profile names, kept from the sync's monthly profile read
/// (<c>EquiblesPriceSeries.Website</c>), so asking costs no request. Lowest priority: it only sees the stocks the
/// filings and Wikidata left without a website, and the discovery worker probes each candidate before storing it.
/// </summary>
public class EquiblesAccountWebsiteSource(EquiblesPriceSeriesRepository seriesRepository)
    : IWebsiteSource
{
    public int Priority => 30;

    public string Name => "Equibles account profile";

    public async Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = stocks.Select(stock => stock.Id).ToList();
        var rows = await seriesRepository
            .GetAll()
            .Where(series =>
                series.Website != null && issuerIds.Contains(series.Listing.Security.EquityIssuerId)
            )
            .Select(series => new
            {
                series.Listing.Security.EquityIssuerId,
                series.Website,
                Primary = series.Listing.Presentation != null,
            })
            .ToListAsync(cancellationToken);
        // A company mirrored on several listings names its site once per listing; its primary listing's read wins.
        return rows.GroupBy(row => row.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(row => row.Primary).First().Website
            );
    }
}
