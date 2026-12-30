using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Mcp.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.BusinessLogic.Search.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Contracts;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// ListFilings keeps reading stored documents for US tickers, market-wide feeds and listings with no
// register coverage; when a host registers IListingFilingSource, a covered listing outside the US
// delegates to that source with validated arguments, recorded issuer lines resolve through it, and
// a US ticker with no stored documents ends with the host's pointer to covered listings elsewhere.
public class RagSearchToolsListingSourceTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static RagSearchTools Sut(
        EquiblesFinancialDbContext db,
        ISecDocumentService docService = null,
        IListingFilingSource source = null,
        IRetiredTickerSource retiredTickers = null
    )
    {
        docService ??= EmptyDocService();
        return new RagSearchTools(
            Substitute.For<IRagManager>(),
            docService,
            new EquityIssuerRepository(db),
            new DocumentRepository(db),
            Substitute.For<IFileManager>(),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<RagSearchTools>>(),
            listingFilingSource: source,
            retiredTickers: retiredTickers
        );
    }

    private static ISecDocumentService EmptyDocService()
    {
        var service = Substitute.For<ISecDocumentService>();
        service
            .CountDocuments(
                Arg.Any<string>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DocumentType>(),
                Arg.Any<string>()
            )
            .Returns(0);
        service
            .GetRecentDocuments(
                Arg.Any<string>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<DocumentType>(),
                Arg.Any<string>()
            )
            .Returns(new List<SecDocumentInfo>());
        return service;
    }

    private static IListingFilingSource CoveredSource()
    {
        var source = Substitute.For<IListingFilingSource>();
        source.CoversListing(Arg.Any<EquityListing>(), Arg.Any<CancellationToken>()).Returns(true);
        source
            .Read(Arg.Any<ListingFilingQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => $"register {call.Arg<ListingFilingQuery>().Symbol}");
        return source;
    }

    private static async Task<EquityIssuer> SeedVenue(
        EquiblesFinancialDbContext db,
        string ticker,
        string country,
        string mic,
        string name
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified
        );
        db.Add(issuer);
        await db.SaveChangesAsync();
        return issuer;
    }

    [Fact]
    public async Task CoveredVenueSymbol_DelegatesToHostSource_WithValidatedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "HBFG", "CA", "XCNQ", "Happy Belly Food Group Inc.");
        var source = CoveredSource();

        var result = await Sut(db, source: source)
            .ListFilings(
                "XCNQ:HBFG",
                page: 2,
                maxItems: 25,
                startDate: new DateTime(2026, 1, 1),
                endDate: new DateTime(2026, 6, 30),
                query: " financial statements ",
                regime: " register-a "
            );

        result.Should().Be("register XCNQ:HBFG");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingFilingQuery>(q =>
                    q.Issuer.Id == issuer.Id
                    && q.Listing.MarketIdentifierCode == "XCNQ"
                    && q.Symbol == "XCNQ:HBFG"
                    && q.Page == 2
                    && q.MaxItems == 25
                    && q.StartDate == new DateOnly(2026, 1, 1)
                    && q.EndDate == new DateOnly(2026, 6, 30)
                    && q.Query == "financial statements"
                    && q.Regime == "register-a"
                    && q.RecordedLineNotice == null
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task UncoveredVenueSymbol_WithoutQueryOrRegime_UsesBuiltInStoredDocumentsPath()
    {
        await using var db = NewDb();
        await SeedVenue(db, "7203", "JP", "XTKS", "Toyota Motor Corp.");
        var source = Substitute.For<IListingFilingSource>();
        source.CoversListing(Arg.Any<EquityListing>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await Sut(db, source: source).ListFilings("XTKS:7203");

        result.Should().Be("No documents found for ticker XTKS:7203");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingFilingQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordedLine_ResolvesThroughHostSource_AndPassesNotice()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "BCE", "CA", "XTSE", "BCE Inc.");
        var tracked = issuer.Presentation.Listing;
        var source = CoveredSource();
        source
            .ResolveRecordedListing("XTSE:BCE-PR-A", Arg.Any<CancellationToken>())
            .Returns(
                new ResolvedFilingListing(
                    issuer,
                    tracked,
                    "XTSE:BCE",
                    "Reading issuer filings through XTSE:BCE."
                )
            );

        var result = await Sut(db, source: source).ListFilings("XTSE:BCE-PR-A");

        result.Should().Be("register XTSE:BCE");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingFilingQuery>(q =>
                    q.Symbol == "XTSE:BCE"
                    && q.RecordedLineNotice == "Reading issuer filings through XTSE:BCE."
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task QueryOrRegime_WithoutHostSource_IsRefused()
    {
        await using var db = NewDb();
        await SeedVenue(db, "HBFG", "CA", "XCNQ", "Happy Belly Food Group Inc.");

        var queryResult = await Sut(db).ListFilings("XCNQ:HBFG", query: "financial");
        var regimeResult = await Sut(db).ListFilings("XCNQ:HBFG", regime: "register-a");

        queryResult.Should().Contain("query filters filing registers outside the US");
        regimeResult.Should().Contain("regime filters filing registers outside the US");
    }

    [Fact]
    public async Task UsTicker_WithQueryOrRegime_CallsHostValidation()
    {
        await using var db = NewDb();
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple Inc.",
                Cik: "0000320193"
            )
        );
        await db.SaveChangesAsync();
        var source = CoveredSource();
        source
            .ValidateStoredOnlyCall(
                Arg.Any<EquityIssuer>(),
                "annual",
                null,
                Arg.Any<CancellationToken>()
            )
            .Returns("Use SearchDocuments for US filings.");

        var result = await Sut(db, source: source).ListFilings("AAPL", query: "annual");

        result.Should().Be("Use SearchDocuments for US filings.");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingFilingQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsTicker_WithNoStoredDocuments_AppendsListingsElsewhere()
    {
        await using var db = NewDb();
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "SHOP",
                Name: "Shopify Inc.",
                Cik: "0001594805"
            )
        );
        await db.SaveChangesAsync();
        var source = CoveredSource();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns("Shopify Inc. also has filings under XTSE:SHOP.");

        var result = await Sut(db, source: source).ListFilings("SHOP");

        result
            .Should()
            .Be(
                "No documents found for ticker SHOP\n\nShopify Inc. also has filings under XTSE:SHOP."
            );
    }

    // A retired US ticker lists the filings of the company the host names, under the company's ticker, led by its
    // note; the host's refusal is the answer; a ticker that trades never reaches the host.
    [Fact]
    public async Task RetiredTicker_ListsTheCompanysFilingsLedByTheNote()
    {
        await using var db = NewDb();
        var gone = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GONE",
            Name: "Gone Corp",
            Cik: "1",
            Active: false
        );
        db.Add(gone);
        await db.SaveChangesAsync();
        var retired = Substitute.For<IRetiredTickerSource>();
        retired
            .Resolve("GONE", RetiredTickerRead.FilingList)
            .Returns(
                new RetiredTickerMatch(gone, gone.Presentation.Listing, "GONE", "Note: retired.")
            );

        var result = await Sut(db, retiredTickers: retired).ListFilings("GONE");

        result
            .Should()
            .Be("Note: retired.\n\nNo documents found for ticker GONE".ReplaceLineEndings());
    }

    // LO trades for a fund now, and a host that names the departed company's plain ticker must not list the fund's filings.
    [Fact]
    public async Task DatedSymbol_ScopesTheFilingListByItsOwnLineWhateverTickerTheHostNames()
    {
        await using var db = NewDb();
        var departed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Cik: "1424847",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Fund trust",
            Cik: "1722388"
        );
        db.AddRange(departed, fund);
        await db.SaveChangesAsync();
        var retired = Substitute.For<IRetiredTickerSource>();
        retired
            .Resolve(Arg.Any<string>(), RetiredTickerRead.FilingList)
            .Returns(
                new RetiredTickerMatch(
                    departed,
                    departed.Presentation.Listing,
                    "LO",
                    "Note: retired."
                )
            );

        var result = await Sut(db, retiredTickers: retired).ListFilings("lo@2015");

        result
            .Should()
            .Be(
                "Note: retired.\n\nNo documents found for ticker LO@2015-06-15".ReplaceLineEndings()
            );
    }

    [Fact]
    public async Task RetiredTicker_SearchRefusedByTheHost_AnswersTheRefusal()
    {
        await using var db = NewDb();
        var retired = Substitute.For<IRetiredTickerSource>();
        retired
            .Resolve("GONE", RetiredTickerRead.FilingSearch)
            .Returns(RetiredTickerMatch.Refused("Listed security 'GONE' is ambiguous."));

        var result = await Sut(db, retiredTickers: retired).SearchDocuments("revenue", "GONE");

        result.Should().Be("Listed security 'GONE' is ambiguous.");
    }

    [Fact]
    public async Task TradingTicker_NeverReachesTheRetiredTickerSource()
    {
        await using var db = NewDb();
        db.Add(Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SHOP", Name: "Shopify Inc."));
        await db.SaveChangesAsync();
        var retired = Substitute.For<IRetiredTickerSource>();

        var result = await Sut(db, retiredTickers: retired).ListFilings("SHOP");

        result.Should().Be(await Sut(db).ListFilings("SHOP"));
        await retired.DidNotReceiveWithAnyArgs().Resolve(default, default);
    }

    [Fact]
    public async Task InvalidDateRange_IsRefusedBeforeHostSourceRuns()
    {
        await using var db = NewDb();
        await SeedVenue(db, "HBFG", "CA", "XCNQ", "Happy Belly Food Group Inc.");
        var source = CoveredSource();

        var result = await Sut(db, source: source)
            .ListFilings(
                "XCNQ:HBFG",
                startDate: new DateTime(2026, 6, 1),
                endDate: new DateTime(2026, 1, 1)
            );

        result.Should().Contain("is after endDate");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingFilingQuery>(), Arg.Any<CancellationToken>());
    }
}
