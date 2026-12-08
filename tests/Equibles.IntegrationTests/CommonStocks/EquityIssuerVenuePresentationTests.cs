using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Xunit;

namespace Equibles.IntegrationTests.CommonStocks;

// A company quoted over the counter in the US shows its verified home-market listing; one a US exchange lists keeps its
// US page. SEC's ticker directory decides, over a window anchored on its own newest capture.
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerVenuePresentationTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Newest = new(2026, 10, 30);

    public EquityIssuerVenuePresentationTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task AnOverTheCounterLineYieldsToTheVerifiedHomeListing()
    {
        var issuer = Canadian("DRYGF", "1001", "DRYG");
        await Seed(issuer);
        Observe("1001", "DRYGF", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        var presented = await Presentations();

        var venue = presented.Should().ContainKey(issuer.Id).WhoseValue;
        (venue.MarketIdentifierCode, venue.Ticker, venue.UsTicker)
            .Should()
            .Be(("XTSX", "DRYG", "DRYGF"));
    }

    [Fact]
    public async Task ALineNoLongerInTheDirectoryYieldsToo()
    {
        var issuer = Canadian("GPUSF", "1002", "GPUS");
        await Seed(issuer);
        Observe("9999", "OTHER", "NYSE", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().ContainKey(issuer.Id);
    }

    [Fact]
    public async Task AnExchangeListedLineKeepsItsUsPageThroughADroppedCapture()
    {
        var listed = Canadian("SHOP", "1003", "SHOP");
        var gap = Canadian("TECK", "1004", "TECK.B");
        await Seed(listed, gap);
        Observe("1003", "SHOP", "NYSE", Newest.AddDays(-12), Newest);
        Observe("1004", "TECK", "NYSE", Newest.AddDays(-12), Newest.AddDays(-2));
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    [Fact]
    public async Task ALineMovedToOverTheCounterYieldsOnceItsExchangeRowLeavesTheWindow()
    {
        var moved = Canadian("MDALF", "1005", "MDA");
        var recent = Canadian("RCNTF", "1006", "RCNT");
        await Seed(moved, recent);
        Observe("1005", "MDALF", "Nasdaq", Newest.AddDays(-30), Newest.AddDays(-8));
        Observe("1005", "MDALF", "OTC", Newest.AddDays(-7), Newest);
        Observe("1006", "RCNTF", "Nasdaq", Newest.AddDays(-30), Newest.AddDays(-7));
        Observe("1006", "RCNTF", "OTC", Newest.AddDays(-6), Newest);
        await DbContext.SaveChangesAsync();

        var presented = await Presentations();

        presented.Keys.Should().BeEquivalentTo([moved.Id]);
    }

    // SEC can list a filer's OTC symbol first and its NYSE symbol second; any exchange row for the filer keeps its US page,
    // as does an exchange row for its US ticker under another CIK.
    [Fact]
    public async Task AnExchangeRowForAnotherTickerOrCikKeepsTheUsPage()
    {
        var sibling = Canadian("SIBLF", "1009", "SIBL");
        var otherCik = Canadian("OCIKF", "1010", "OCIK");
        await Seed(sibling, otherCik);
        Observe("1009", "SIBLF", "OTC", Newest, Newest);
        Observe("1009", "SIBL", "NYSE", Newest, Newest);
        Observe("2010", "OCIKF", "Nasdaq", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    // The ledger stores SEC's tickers in their identity form, so a class suffix still matches.
    [Fact]
    public async Task AClassTickerMatchesTheDirectorysIdentityForm()
    {
        var issuer = Canadian("BBD-B", "1007", "BBD.B");
        await Seed(issuer);
        Observe("1007", "BBDB", "NYSE", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    [Fact]
    public async Task AnEmptyDirectoryProvesNothing()
    {
        await Seed(Canadian("DRYGF", "1001", "DRYG"));

        (await Presentations()).Should().BeEmpty();
    }

    // A US-incorporated company with a Canadian line and no ISIN has no home-market proof, so its US page stays.
    [Fact]
    public async Task AVenueListingWithoutHomeProofNeverPresents()
    {
        var issuer = Canadian("USOTF", "1008", "USOT");
        issuer.StateOfIncorporation = "NV";
        await Seed(issuer);
        Observe("1008", "USOTF", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    // Recorded 2026-12-08: CVC Capital Partners is incorporated in Jersey and listed only in Amsterdam, while SEC quotes its
    // receipt over the counter; no line trades in its ISIN's country, so the Amsterdam line is its home.
    [Fact]
    public async Task ACompanyListedOnlyOutsideItsIsinsCountryYieldsToThatListing()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CVCPY",
            Name: "CVC Capital Partners plc",
            Cik: "2120046"
        );
        issuer.StateOfIncorporation = "Y9";
        VenueLine(issuer, "JE00BRX98089", "NL", "XAMS", "CVC", "EUR");
        await Seed(issuer);
        Observe("2120046", "CVCPY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        var venue = (await Presentations()).Should().ContainKey(issuer.Id).WhoseValue;
        (venue.MarketIdentifierCode, venue.Ticker, venue.UsTicker)
            .Should()
            .Be(("XAMS", "CVC", "CVCPY"));
    }

    // A line in the share's ISIN country is home before a line abroad, whatever their venue codes.
    [Fact]
    public async Task AHomeCountryLineWinsOverALineAbroad()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HOMEY",
            Name: "Home Test plc",
            Cik: "1011"
        );
        var abroad = VenueLine(issuer, "GB00BRX98089", "NL", "XAMS", "HOMA", "EUR");
        VenueLine(abroad.Security, "GB", "XLON", "HOME", "GBP");
        await Seed(issuer);
        Observe("1011", "HOMEY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations())[issuer.Id].MarketIdentifierCode.Should().Be("XLON");
    }

    // Between two lines abroad the busier one over the last 30 days is home, as the screener picks a home line; a bar
    // before the window counts for nothing. Geely's Hong Kong dollar and yuan lines are the one such pair today.
    [Fact]
    public async Task TheBusierLineAbroadWinsOverAnEarlierVenueCode()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BUSYY",
            Name: "Busy Test plc",
            Cik: "1012"
        );
        issuer.StateOfIncorporation = "Y9";
        var quiet = VenueLine(issuer, "JE00BRX98090", "NL", "XAMS", "QUIET", "EUR");
        var busy = VenueLine(quiet.Security, "GB", "XLON", "BUSY", "GBP");
        await Seed(issuer);
        Trade(quiet, Newest.AddDays(-45), 900_000_000);
        Trade(quiet, Newest.AddDays(-1), 1_000);
        Trade(busy, Newest.AddDays(-1), 5_000_000);
        Observe("1012", "BUSYY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations())[issuer.Id].MarketIdentifierCode.Should().Be("XLON");
    }

    // Two home lines priced in one currency rank by the money they traded, not the shares: a preference line trading a
    // million shares at a pound gives way to the ordinary share trading a hundred thousand at 5,000 pence.
    [Fact]
    public async Task TwoHomeLinesInOneCurrencyRankByTurnover()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "TURNY",
            Name: "Turnover Test plc",
            Cik: "1013"
        );
        var preference = VenueLine(issuer, "GB00BRX98091", "GB", "XLON", "TURP", "GBP");
        var ordinary = VenueLine(issuer, "GB00BRX98092", "GB", "XLON", "TURN", "GBP");
        ordinary.QuoteUnitMultiplier = 0.01m;
        await Seed(issuer);
        Trade(preference, Newest.AddDays(-1), 1_000_000, 1m);
        Trade(ordinary, Newest.AddDays(-1), 100_000, 5_000m);
        Observe("1013", "TURNY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations())[issuer.Id].Ticker.Should().Be("TURN");
    }

    // Recorded 2026-12-08: Coty's US-numbered share also trades in Paris. That line is a foreign quote, never a home, even
    // were its US line quoted over the counter.
    [Fact]
    public async Task AUsNumberedShareAbroadNeverPresents()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "COTY",
            Name: "Coty Inc.",
            Cik: "1024305"
        );
        VenueLine(issuer, "US2220702037", "FR", "XPAR", "COTY", "EUR");
        await Seed(issuer);
        Observe("1024305", "COTY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    private static EquityListing VenueLine(
        EquityIssuer issuer,
        string isin,
        string country,
        string mic,
        string ticker,
        string currency
    )
    {
        var security = new EquitySecurity { Issuer = issuer, Isin = isin };
        issuer.Securities.Add(security);
        return VenueLine(security, country, mic, ticker, currency);
    }

    private static EquityListing VenueLine(
        EquitySecurity security,
        string country,
        string mic,
        string ticker,
        string currency
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = country,
            MarketIdentifierCode = mic,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.test/directory",
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            Active = true,
            IsDirectoryListed = true,
        };
        security.Listings.Add(listing);
        return listing;
    }

    private Task<
        IReadOnlyDictionary<Guid, Equibles.CommonStocks.Repositories.Models.EquityVenuePresentation>
    > Presentations() => new EquityIssuerRepository(DbContext).GetVenuePresentations();

    private static EquityIssuer Canadian(string usTicker, string cik, string venueTicker)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: usTicker,
            Name: $"{venueTicker} Corp",
            Cik: cik
        );
        issuer.StateOfIncorporation = "A1";
        var security = issuer.Presentation.Listing.Security;
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                EquitySecurityId = security.Id,
                Ticker = venueTicker,
                MarketCountryCode = "CA",
                MarketIdentifierCode = "XTSX",
                IdentityState = EquityIdentityState.Verified,
                IdentitySourceUrl = "https://example.test/tmx",
                TradingCurrency = "CAD",
                QuoteUnitMultiplier = 1m,
                Active = true,
                IsDirectoryListed = true,
            }
        );
        return issuer;
    }

    private async Task Seed(params EquityIssuer[] issuers)
    {
        DbContext.Set<EquityIssuer>().AddRange(issuers);
        await DbContext.SaveChangesAsync();
    }

    private void Trade(EquityListing listing, DateOnly date, long volume, decimal close = 10m) =>
        DbContext
            .Set<EquityDailyStockPrice>()
            .Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = listing.Id,
                    SourceTicker = listing.Ticker,
                    Date = date,
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = close,
                    Volume = volume,
                }
            );

    private void Observe(
        string cik,
        string ticker,
        string exchange,
        DateOnly first,
        DateOnly last
    ) =>
        DbContext
            .Set<SecTickerDirectoryObservation>()
            .Add(
                new SecTickerDirectoryObservation
                {
                    Cik = cik,
                    Ticker = ticker,
                    Exchange = exchange,
                    FirstObservedOn = first,
                    LastObservedOn = last,
                }
            );
}
