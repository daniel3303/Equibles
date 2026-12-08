using System.Net;
using System.Text.Json.Nodes;
using Equibles.Integrations.Euronext;

namespace Equibles.UnitTests.Euronext;

// Contract: each market's exchange-traded product list is read through its own gateway, whose venue set, path and
// columns must match exactly; a row's venue is the one its product link names, and a row linked to a sibling market's
// venue is that market's line, so a capture keeps only the market's own rows.
public class EuronextProductDirectoryTests
{
    private static Task<string> Fixture(string market, string name) =>
        File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Euronext", "Etfs", market, name)
        );

    [Theory]
    [InlineData("Paris", "paris")]
    [InlineData("Amsterdam", "amsterdam")]
    [InlineData("Brussels", "brussels")]
    [InlineData("Oslo", "oslo")]
    public async Task ProductGateway_CoversExactlyTheMarketsOwnProductVenues(
        string fixture,
        string slug
    )
    {
        var html = await Fixture(fixture, "directory.html");
        var market = EuronextMarket.FromSlug(slug);

        var gateway = EuronextDirectoryParser.ReadProductGateway(html, market);

        gateway.AbsolutePath.Should().Be($"/en/product_directory/data/etfs-{slug}");
        Uri.UnescapeDataString(gateway.Query["?mics=".Length..])
            .Split(',')
            .Should()
            .BeEquivalentTo(market.ProductMarketIdentifierCodes);
        var other = slug == "paris" ? EuronextMarket.Amsterdam : EuronextMarket.Paris;
        var foreign = () => EuronextDirectoryParser.ReadProductGateway(html, other);
        foreign.Should().Throw<InvalidDataException>();
        var asEquities = () => EuronextDirectoryParser.ReadGateway(html, market);
        asEquities.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task ProductGateway_RefusesTheEquitiesDirectory()
    {
        var equities = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Euronext",
                "Paris",
                "directory.html"
            )
        );

        var read = () => EuronextDirectoryParser.ReadProductGateway(equities, EuronextMarket.Paris);

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task ProductRows_TakeTheVenueFromTheLinkAndTheCurrencyFromTheLastPrice()
    {
        var page = EuronextDirectoryParser.ReadProductPage(await Fixture("Paris", "etfs.json"));

        page.TotalRecords.Should().Be(10);
        page.Listings.Select(row => (row.Symbol, row.MarketIdentifierCode, row.ReportedCurrency))
            .Should()
            .Equal(
                ("AFRHG", "XPMC", "GBP"),
                ("CW8", "XPAR", "EUR"),
                ("PAEEM", "XPAR", "EUR"),
                ("DCAM", "XPAR", "EUR"),
                ("PSP5", "XPAR", "EUR"),
                ("U10HK", "XPMC", "HKD"),
                ("BMAC", "XPAR", "EUR"),
                ("WPEA", "XPAR", "EUR"),
                ("V3PA", "XAMS", "EUR"),
                ("WTPM", "XPAR", null)
            );
        var cw8 = page.Listings[1];
        cw8.Isin.Should().Be("LU1681043599");
        cw8.Name.Should().Be("Amundi MSCI World Swap UCITS ETF EUR Acc");
        cw8.SourceUrl.AbsoluteUri.Should()
            .Be("https://live.euronext.com/en/product/etfs/LU1681043599-XPAR");
    }

    [Theory]
    [InlineData("another-isin")]
    [InlineData("equities-link")]
    [InlineData("unknown-venue")]
    [InlineData("two-links")]
    [InlineData("query")]
    [InlineData("six-cells")]
    public async Task ProductRows_WhoseLinkDoesNotNameTheRowOnAEuronextVenue_AreRefused(
        string scenario
    )
    {
        var root = JsonNode.Parse(await Fixture("Paris", "etfs.json"));
        var row = root["aaData"][1];
        row[0] = scenario switch
        {
            "another-isin" => "<a href=\"/en/product/etfs/FR0011871128-XPAR\">CW8</a>",
            "equities-link" => "<a href=\"/en/product/equities/LU1681043599-XPAR\">CW8</a>",
            "unknown-venue" => "<a href=\"/en/product/etfs/LU1681043599-XLON\">CW8</a>",
            "two-links" =>
                "<a href=\"/en/product/etfs/LU1681043599-XPAR\">CW8</a><a href=\"/en/product/etfs/LU1681043599-ETFP\">CW8</a>",
            "query" => "<a href=\"/en/product/etfs/LU1681043599-XPAR?x=1\">CW8</a>",
            _ => row[0].GetValue<string>(),
        };
        if (scenario == "six-cells")
            row.AsArray().RemoveAt(6);

        var read = () => EuronextDirectoryParser.ReadProductPage(root.ToJsonString());

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task AnEmptyProductList_IsRefused()
    {
        var read = async () =>
            EuronextDirectoryParser.ReadProductPage(await Fixture("Dublin", "etfs.json"));

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Capture_KeepsTheMarketsOwnRowsAndCountsThoseLinkedToSiblingMarkets()
    {
        var handler = new EuronextDirectoryTestHandler([
            await Fixture("Brussels", "directory.html"),
            await Fixture("Brussels", "etfs.json"),
        ]);
        using var http = new HttpClient(handler);

        var snapshot = await new EuronextDirectoryClient(http).GetExchangeTradedProducts(
            EuronextMarket.Brussels
        );

        snapshot.TotalRecords.Should().Be(14);
        snapshot.SiblingMarketRows.Should().Be(12);
        snapshot
            .Listings.Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.MarketIdentifierCode == "XBRU");
        snapshot.SourceUrl.Should().Be(EuronextMarket.Brussels.ProductDirectoryUrl);
        handler
            .Requests.Select(request => (request.Method, request.Url.AbsolutePath))
            .Should()
            .Equal(
                (HttpMethod.Get, "/en/markets/brussels/etfs/list"),
                (HttpMethod.Post, "/en/product_directory/data/etfs-brussels")
            );
        WebUtility
            .UrlDecode(handler.Requests[1].Body)
            .Should()
            .Contain(
                "args[display_datapoints]=fullInstrumentName,isin,symbol,ask,lastPrice,precentDayChange,lastTradeTime"
            );
    }

    [Fact]
    public async Task Capture_RefusesAMarketWhoseProductListIsNotRead()
    {
        var handler = new EuronextDirectoryTestHandler([]);
        using var http = new HttpClient(handler);

        var capture = () =>
            new EuronextDirectoryClient(http).GetExchangeTradedProducts(EuronextMarket.Dublin);

        await capture.Should().ThrowAsync<InvalidOperationException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void ProductVenues_BelongToOneMarketEach()
    {
        EuronextMarket
            .All.SelectMany(market =>
                market.MarketIdentifierCodes.Union(market.ProductMarketIdentifierCodes)
            )
            .Should()
            .OnlyHaveUniqueItems();
        EuronextMarket.ByVenue("ALXA").Should().BeSameAs(EuronextMarket.Amsterdam);
        EuronextMarket.ByVenue("ETFP").Should().BeSameAs(EuronextMarket.Milan);
        EuronextMarket.ByVenue("XPAR").Should().BeSameAs(EuronextMarket.Paris);
        EuronextMarket.ByVenue("XLON").Should().BeNull();
        EuronextMarket
            .All.Where(market => !market.ListsProducts)
            .Select(market => market.Slug)
            .Should()
            .BeEquivalentTo("dublin", "lisbon", "milan");
    }
}
