using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.IntegrationTests.Helpers;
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

    // CVC (a Jersey share in Amsterdam) and argenx (a Dutch share in Brussels), recorded production rows of 2026-12-09: an
    // offshore company lists wherever it trades, and an EEA company may list on another EEA market.
    [Fact]
    public async Task AnOffshoreOrEeaShareYieldsToItsListingOnAnotherMarket()
    {
        var cvc = Abroad("CVCCF", "2120046", "JE00BRX98089", ("XAMS", "NL", "CVC"));
        var argenx = Abroad("ARGNF", "1697862", "NL0010832176", ("XBRU", "BE", "ARGX"));
        await Seed(cvc, argenx);
        Observe("2120046", "CVCCF", "OTC", Newest, Newest);
        Observe("1697862", "ARGNF", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        var presented = await Presentations();

        presented[cvc.Id].MarketIdentifierCode.Should().Be("XAMS");
        presented[argenx.Id].MarketIdentifierCode.Should().Be("XBRU");
    }

    // A US share quoted in London and a Swiss share quoted in Stockholm trade abroad: neither market is their home.
    [Fact]
    public async Task AShareListedOutsideItsHomeKeepsItsUsPage()
    {
        var american = Abroad("USLNF", "1011", "US0000000001", ("XLON", "GB", "0USL"));
        var swiss = Abroad("CHSTF", "1012", "CH0000000001", ("XSTO", "SE", "CHST"));
        await Seed(american, swiss);
        Observe("1011", "USLNF", "OTC", Newest, Newest);
        Observe("1012", "CHSTF", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();
    }

    // A Finnish share in Helsinki and on Borsa Italiana's global segment: both are home, and its own country's market wins
    // over the earlier MIC.
    [Fact]
    public async Task TheIsinsOwnCountryWinsOverAnotherHomeMarket()
    {
        var issuer = Abroad(
            "UPMKF",
            "1013",
            "FI4000603337",
            ("BGEM", "IT", "1UPM"),
            ("XHEL", "FI", "UPM")
        );
        await Seed(issuer);
        Observe("1013", "UPMKF", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations())[issuer.Id].MarketIdentifierCode.Should().Be("XHEL");
    }

    // The stored presentation already is the home listing: its US address must keep leading there, with or without a capture.
    [Fact]
    public async Task AHomeListingStandingInForTheUsLineAnswersForItsUsTicker()
    {
        var issuer = Canadian("DRYGF", "1001", "DRYG");
        await Seed(issuer);
        var us = issuer.Presentation.Listing;
        var home = us.Security.Listings.Single(listing => listing.MarketCountryCode == "CA");
        issuer.Presentation.PreviousListing = us;
        issuer.Presentation.Listing = home;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var repository = new EquityIssuerRepository(DbContext);

        var venue = (await Presentations())[issuer.Id];

        (venue.ListingId, venue.Ticker, venue.UsTicker).Should().Be((home.Id, "DRYG", "DRYGF"));
        (await repository.GetUsByTicker("DRYGF")).Id.Should().Be(issuer.Id);
        (await repository.GetPrimaryUsByTicker("DRYGF")).Id.Should().Be(issuer.Id);
        (await repository.GetByCikTolerant("1001")).Id.Should().Be(issuer.Id);
        (await repository.ResolveByTicker("DRYGF")).Stock.Id.Should().Be(issuer.Id);
        (await repository.GetUsByTicker("DRYG")).Should().BeNull();
        (await repository.DescribeRetiredUsTicker("DRYGF")).AnyRetired.Should().BeFalse();
    }

    // An over-the-counter US line yields only to a full line: a Xetra quotation the company never requested is no home,
    // though an EEA share on an EEA market otherwise is one.
    [Fact]
    public async Task ASecondLineIsNeverTheHomeListing()
    {
        var issuer = Abroad("CABGY", "1014", "DK0010181759", ("XETR", "DE", "CBGB"));
        issuer
            .Presentation.Listing.Security.Listings.Single(line =>
                line.MarketIdentifierCode == "XETR"
            )
            .IsSecondLine = true;
        await Seed(issuer);
        Observe("1014", "CABGY", "OTC", Newest, Newest);
        await DbContext.SaveChangesAsync();

        (await Presentations()).Should().BeEmpty();

        AddLine(issuer, "XCSE", "DK", "CARL-B");
        await DbContext.SaveChangesAsync();

        (await Presentations())[issuer.Id].MarketIdentifierCode.Should().Be("XCSE");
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
        AddLine(issuer, "XTSX", "CA", venueTicker);
        return issuer;
    }

    private static EquityIssuer Abroad(
        string usTicker,
        string cik,
        string isin,
        params (string Mic, string Country, string Ticker)[] lines
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: usTicker,
            Name: $"{usTicker} plc",
            Cik: cik,
            Isin: isin
        );
        foreach (var (mic, country, ticker) in lines)
            AddLine(issuer, mic, country, ticker);
        return issuer;
    }

    private static void AddLine(EquityIssuer issuer, string mic, string country, string ticker)
    {
        var security = issuer.Presentation.Listing.Security;
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                EquitySecurityId = security.Id,
                Ticker = ticker,
                MarketCountryCode = country,
                MarketIdentifierCode = mic,
                IdentityState = EquityIdentityState.Verified,
                IdentitySourceUrl = "https://example.test/venue",
                TradingCurrency = "EUR",
                QuoteUnitMultiplier = 1m,
                Active = true,
                IsDirectoryListed = true,
            }
        );
    }

    private async Task Seed(params EquityIssuer[] issuers)
    {
        DbContext.Set<EquityIssuer>().AddRange(issuers);
        await DbContext.SaveChangesAsync();
    }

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
