using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Media.Data;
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

// A listing outside the US reads the fund regimes the host covers for it: GetFundsHoldingStock hands it, with the checked
// arguments, to the source the host registered; without one it keeps reading US funds' Form NPORT-P positions by ISIN.
public class NportToolsListingSourceTests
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
                new CorporateActionsModuleConfiguration(),
                new NportModule(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    // The SEC module maps vector columns the in-memory store cannot hold; N-PORT reads need only the filings.
    private sealed class NportModule : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<NportFiling>();
            builder.Entity<NportHolding>();
        }
    }

    private static NportTools Sut(
        EquiblesFinancialDbContext db,
        IListingFundOwnerSource source = null
    ) =>
        new(
            new NportFilingRepository(db),
            new EquityIssuerRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<NportTools>>(),
            source
        );

    private static IListingFundOwnerSource Source()
    {
        var source = Substitute.For<IListingFundOwnerSource>();
        source
            .Read(Arg.Any<ListingFundOwnerQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => $"read {call.Arg<ListingFundOwnerQuery>().Symbol}");
        return source;
    }

    private static async Task<EquityIssuer> SeedVenue(
        EquiblesFinancialDbContext db,
        string ticker,
        string country,
        string mic,
        string name,
        string isin = null
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified,
            Isin: isin
        );
        db.Add(issuer);
        await db.SaveChangesAsync();
        return issuer;
    }

    [Fact]
    public async Task VenueSymbol_ReachesTheHostSource_WithTheCheckedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var result = await Sut(db, source)
            .GetFundsHoldingStock(
                "XTSE:RY",
                maxResults: 9999,
                registrantOrSeries: "  iShares ",
                offset: -4,
                periodEnd: "2026-06-30"
            );

        result.Should().Be("read XTSE:RY");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingFundOwnerQuery>(query =>
                    query.Issuer.Id == issuer.Id
                    && query.Listing.MarketIdentifierCode == "XTSE"
                    && query.Symbol == "XTSE:RY"
                    && query.MaxResults == 500
                    && query.Offset == 0
                    && query.RegistrantOrSeries == "iShares"
                    && query.PeriodEnd == new DateOnly(2026, 6, 30)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ProviderSuffix_AfterAUsMiss_ReadsTheListingItNames()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var result = await Sut(db, Source()).GetFundsHoldingStock("RY.TO");

        result.Should().Be("read XTSE:RY");
    }

    [Fact]
    public async Task PeriodEnd_NotAQuarterEnd_IsRefusedBeforeTheSourceReads()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var result = await Sut(db, source).GetFundsHoldingStock("XTSE:RY", periodEnd: "2026-05-31");

        result.Should().Contain("periodEnd").And.Contain("a calendar quarter end in YYYY-MM-DD");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingFundOwnerQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsTicker_WithAPeriodEnd_IsRefused()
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

        var result = await Sut(db, Source()).GetFundsHoldingStock("AAPL", periodEnd: "2026-06-30");

        result
            .Should()
            .StartWith(
                "periodEnd reads a fund regime read one quarter at a time, which covers listings outside the US"
            );
    }

    [Fact]
    public async Task VenueSymbol_WithAPeriodEnd_AndNoSource_IsRefused()
    {
        await using var db = NewDb();
        await SeedVenue(db, "ASML", "NL", "XAMS", "ASML Holding", isin: "NL0010273215");

        var result = await Sut(db).GetFundsHoldingStock("XAMS:ASML", periodEnd: "2026-06-30");

        result
            .Should()
            .Be(
                "periodEnd reads a fund regime read one quarter at a time, and this server holds none for XAMS:ASML; "
                    + "leave periodEnd out to read Form NPORT-P."
            );
    }

    // A company may have funds report holding it only on its listing abroad: a US ticker with nothing to read ends with
    // the host's pointer to the company's covered listings outside the US, resolved from the issuer.
    [Fact]
    public async Task UsTicker_WithoutACusip_EndsWithTheListingsTheHostCoversElsewhere()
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
        var source = Source();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(call => $"Ask about {call.Arg<EquityIssuer>().Name} with XTSE:SHOP.");

        var result = await Sut(db, source).GetFundsHoldingStock("SHOP");

        result
            .Should()
            .Be(
                "No CUSIP or ISIN is on record for SHOP, so its fund ownership cannot be resolved from Form NPORT-P reports. "
                    + "Ask about Shopify Inc. with XTSE:SHOP."
            );
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingFundOwnerQuery>(), Arg.Any<CancellationToken>());
    }
}
