using System.Text.Json;
using System.Text.Json.Nodes;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services;
using Equibles.Integrations.Euronext;
using Equibles.UnitTests.Euronext;

namespace Equibles.UnitTests.EquityMarkets;

// Contract: a Euronext market's product list becomes that market's product rows only; the currency is the list's own
// token, a row on a venue the catalog does not store is counted as excluded, and the issuer is FIRDS's LEI, never
// Euronext's issuer code, which names the sponsor of many funds.
public class EuronextExchangeTradedProductSourceTests
{
    private static Task<string> Fixture(string market, string name) =>
        File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Euronext", "Etfs", market, name)
        );

    private static EquityMarket Amsterdam => EquityMarketCatalog.TryGet("euronext-amsterdam");

    private static async Task<(
        EquityMarketDirectorySnapshot Snapshot,
        EuronextDirectoryTestHandler Handler
    )> Capture(string body)
    {
        var handler = new EuronextDirectoryTestHandler([
            await Fixture("Amsterdam", "directory.html"),
            body,
        ]);
        var source = new EuronextExchangeTradedProductSource(
            new EuronextDirectoryClient(new HttpClient(handler))
        );
        return (await source.CaptureProducts(Amsterdam, CancellationToken.None), handler);
    }

    [Theory]
    [InlineData("euronext-paris", true)]
    [InlineData("euronext-amsterdam", true)]
    [InlineData("euronext-brussels", true)]
    [InlineData("euronext-oslo", true)]
    [InlineData("euronext-dublin", false)]
    [InlineData("euronext-lisbon", false)]
    [InlineData("euronext-milan", false)]
    [InlineData("xetra", false)]
    public void Supports_OnlyMarketsWhoseProductListIsRead(string code, bool supported)
    {
        var source = new EuronextExchangeTradedProductSource(
            new EuronextDirectoryClient(new HttpClient())
        );

        source.Supports(EquityMarketCatalog.TryGet(code)).Should().Be(supported);
    }

    [Fact]
    public async Task CaptureProducts_StatesTheMarketsOwnLinesWithTheListsCurrencyToken()
    {
        var (snapshot, _) = await Capture(await Fixture("Amsterdam", "etfs.json"));

        snapshot.EvidenceSource.Should().Be("euronext-amsterdam-etf-list-v1");
        snapshot.SourceUrl.Should().Be(EuronextMarket.Amsterdam.ProductDirectoryUrl);
        snapshot.Excluded.Should().Be(0);
        snapshot
            .Rows.Select(row => (row.Symbol, row.MarketIdentifierCode, row.ReportedCurrency))
            .Should()
            .Equal(
                ("EPRU", "XAMC", "USD"),
                ("BEEC", "XAMC", "CZK"),
                ("ITAY", "XAMS", "EUR"),
                ("CBUG", "XAMC", "GBP"),
                ("SPYL", "XAMS", "EUR"),
                ("SEMNO", "XAMC", null)
            );
        snapshot.Rows.Should().OnlyContain(row => row.StatedPrimaryMarketIdentifierCode == null);
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload.RootElement.GetProperty("SiblingMarketRows").GetInt32().Should().Be(1);
        payload.RootElement.GetProperty("TotalRecords").GetInt32().Should().Be(7);
    }

    [Fact]
    public async Task CaptureProducts_CountsALineOnAVenueTheCatalogDoesNotStore()
    {
        var root = JsonNode.Parse(await Fixture("Amsterdam", "etfs.json"));
        root["aaData"][0][0] = root["aaData"]
            [0][0]
            .GetValue<string>()
            .Replace("LU1437018838-XAMC", "LU1437018838-ALXA");

        var (snapshot, _) = await Capture(root.ToJsonString());

        snapshot.Excluded.Should().Be(1);
        snapshot.Rows.Should().HaveCount(5).And.NotContain(row => row.Symbol == "EPRU");
    }

    [Fact]
    public async Task Resolve_TakesTheIssuerFromFirdsAndTheCurrencyFromTheList()
    {
        var (snapshot, handler) = await Capture(await Fixture("Amsterdam", "etfs.json"));
        var spyl = snapshot.Rows.Single(row => row.Symbol == "SPYL");
        var source = new EuronextExchangeTradedProductSource(
            new EuronextDirectoryClient(new HttpClient(handler))
        );
        var firds = new FirdsInstrumentRecord
        {
            Authority = "ESMA",
            Isin = "IE000XZSV718",
            Mic = "XAMS",
            Lei = "549300F1TODGOV4WQV40",
            Cfi = "CEOGES",
            Currency = "USD",
        };

        var product = await source.Resolve(Amsterdam, spyl, firds, CancellationToken.None);

        product.SourceIssuerIdentifier.Should().Be("549300F1TODGOV4WQV40");
        product
            .ReportedCurrency.Should()
            .Be("EUR", "FIRDS's notional currency is not the quoted line's");
        product.SourceUrl.Should().Be(spyl.SourceUrl);
        handler
            .Requests.Should()
            .HaveCount(2, "the list is the product record; no page is fetched per row");
        firds.Lei = null;
        var unresolved = () => source.Resolve(Amsterdam, spyl, firds, CancellationToken.None);
        await unresolved.Should().ThrowAsync<InvalidDataException>();
    }
}
