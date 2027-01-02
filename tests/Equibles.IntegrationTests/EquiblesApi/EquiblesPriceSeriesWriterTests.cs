using Equibles.CommonStocks.Data.Models;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.EquiblesApi;

// Bars the account serves without their open: kept as stated when the rest of the bar is sound, refused otherwise.
[Collection(ParadeDbCollection.Name)]
public class EquiblesPriceSeriesWriterTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private EquiblesPriceSeriesWriter Writer() =>
        new(new EquityDailyStockPriceRepository(DbContext));

    [Fact]
    public async Task ReplaceSeries_WithheldOpens_StoresOnlySoundBarsWithANullOpen()
    {
        var listing = await SeedListing();

        var stored = await Writer()
            .ReplaceSeries(
                listing,
                [
                    Bar(7, 10m, 11m, 9m, 10.5m),
                    Bar(6, null, 11m, 9m, 10.5m),
                    Bar(5, null, 10m, 10m, 10m),
                    Bar(4, null, 11m, 9m, 10.5m, volume: 0),
                    Bar(3, null, 11m, 9m, 11.05m),
                    Bar(2, null, 11m, 0m, 10.5m),
                ],
                CancellationToken.None
            );

        stored.Should().Be(3);
        (await Stored(listing))
            .Select(price => (price.Date, price.Open, price.High, price.Low, price.Close))
            .Should()
            .Equal(
                (Today.AddDays(-7), 10m, 11m, 9m, 10.5m),
                (Today.AddDays(-6), null, 11m, 9m, 10.5m),
                (Today.AddDays(-5), null, 10m, 10m, 10m)
            );
    }

    [Fact]
    public async Task MergeRecent_AnOpenTheAccountNowWithholds_IsClearedWithoutARestatement()
    {
        var listing = await SeedListing();
        await Writer()
            .ReplaceSeries(listing, [Bar(3, 10m, 11m, 9m, 10.5m)], CancellationToken.None);

        var merge = await Writer()
            .MergeRecent(listing, [Bar(3, null, 11m, 9m, 10.5m)], CancellationToken.None);

        merge.Should().Be(new RecentBarsMerge(0, false));
        var row = (await Stored(listing)).Single();
        row.Open.Should().BeNull();
        (row.High, row.Low, row.Close, row.Volume).Should().Be((11m, 9m, 10.5m, 1_000L));
    }

    private static EquiblesDailyBar Bar(
        int daysAgo,
        decimal? open,
        decimal high,
        decimal low,
        decimal close,
        long volume = 1_000
    ) =>
        new()
        {
            Date = Today.AddDays(-daysAgo),
            Open = open,
            High = high,
            Low = low,
            Close = close,
            AdjustedClose = close,
            Volume = volume,
        };

    private async Task<EquityListing> SeedListing()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193"
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer.Presentation.Listing;
    }

    private Task<List<EquityDailyStockPrice>> Stored(EquityListing listing) =>
        DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .Where(price => price.EquityListingId == listing.Id)
            .OrderBy(price => price.Date)
            .ToListAsync();
}
