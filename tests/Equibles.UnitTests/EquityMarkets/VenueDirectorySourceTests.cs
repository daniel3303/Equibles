using System.Net;
using System.Text.Json;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services;
using Equibles.Integrations.Bme;
using Equibles.Integrations.Gpw;
using Equibles.Integrations.Lse;
using Equibles.Integrations.NasdaqNordic;
using Equibles.UnitTests.Euronext;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.EquityMarkets;

// The Nasdaq Nordic, BME, GPW and London adapters over their trimmed real captures.
public class VenueDirectorySourceTests
{
    private const string Lei = "529900S9YM61OVI49P57";

    private static Task<string> Fixture(params string[] path) =>
        File.ReadAllTextAsync(Path.Combine([AppContext.BaseDirectory, "TestAssets", .. path]));

    private static Task<string> Nasdaq(string name) =>
        Fixture("EquityMarkets", "NasdaqNordic", name);

    private static Task<string> Bme(string name) => Fixture("EquityMarkets", "Bme", name);

    private static Task<string> Gpw(string name) => Fixture("EquityMarkets", "Gpw", name);

    private static Task<byte[]> Lse(string name) =>
        File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Lse", name)
        );

    private static FirdsInstrumentRecord Firds(string isin, string mic, string lei) =>
        new()
        {
            Authority = "ESMA",
            Isin = isin,
            Mic = mic,
            Lei = lei,
            Cfi = "ESVUFR",
            RelevantTradingVenue = mic,
        };

    [Fact]
    public async Task Nasdaq_CapturesBothListsUnderTheVenueEachNamesWithHyphenatedShareClasses()
    {
        var handler = new EuronextDirectoryTestHandler([
            await Nasdaq("screener-shares.STO.MAIN_MARKET.sample.json"),
            await Nasdaq("screener-shares.STO.FIRST_NORTH.sample.json"),
        ]);
        using var http = new HttpClient(handler);
        var source = new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(http));
        var market = EquityMarketCatalog.TryGet("nasdaq-stockholm");
        source.SourceKey.Should().Be(market.DirectorySource);
        source.Supports(market).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("nasdaq-helsinki")).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("xetra")).Should().BeFalse();
        source.Supports(EquityMarketCatalog.TryGet("lse")).Should().BeFalse();

        var snapshot = await source.Capture(market, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("nasdaq-nordic-stockholm-screener-v1");
        snapshot
            .SourceUrl.AbsoluteUri.Should()
            .Be(
                "https://api.nasdaq.com/api/nordic/screener/shares?category=MAIN_MARKET&market=STO&tableonly=false"
            );
        handler
            .Requests.Select(request => request.Url.Query)
            .Should()
            .Equal(
                "?category=MAIN_MARKET&market=STO&tableonly=false",
                "?category=FIRST_NORTH&market=STO&tableonly=false"
            );
        snapshot.Rows.Should().HaveCount(14);
        snapshot.Rows.Count(row => row.MarketIdentifierCode == "XSTO").Should().Be(10);
        snapshot.Rows.Count(row => row.MarketIdentifierCode == "FNSE").Should().Be(4);
        var volvo = snapshot.Rows.Single(row => row.Isin == "SE0000115446");
        volvo.Symbol.Should().Be("VOLV-B", "the venue writes the share class after a space");
        volvo.Name.Should().Be("Volvo B");
        volvo.ReportedCurrency.Should().Be("SEK");
        volvo.StatedPrimaryMarketIdentifierCode.Should().BeNull();
        volvo
            .SourceUrl.AbsoluteUri.Should()
            .Be("https://api.nasdaq.com/api/nordic/instruments/TX100/info?assetClass=SHARES");
        snapshot
            .Rows.Select(row => row.Symbol)
            .Should()
            .Contain(["ALIV-SDB", "BESQAB-PREF-B", "ATCO-A", "ATCO-B", "4C"]);
        snapshot.Rows.Single(row => row.Symbol == "VSURE").ReportedCurrency.Should().Be("EUR");
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        var lists = payload.RootElement.GetProperty("Lists");
        lists.GetArrayLength().Should().Be(2);
        lists[1].GetProperty("MarketIdentifierCode").GetString().Should().Be("FNSE");
        lists[1].GetProperty("Rows").GetInt32().Should().Be(4);
        lists[0].GetProperty("Shares")[0].GetProperty("Symbol").GetString().Should().Be("AAK");
    }

    [Fact]
    public async Task Nasdaq_RefusesListsThatShareASymbolOrAnUnusableOne()
    {
        var main = await Nasdaq("screener-shares.STO.MAIN_MARKET.sample.json");
        var firstNorth = await Nasdaq("screener-shares.STO.FIRST_NORTH.sample.json");
        var market = EquityMarketCatalog.TryGet("nasdaq-stockholm");
        using var shared = new HttpClient(
            new EuronextDirectoryTestHandler([main, firstNorth.Replace("\"4C\"", "\"AAK\"")])
        );
        var collision = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(shared)).Capture(
                market,
                CancellationToken.None
            );
        await collision.Should().ThrowAsync<InvalidDataException>().WithMessage("*one symbol*");
        using var unusable = new HttpClient(
            new EuronextDirectoryTestHandler([main.Replace("\"VOLV B\"", "\"VOLV/B\""), firstNorth])
        );
        var outside = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(unusable)).Capture(
                market,
                CancellationToken.None
            );
        await outside.Should().ThrowAsync<InvalidDataException>().WithMessage("*listing contract*");
    }

    [Fact]
    public async Task Nasdaq_ConfirmsARowAgainstTheInstrumentOfItsOwnList()
    {
        var market = EquityMarketCatalog.TryGet("nasdaq-stockholm");
        var row = new EquityMarketDirectoryRow
        {
            Isin = "SE0000115446",
            MarketIdentifierCode = "XSTO",
            Symbol = "VOLV-B",
            Name = "Volvo B",
            ReportedCurrency = "SEK",
            SourceUrl = NasdaqNordicClient.InstrumentUrl("TX100"),
        };
        var firds = Firds("SE0000115446", "DSTO", Lei);
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([await Nasdaq("instrument-info.VOLV-B.json")])
        );
        var source = new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(http));

        var product = await source.Resolve(market, row, firds, CancellationToken.None);

        product.SourceIssuerIdentifier.Should().Be(Lei);
        product.Name.Should().Be("Volvo B");
        product.SourceUrl.Should().Be(row.SourceUrl);
        product.ReportedCurrency.Should().Be("SEK");
        JsonSerializer
            .Serialize(product.Evidence)
            .Should()
            .Contain("\"Exchange\":\"Nasdaq Stockholm\"")
            .And.Contain("\"Symbol\":\"VOLV B\"");

        using var firstNorth = new HttpClient(
            new EuronextDirectoryTestHandler([await Nasdaq("instrument-info.VOLV-B.json")])
        );
        var otherList = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(firstNorth)).Resolve(
                market,
                new EquityMarketDirectoryRow
                {
                    Isin = row.Isin,
                    MarketIdentifierCode = "FNSE",
                    Symbol = row.Symbol,
                    ReportedCurrency = row.ReportedCurrency,
                    SourceUrl = row.SourceUrl,
                },
                firds,
                CancellationToken.None
            );
        await otherList
            .Should()
            .ThrowAsync<InvalidDataException>(
                "a main-market instrument cannot confirm a First North row"
            );
        var withoutLei = () =>
            source.Resolve(market, row, Firds(row.Isin, "DSTO", null), CancellationToken.None);
        await withoutLei.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Nasdaq_ConfirmsALineQuotedInAuctionsOnTheSameVenue()
    {
        var market = EquityMarketCatalog.TryGet("nasdaq-stockholm");
        var row = new EquityMarketDirectoryRow
        {
            Isin = "SE0009242555",
            MarketIdentifierCode = "FNSE",
            Symbol = "AINO",
            Name = "Aino Health",
            ReportedCurrency = "SEK",
            SourceUrl = NasdaqNordicClient.InstrumentUrl("TX2255610"),
        };
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([await Nasdaq("instrument-info.AINO.json")])
        );
        var source = new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(http));

        var product = await source.Resolve(
            market,
            row,
            Firds(row.Isin, "SSME", Lei),
            CancellationToken.None
        );

        product.Name.Should().Be("Aino Health");
        JsonSerializer
            .Serialize(product.Evidence)
            .Should()
            .Contain("\"Exchange\":\"First North GM Sweden Auction\"");

        using var mainMarket = new HttpClient(
            new EuronextDirectoryTestHandler([await Nasdaq("instrument-info.AINO.json")])
        );
        var otherList = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(mainMarket)).Resolve(
                market,
                new EquityMarketDirectoryRow
                {
                    Isin = row.Isin,
                    MarketIdentifierCode = "XSTO",
                    Symbol = row.Symbol,
                    ReportedCurrency = row.ReportedCurrency,
                    SourceUrl = row.SourceUrl,
                },
                Firds(row.Isin, "XSTO", Lei),
                CancellationToken.None
            );
        await otherList
            .Should()
            .ThrowAsync<InvalidDataException>(
                "the auction spelling of one list never confirms a row of the other"
            )
            .WithMessage("*First North GM Sweden Auction*");
    }

    [Theory]
    [InlineData("First North GM Sweden Auction X")]
    [InlineData("first north gm sweden auction")]
    [InlineData("First North GM Sweden Observation")]
    [InlineData("First North GM Denmark Auction")]
    public async Task Nasdaq_RefusesAnExchangeLabelOutsideItsCategorysPair(string exchange)
    {
        var reply = (await Nasdaq("instrument-info.AINO.json")).Replace(
            "\"exchange\":\"First North GM Sweden Auction\"",
            $"\"exchange\":\"{exchange}\"",
            StringComparison.Ordinal
        );
        reply.Should().Contain(exchange);
        using var http = new HttpClient(new EuronextDirectoryTestHandler([reply]));
        var resolve = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(http)).Resolve(
                EquityMarketCatalog.TryGet("nasdaq-stockholm"),
                new EquityMarketDirectoryRow
                {
                    Isin = "SE0009242555",
                    MarketIdentifierCode = "FNSE",
                    Symbol = "AINO",
                    ReportedCurrency = "SEK",
                    SourceUrl = NasdaqNordicClient.InstrumentUrl("TX2255610"),
                },
                Firds("SE0009242555", "SSME", Lei),
                CancellationToken.None
            );
        await resolve.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflict*");
    }

    [Theory]
    [InlineData("isin", "SE0000115447")]
    [InlineData("symbol", "VOLV-A")]
    [InlineData("currency", "EUR")]
    public async Task Nasdaq_RefusesAnInstrumentThatDisagreesWithTheRow(string field, string value)
    {
        var row = new EquityMarketDirectoryRow
        {
            Isin = field == "isin" ? value : "SE0000115446",
            MarketIdentifierCode = "XSTO",
            Symbol = field == "symbol" ? value : "VOLV-B",
            ReportedCurrency = field == "currency" ? value : "SEK",
            SourceUrl = NasdaqNordicClient.InstrumentUrl("TX100"),
        };
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([await Nasdaq("instrument-info.VOLV-B.json")])
        );
        var resolve = () =>
            new NasdaqNordicEquityMarketDirectorySource(new NasdaqNordicClient(http)).Resolve(
                EquityMarketCatalog.TryGet("nasdaq-stockholm"),
                row,
                Firds(row.Isin, "DSTO", Lei),
                CancellationToken.None
            );
        await resolve.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflict*");
    }

    [Fact]
    public async Task Bme_CapturesEveryCurrentLineOfEachListedCompanyFromItsOwnDetails()
    {
        var handler = new EuronextDirectoryTestHandler([
            await Bme("listed-companies.sample.json"),
            await Bme("share-details.ES0125220311.json"),
            await Bme("share-details.ES0167050915.json"),
            await Bme("share-details.ES0113900J37.json"),
            await Bme("share-details.NL0015001FS8.json"),
            await Bme("share-details.ES0171996087.json"),
            await Bme("share-details.ES0171996095.json"),
        ]);
        using var http = new HttpClient(handler);
        var source = new BmeEquityMarketDirectorySource(
            new BmeClient(http) { Pace = new CountingRateLimiter() }
        );
        var market = EquityMarketCatalog.TryGet("bme");
        source.SourceKey.Should().Be(market.DirectorySource);
        source.Supports(market).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("gpw")).Should().BeFalse();

        var snapshot = await source.Capture(market, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("bme-continuous-market-listed-companies-v1");
        snapshot.SourceUrl.Should().Be(BmeClient.ListedCompaniesUrl);
        handler
            .Requests.Should()
            .HaveCount(7, "one list, five main lines and the one current second class");
        handler
            .Requests[6]
            .Url.Query.Should()
            .Be("?ISIN=ES0171996095", "the class B line is read after its class A names it");
        snapshot.Rows.Should().HaveCount(6);
        snapshot
            .Rows.Should()
            .AllSatisfy(row =>
            {
                row.MarketIdentifierCode.Should().Be("XMAD");
                row.ReportedCurrency.Should().Be("EUR");
                row.StatedPrimaryMarketIdentifierCode.Should().BeNull();
                row.SourceUrl.Should().Be(BmeClient.ShareDetailsUrl(row.Isin));
            });
        snapshot.Rows.Single(row => row.Isin == "ES0125220311").Symbol.Should().Be("ANA");
        var classB = snapshot.Rows.Single(row => row.Isin == "ES0171996095");
        classB.Symbol.Should().Be("GRF-P", "the venue writes the share class after a dot");
        classB.Name.Should().Be("GRIFOLS CLASE B");
        snapshot
            .Rows.Should()
            .Contain(
                row => row.Isin == "NL0015001FS8",
                "the gate, not the adapter, decides the home"
            );
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload.RootElement.GetProperty("TotalResults").GetInt32().Should().Be(5);
        payload.RootElement.GetProperty("Shares").GetArrayLength().Should().Be(6);
    }

    [Fact]
    public async Task Bme_KeepsAFlaggedSecondShareClassItsFirstClassNames()
    {
        var classB = await Bme("share-details.ES0171996095.json");
        classB.Should().Contain("\"currency\":\"EUR\",\"active\":\"\"");
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Bme("listed-companies.sample.json"),
                await Bme("share-details.ES0125220311.json"),
                await Bme("share-details.ES0167050915.json"),
                await Bme("share-details.ES0113900J37.json"),
                await Bme("share-details.NL0015001FS8.json"),
                await Bme("share-details.ES0171996087.json"),
                classB.Replace(
                    "\"currency\":\"EUR\",\"active\":\"\"",
                    "\"currency\":\"EUR\",\"active\":\"S\""
                ),
            ])
        );
        var source = new BmeEquityMarketDirectorySource(
            new BmeClient(http) { Pace = new CountingRateLimiter() }
        );

        var snapshot = await source.Capture(
            EquityMarketCatalog.TryGet("bme"),
            CancellationToken.None
        );

        snapshot.Rows.Should().HaveCount(6);
        snapshot
            .Rows.Should()
            .Contain(
                row => row.Isin == "ES0171996095",
                "the marker on the line itself is not a listing state on a second class either"
            );
    }

    [Fact]
    public async Task Bme_KeepsTheListedLineOfAShareChangingItsIsin()
    {
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Bme("listed-companies.changing-isin.json"),
                await Bme("share-details.ES0172708234.json"),
                await Bme("share-details.ES0172708598.json"),
            ])
        );
        var source = new BmeEquityMarketDirectorySource(
            new BmeClient(http) { Pace = new CountingRateLimiter() }
        );

        var snapshot = await source.Capture(
            EquityMarketCatalog.TryGet("bme"),
            CancellationToken.None
        );

        snapshot
            .Rows.Should()
            .ContainSingle(
                "one ticker is one listing, whatever ISINs the venue still calls current"
            )
            .Which.Isin.Should()
            .Be("ES0172708234");
        snapshot.Excluded.Should().Be(1);
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload
            .RootElement.GetProperty("ChangingIdentity")[0]
            .GetProperty("Isin")
            .GetString()
            .Should()
            .Be("ES0172708598");
    }

    [Fact]
    public async Task Bme_KeepsALineTheVenueFlagsButStillQuotes()
    {
        var market = EquityMarketCatalog.TryGet("bme");
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Bme("listed-companies.flagged.json"),
                await Bme("share-details.ES0182280018.json"),
            ])
        );
        var source = new BmeEquityMarketDirectorySource(
            new BmeClient(http) { Pace = new CountingRateLimiter() }
        );

        var snapshot = await source.Capture(market, CancellationToken.None);

        var row = snapshot.Rows.Should().ContainSingle().Subject;
        row.Isin.Should().Be("ES0182280018");
        row.Symbol.Should().Be("UBS");
        row.MarketIdentifierCode.Should().Be("XMAD");
        row.ReportedCurrency.Should().Be("EUR");

        using var confirming = new HttpClient(
            new EuronextDirectoryTestHandler([await Bme("share-details.ES0182280018.json")])
        );
        var product = await new BmeEquityMarketDirectorySource(
            new BmeClient(confirming) { Pace = new CountingRateLimiter() }
        ).Resolve(market, row, Firds(row.Isin, "XMAD", Lei), CancellationToken.None);

        product.SourceIssuerIdentifier.Should().Be("82280");
        JsonSerializer.Serialize(product.Evidence).Should().Contain("\"Active\":\"S\"");
    }

    [Fact]
    public async Task Bme_ConfirmsARowAgainstItsDetailsAndNamesTheIssuerByItsCode()
    {
        var market = EquityMarketCatalog.TryGet("bme");
        var row = new EquityMarketDirectoryRow
        {
            Isin = "ES0171996095",
            MarketIdentifierCode = "XMAD",
            Symbol = "GRF-P",
            Name = "GRIFOLS CLASE B",
            ReportedCurrency = "EUR",
            SourceUrl = BmeClient.ShareDetailsUrl("ES0171996095"),
        };
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([await Bme("share-details.ES0171996095.json")])
        );
        var source = new BmeEquityMarketDirectorySource(
            new BmeClient(http) { Pace = new CountingRateLimiter() }
        );

        var product = await source.Resolve(
            market,
            row,
            Firds(row.Isin, "XMAD", Lei),
            CancellationToken.None
        );

        product.NameAliases.Should().Contain("GRIFOLS CL.B");
        product.SourceIssuerIdentifier.Should().Be("71996");
        product.Name.Should().Be("GRIFOLS CLASE B");
        product.SourceUrl.Should().Be(row.SourceUrl);
        product.ReportedCurrency.Should().Be("EUR");
        JsonSerializer.Serialize(product.Evidence).Should().Contain("\"Ticker\":\"GRF.P\"");

        using var other = new HttpClient(
            new EuronextDirectoryTestHandler([await Bme("share-details.ES0171996095.json")])
        );
        var mismatch = () =>
            new BmeEquityMarketDirectorySource(
                new BmeClient(other) { Pace = new CountingRateLimiter() }
            ).Resolve(
                market,
                new EquityMarketDirectoryRow
                {
                    Isin = row.Isin,
                    MarketIdentifierCode = "XMAD",
                    Symbol = "GRF",
                    ReportedCurrency = "EUR",
                    SourceUrl = row.SourceUrl,
                },
                Firds(row.Isin, "XMAD", Lei),
                CancellationToken.None
            );
        await mismatch.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflict*");
    }

    [Fact]
    public async Task Gpw_CapturesTheUnionOfTheThreeTablesUnderTheCompanyPageAddress()
    {
        var handler = new EuronextDirectoryTestHandler([
            await Gpw("quotations.continuous.sample.html"),
            await Gpw("quotations.fix1.html"),
            await Gpw("quotations.fix2.sample.html"),
        ]);
        using var http = new HttpClient(handler);
        var source = new GpwEquityMarketDirectorySource(new GpwClient(http));
        var market = EquityMarketCatalog.TryGet("gpw");
        source.SourceKey.Should().Be(market.DirectorySource);
        source.Supports(market).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("bme")).Should().BeFalse();

        var snapshot = await source.Capture(market, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("gpw-main-market-quotations-v1");
        snapshot.SourceUrl.Should().Be(GpwClient.TableUrl("continuous"));
        snapshot.Rows.Should().HaveCount(12);
        snapshot
            .Rows.Should()
            .AllSatisfy(row =>
            {
                row.MarketIdentifierCode.Should().Be("XWAR");
                row.ReportedCurrency.Should().Be("PLN");
                row.StatedPrimaryMarketIdentifierCode.Should().BeNull();
                row.SourceUrl.Should().Be(GpwClient.FactsheetUrl(row.Isin));
            });
        var studio = snapshot.Rows.Single(row => row.Isin == "PL11BTS00015");
        studio.Symbol.Should().Be("11B");
        studio.Name.Should().Be("11BIT");
        snapshot.Rows.Single(row => row.Isin == "PLPBG0000029").Name.Should().Be("PBG /Z /6,/7");
        snapshot.Rows.Should().Contain(row => row.Isin == "SE0001856519");
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        var tables = payload.RootElement.GetProperty("Tables");
        tables.GetArrayLength().Should().Be(3);
        tables[2].GetProperty("TradingSystem").GetString().Should().Be("fix2");
        tables[2].GetProperty("Rows").GetInt32().Should().Be(3);

        using var repeated = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Gpw("quotations.continuous.sample.html"),
                await Gpw("quotations.continuous.sample.html"),
                await Gpw("quotations.fix2.sample.html"),
            ])
        );
        var twice = () =>
            new GpwEquityMarketDirectorySource(new GpwClient(repeated)).Capture(
                market,
                CancellationToken.None
            );
        await twice.Should().ThrowAsync<InvalidDataException>().WithMessage("*repeat*");

        using var empty = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Gpw("quotations.empty.derived.html"),
                await Gpw("quotations.empty.derived.html"),
                await Gpw("quotations.empty.derived.html"),
            ])
        );
        var nothing = () =>
            new GpwEquityMarketDirectorySource(new GpwClient(empty)).Capture(
                market,
                CancellationToken.None
            );
        await nothing.Should().ThrowAsync<InvalidDataException>().WithMessage("*no share*");
    }

    [Fact]
    public async Task Gpw_ConfirmsARowAgainstTheCompanyPageAndTheFirdsLei()
    {
        var market = EquityMarketCatalog.TryGet("gpw");
        var row = new EquityMarketDirectoryRow
        {
            Isin = "PL11BTS00015",
            MarketIdentifierCode = "XWAR",
            Symbol = "11B",
            Name = "11BIT",
            ReportedCurrency = "PLN",
            SourceUrl = GpwClient.FactsheetUrl("PL11BTS00015"),
        };
        using var http = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Gpw("company-factsheet.PL11BTS00015.excerpt.html"),
            ])
        );
        var source = new GpwEquityMarketDirectorySource(new GpwClient(http));

        var product = await source.Resolve(
            market,
            row,
            Firds(row.Isin, "XWAR", Lei),
            CancellationToken.None
        );

        product.SourceIssuerIdentifier.Should().Be(Lei);
        product.Name.Should().Be("11BIT");
        product.SourceUrl.Should().Be(row.SourceUrl);
        product.ReportedCurrency.Should().Be("PLN");
        JsonSerializer.Serialize(product.Evidence).Should().Contain("\"Shortcut\":\"11B\"");

        using var other = new HttpClient(
            new EuronextDirectoryTestHandler([
                await Gpw("company-factsheet.PL11BTS00015.excerpt.html"),
            ])
        );
        var mismatch = () =>
            new GpwEquityMarketDirectorySource(new GpwClient(other)).Resolve(
                market,
                new EquityMarketDirectoryRow
                {
                    Isin = row.Isin,
                    MarketIdentifierCode = "XWAR",
                    Symbol = "11BIT",
                    ReportedCurrency = "PLN",
                    SourceUrl = row.SourceUrl,
                },
                Firds(row.Isin, "XWAR", Lei),
                CancellationToken.None
            );
        await mismatch.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflict*");
        var withoutLei = () =>
            source.Resolve(market, row, Firds(row.Isin, "XWAR", null), CancellationToken.None);
        await withoutLei.Should().ThrowAsync<InvalidDataException>();
    }

    private static EquiblesFinancialDbContext LondonDatabase() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

    [Theory]
    [InlineData("2026-08-31", false)]
    [InlineData("2026-07-31", true)]
    [InlineData(null, true)]
    public async Task Lse_RefusesAWorkbookOlderThanTheCommittedDirectory(
        string committedAsAt,
        bool captures
    )
    {
        using var http = new HttpClient(LseHandler(await Lse("instrument-list.trimmed.xlsx")));
        using var db = LondonDatabase();
        if (committedAsAt != null)
        {
            var previous = new EquityDirectorySourceRecord
            {
                Source = "lse-instrument-list-v1",
                SourceRecordKey = LseInstrumentListClient.PublisherPage.AbsoluteUri,
                PayloadHash = "test",
                PayloadJson = $"{{\"Edition\":119,\"AsAt\":\"{committedAsAt}\"}}",
            };
            db.Add(
                new EquityDirectorySnapshotState
                {
                    Source = "lse",
                    SourceRecordKey = previous.SourceRecordKey,
                    SourceRecordId = previous.Id,
                    SourceRecord = previous,
                    ObservedAt = DateTime.UtcNow,
                }
            );
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));

        var capture = () =>
            source.Capture(EquityMarketCatalog.TryGet("lse"), CancellationToken.None);

        if (captures)
            (await capture())
                .Rows.Should()
                .HaveCount(12, "a republished or first workbook is read");
        else
            await capture
                .Should()
                .ThrowAsync<InvalidDataException>()
                .WithMessage("*older than the committed 2026-08-31*");
    }

    private static LseInstrumentListTestHandler LseHandler(byte[] workbook) =>
        new(
            new Dictionary<string, (HttpStatusCode, string, byte[])>
            {
                [LseInstrumentListClient.ReportIndex.AbsoluteUri] = (
                    HttpStatusCode.OK,
                    "application/json",
                    File.ReadAllBytes(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "TestAssets",
                            "EquityMarkets",
                            "Lse",
                            "latest.json"
                        )
                    )
                ),
                [
                    "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx"
                ] = (HttpStatusCode.OK, "binary/octet-stream", workbook),
            }
        );

    [Fact]
    public async Task Lse_KeepsOneLinePerSecurityQuotedInTheVenuesOwnCurrency()
    {
        using var http = new HttpClient(LseHandler(await Lse("instrument-list.trimmed.xlsx")));
        using var db = LondonDatabase();
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));
        var market = EquityMarketCatalog.TryGet("lse");
        source.SourceKey.Should().Be(market.DirectorySource);
        source.Supports(market).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("bme")).Should().BeFalse();

        var snapshot = await source.Capture(market, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("lse-instrument-list-v1");
        snapshot.SourceUrl.Should().Be(LseInstrumentListClient.PublisherPage);
        snapshot
            .Rows.Should()
            .HaveCount(
                12,
                "three currency pairs collapse onto their sterling line and one dollar-only register triple is left out"
            );
        snapshot
            .Rows.Should()
            .AllSatisfy(row =>
            {
                row.StatedPrimaryMarketIdentifierCode.Should().BeNull();
                row.SourceUrl.Should()
                    .Be(
                        new Uri(
                            LseInstrumentListClient.PublisherPage,
                            $"#{row.Isin}-{row.MarketIdentifierCode}"
                        )
                    );
            });
        var group = snapshot.Rows.Single(row => row.Isin == "GB00B1YW4409");
        group.Symbol.Should().Be("III");
        group.MarketIdentifierCode.Should().Be("XLON");
        group.Name.Should().Be("3I GROUP PLC");
        group.ReportedCurrency.Should().Be("GBX");
        snapshot
            .Rows.Single(row => row.Isin == "GB00BMCLYF79")
            .MarketIdentifierCode.Should()
            .Be("AIMX");
        snapshot
            .Rows.Single(row => row.Isin == "GB0030913577")
            .Symbol.Should()
            .Be("BT-A", "the venue writes the share class after a dot");
        snapshot
            .Rows.Single(row => row.Isin == "GB00B63H8491")
            .Symbol.Should()
            .Be("RR", "the venue pads a short mnemonic with a trailing dot");
        snapshot
            .Rows.Single(row => row.Isin == "GB00BK6RLF66")
            .Symbol.Should()
            .Be("AERS", "the sterling line of a two-currency security is the one the venue means");
        snapshot.Rows.Single(row => row.Isin == "GB00BDGKMY29").ReportedCurrency.Should().Be("GBX");
        snapshot
            .Rows.Should()
            .NotContain(
                row => row.Isin == "BMG2624N1535",
                "three register lines quoted only in dollars name no primary line"
            );
        snapshot
            .Rows.Should()
            .Contain(
                row => row.Isin == "KYG012921535" && row.ReportedCurrency == "USD",
                "a security with one line keeps the currency it is quoted in"
            );
        snapshot
            .Rows.Should()
            .Contain(
                row => row.Isin == "GB0009895292",
                "the gate, not the adapter, decides the home"
            );
        snapshot
            .Excluded.Should()
            .Be(3, "the three lines of the dollar-only register triple are not carried");
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload.RootElement.GetProperty("PublishedOn").GetString().Should().Be("2026-10-01");
        payload
            .RootElement.GetProperty("SourceUrl")
            .GetString()
            .Should()
            .Be("https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx");
        payload.RootElement.GetProperty("AsAt").GetString().Should().Be("2026-07-31");
        payload.RootElement.GetProperty("StatedCount").GetInt32().Should().Be(18);
        payload.RootElement.GetProperty("Shares").GetArrayLength().Should().Be(18);
        var observations = payload.RootElement.GetProperty("ReceiptObservations");
        var readError = observations.GetProperty("ReadError").GetString();
        readError.Should().Contain("0 depositary receipt sheets");
        observations.GetProperty("Rows").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Lse_StoresReceiptObservationsWithoutChangingTheShareSnapshot()
    {
        var baselineHandler = LseHandler(await Lse("instrument-list.trimmed.xlsx"));
        using var baselineHttp = new HttpClient(baselineHandler);
        var handler = LseHandler(await Lse("instrument-list.receipts.derived.xlsx"));
        using var http = new HttpClient(handler);
        using var db = LondonDatabase();
        var market = EquityMarketCatalog.TryGet("lse");
        var baselineSource = new LseEquityMarketDirectorySource(
            new LseInstrumentListClient(baselineHttp),
            new(db)
        );
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));

        var baseline = await baselineSource.Capture(market, CancellationToken.None);
        var snapshot = await source.Capture(market, CancellationToken.None);

        var assertions = snapshot.Rows.Should();
        assertions.BeEquivalentTo(baseline.Rows, options => options.WithStrictOrdering());
        snapshot.Excluded.Should().Be(baseline.Excluded);
        var methods = handler.Requests.Select(request => request.Method);
        methods.Should().Equal(HttpMethod.Get, HttpMethod.Get);
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        var root = payload.RootElement;
        root.GetProperty("MappingVersion").GetInt32().Should().Be(2);
        root.GetProperty("AsAt").GetString().Should().Be("2026-07-31");
        root.GetProperty("Rows").GetInt32().Should().Be(18);
        var shares = root.GetProperty("Shares").EnumerateArray();
        var share = shares.Single(row => row.GetProperty("Tidm").GetString() == "III");
        share.GetProperty("MarketSegmentCode").GetString().Should().Be("SET1");
        share.GetProperty("MifirIdentifier").GetString().Should().Be("SHRS");

        var observations = root.GetProperty("ReceiptObservations");
        observations.GetProperty("Sheet").GetString().Should().Be("1.2 DRs");
        observations.GetProperty("AsAt").GetString().Should().Be("2026-06-30");
        observations.GetProperty("StatedCount").GetInt32().Should().Be(2);
        observations.GetProperty("ReadError").ValueKind.Should().Be(JsonValueKind.Null);
        var receipts = observations.GetProperty("Rows").EnumerateArray().ToArray();
        var reasons = receipts.Select(row => row.GetProperty("AdmissionReason").GetString());
        reasons.Should().OnlyContain(reason => reason.Contains("admission awaits verification"));
        var lines = receipts.Select(row =>
        {
            var instrument = row.GetProperty("Instrument");
            return (
                instrument.GetProperty("Tidm").GetString(),
                instrument.GetProperty("Isin").GetString(),
                instrument.GetProperty("MifirIdentifier").GetString(),
                instrument.GetProperty("MarketSegmentCode").GetString()
            );
        });
        var expected = new[]
        {
            ("ZZDR", "US0000000001", "DPRS", "IOBU"),
            ("ZZSH", "US0000000002", "SHRS", "IOBE"),
        };
        lines.Should().Equal(expected);
    }

    [Fact]
    public async Task Lse_LeavesOutASecurityWhoseLinesNameNoSinglePrimaryOne()
    {
        using var http = new HttpClient(
            LseHandler(await Lse("instrument-list.two-sterling-lines.derived.xlsx"))
        );
        using var db = LondonDatabase();
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));

        var snapshot = await source.Capture(
            EquityMarketCatalog.TryGet("lse"),
            CancellationToken.None
        );

        snapshot
            .Rows.Should()
            .NotContain(
                row => row.Isin == "GB00BDGKMY29",
                "a pence line and a pound line are both quoted in the venue's own currency"
            );
        snapshot.Rows.Should().HaveCount(11);
        snapshot
            .Excluded.Should()
            .Be(5, "the register triple and both sterling lines are not carried");
    }

    [Fact]
    public async Task Lse_RefusesAWorkbookWhoseMnemonicsNameOneSymbolTwice()
    {
        using var http = new HttpClient(
            LseHandler(await Lse("instrument-list.symbol-collision.derived.xlsx"))
        );
        using var db = LondonDatabase();
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));

        var capture = () =>
            source.Capture(EquityMarketCatalog.TryGet("lse"), CancellationToken.None);

        await capture
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*one symbol multiple security identities*");
    }

    [Fact]
    public async Task Lse_NamesTheIssuerByTheLeiFirdsStates()
    {
        var market = EquityMarketCatalog.TryGet("lse");
        var row = new EquityMarketDirectoryRow
        {
            Isin = "GB0030913577",
            MarketIdentifierCode = "XLON",
            Symbol = "BT-A",
            Name = "BT GROUP PLC",
            ReportedCurrency = "GBX",
            SourceUrl = new(LseInstrumentListClient.PublisherPage, "#GB0030913577-XLON"),
        };
        using var http = new HttpClient(
            new LseInstrumentListTestHandler(
                new Dictionary<string, (HttpStatusCode, string, byte[])>()
            )
        );
        using var db = LondonDatabase();
        var source = new LseEquityMarketDirectorySource(new LseInstrumentListClient(http), new(db));

        var product = await source.Resolve(
            market,
            row,
            Firds(row.Isin, "XLON", Lei),
            CancellationToken.None
        );

        product.SourceIssuerIdentifier.Should().Be(Lei);
        product.Name.Should().Be("BT GROUP PLC");
        product.SourceUrl.Should().Be(row.SourceUrl);
        product.ReportedCurrency.Should().Be("GBX");
        JsonSerializer.Serialize(product.Evidence).Should().Contain("\"Symbol\":\"BT-A\"");
        var withoutLei = () =>
            source.Resolve(market, row, Firds(row.Isin, "XLON", null), CancellationToken.None);
        await withoutLei.Should().ThrowAsync<InvalidDataException>();
    }
}
