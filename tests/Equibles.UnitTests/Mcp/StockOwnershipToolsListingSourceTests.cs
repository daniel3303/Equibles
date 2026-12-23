using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data;
using Equibles.Holdings.Mcp.Contracts;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Media.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// Schedules 13D and 13G are US filings: GetBeneficialOwnership hands a listing outside the US, with the clamped arguments,
// to the major-holding source the host registered, and says plainly when no source is registered.
public class StockOwnershipToolsListingSourceTests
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
                new HoldingsModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static StockOwnershipTools Sut(
        EquiblesFinancialDbContext db,
        IListingMajorHoldingSource source = null
    ) =>
        new(
            new EquityIssuerRepository(db),
            null,
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(db),
                new StockSplitRepository(db)
            ),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<StockOwnershipTools>>(),
            listingSource: source
        );

    private static IListingMajorHoldingSource Source()
    {
        var source = Substitute.For<IListingMajorHoldingSource>();
        source
            .Read(Arg.Any<ListingMajorHoldingQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => $"read {call.Arg<ListingMajorHoldingQuery>().Symbol}");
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
    public async Task VenueSymbol_ReachesTheHostSource_WithTheClampedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var result = await Sut(db, source)
            .GetBeneficialOwnership("XTSE:RY", maxResults: 9999, offset: -1);

        result.Should().Be("read XTSE:RY");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingMajorHoldingQuery>(query =>
                    query.Issuer.Id == issuer.Id
                    && query.Listing.MarketIdentifierCode == "XTSE"
                    && query.Symbol == "XTSE:RY"
                    && query.MaxResults == 500
                    && query.Offset == 0
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ProviderSuffix_AfterAUsMiss_ReadsTheListingItNames()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var result = await Sut(db, Source()).GetBeneficialOwnership("RY.TO");

        result.Should().Be("read XTSE:RY");
    }

    [Fact]
    public async Task VenueSymbol_WithNoSourceRegistered_SaysOnlyUsListingsAreCovered()
    {
        await using var db = NewDb();
        await SeedVenue(db, "BP", "GB", "XLON", "BP p.l.c.");

        var result = await Sut(db).GetBeneficialOwnership("XLON:BP");

        result
            .Should()
            .Be(
                "Schedules 13D and 13G cover US listings, and this server holds no major-holding notifications for "
                    + "listings outside the US, so nothing here says who the large holders of XLON:BP are."
            );
    }

    // A company's large holders may notify only regulators abroad: a US ticker with no 13D or 13G ends with the host's
    // pointer to the company's covered listings outside the US, resolved from the issuer.
    [Fact]
    public async Task UsTicker_WithNoFilings_EndsWithTheListingsTheHostCoversElsewhere()
    {
        await using var db = NewDb();
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "SHEL",
                Name: "Shell plc",
                Cik: "0001306965"
            )
        );
        await db.SaveChangesAsync();
        var source = Source();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(call => $"Ask about {call.Arg<EquityIssuer>().Name} with XLON:SHEL.");

        var result = await Sut(db, source).GetBeneficialOwnership("SHEL");

        result
            .Should()
            .Be(
                "No Schedule 13D or 13G filings found for Shell plc (SHEL). Ask about Shell plc with XLON:SHEL."
            );
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingMajorHoldingQuery>(), Arg.Any<CancellationToken>());
    }
}
