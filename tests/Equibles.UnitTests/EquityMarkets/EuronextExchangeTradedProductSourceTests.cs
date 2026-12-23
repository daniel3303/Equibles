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
    )> Capture(string body, string folder = "Amsterdam")
    {
        var handler = new EuronextDirectoryTestHandler([
            await Fixture(folder, "directory.html"),
            body,
        ]);
        var source = new EuronextExchangeTradedProductSource(
            new EuronextDirectoryClient(new HttpClient(handler))
        );
        var market = EquityMarketCatalog.TryGet("euronext-" + folder.ToLowerInvariant());
        return (await source.CaptureProducts(market, CancellationToken.None), handler);
    }

    [Theory]
    [InlineData("euronext-paris", true)]
    [InlineData("euronext-amsterdam", true)]
    [InlineData("euronext-brussels", true)]
    [InlineData("euronext-oslo", true)]
    [InlineData("euronext-dublin", false)]
    [InlineData("euronext-lisbon", false)]
    [InlineData("euronext-milan", true)]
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

    // A row no read list claims (here a line linked to one of Amsterdam's share-only venues) is a line no pass carries,
    // so it is excluded and counted rather than dropped as another market's.
    [Fact]
    public async Task CaptureProducts_ExcludesAndCountsARowNoReadListClaims()
    {
        var root = JsonNode.Parse(await Fixture("Amsterdam", "etfs.json"));
        root["aaData"][2][0] = root["aaData"]
            [2][0]
            .GetValue<string>()
            .Replace("LU0192223062-XPAR", "LU0192223062-TNLA");

        var (snapshot, _) = await Capture(root.ToJsonString());

        (snapshot.Excluded, snapshot.Rows.Count, snapshot.ProvesNoListing)
            .Should()
            .Be((1, 6, false));
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        (
            payload.RootElement.GetProperty("SiblingMarketRows").GetInt32(),
            payload.RootElement.GetProperty("UnclaimedRows").GetInt32()
        )
            .Should()
            .Be((0, 1));
    }

    // Brussels's list with its two own lines gone states only lines Amsterdam's and Paris's own lists state, which proves
    // Brussels lists none; one row no read list claims leaves that unproven.
    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 1)]
    public async Task CaptureProducts_ProvesNoListingOnlyWhenEveryRowIsAReadMarketsLine(
        bool unclaimedRow,
        bool proves,
        int excluded
    )
    {
        var root = JsonNode.Parse(await Fixture("Brussels", "etfs.json"));
        var rows = root["aaData"].AsArray();
        foreach (var own in rows.Where(row => row[0].GetValue<string>().Contains("-XBRU")).ToList())
            rows.Remove(own);
        root["iTotalRecords"] = rows.Count;
        root["iTotalDisplayRecords"] = rows.Count;
        if (unclaimedRow)
            rows[0][0] = rows[0][0].GetValue<string>().Replace("-XPAR\"", "-XLIS\"");

        var (snapshot, _) = await Capture(root.ToJsonString(), "Brussels");

        snapshot.Rows.Should().BeEmpty();
        (snapshot.ProvesNoListing, snapshot.Excluded).Should().Be((proves, excluded));
    }

    // Milan's list is its ETFplus lines, a segment the catalog's Milan market stores, so every row is carried with the
    // list's own currency token (none for a line not yet traded) and none is excluded.
    [Fact]
    public async Task CaptureProducts_CarriesEveryMilanEtfplusLine()
    {
        var (snapshot, handler) = await Capture(await Fixture("Milan", "etfs.json"), "Milan");

        snapshot.EvidenceSource.Should().Be("euronext-milan-etf-list-v1");
        snapshot.SourceUrl.Should().Be(EuronextMarket.Milan.ProductDirectoryUrl);
        (snapshot.Excluded, snapshot.ProvesNoListing).Should().Be((0, false));
        snapshot
            .Rows.Select(row =>
                (row.Symbol, row.Isin, row.MarketIdentifierCode, row.ReportedCurrency)
            )
            .Should()
            .Equal(
                ("USRA", "LU3425654848", "ETFP", null),
                ("EPRA", "LU1437018838", "ETFP", "EUR"),
                ("WLDC", "FR0014003IY1", "ETFP", "EUR"),
                ("CW8", "LU1681043599", "ETFP", "EUR"),
                ("GOLD", "FR0013416716", "ETFP", "EUR"),
                ("SGLD", "IE00B579F325", "ETFP", "EUR"),
                ("SP5A", "IE000XZSV718", "ETFP", "EUR")
            );
        handler.Requests[1].Url.AbsolutePath.Should().Be("/en/product_directory/data/etfs-milan");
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
