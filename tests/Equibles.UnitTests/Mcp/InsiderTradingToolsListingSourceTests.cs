using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Mcp.Contracts;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// A listing outside the US files no Form 4: GetInsiderTransactions reads it through the source its country registered,
// and says plainly when no source covers that country instead of answering with an empty list.
public class InsiderTradingToolsListingSourceTests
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
                new InsiderTradingModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static InsiderTradingTools Sut(
        EquiblesFinancialDbContext db,
        params IListingInsiderSource[] sources
    ) =>
        new(
            new InsiderTransactionRepository(db),
            new InsiderOwnerRepository(db),
            new Form144FilingRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InsiderTradingTools>>(),
            sources
        );

    private static IListingInsiderSource Source(string country, string name)
    {
        var source = Substitute.For<IListingInsiderSource>();
        source.CountryCode.Returns(country);
        source.RegimeName.Returns(name);
        source
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => $"read {call.Arg<ListingInsiderQuery>().Symbol}");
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
    public async Task VenueSymbol_ReadsTheSourceOfItsCountry_WithTheCheckedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var canada = Source("CA", "Canada (SEDI)");
        var sweden = Source("SE", "Sweden (Finansinspektionen)");

        var result = await Sut(db, sweden, canada)
            .GetInsiderTransactions(
                "XTSE:RY",
                maxResults: 9999,
                fromDate: "2026-01-01",
                toDate: "2026-03-31",
                transactionType: " Buy ",
                insiderName: "Smith",
                offset: -4
            );

        result.Should().Be("read XTSE:RY");
        await sweden
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
        await canada
            .Received(1)
            .Read(
                Arg.Is<ListingInsiderQuery>(query =>
                    query.Issuer.Id == issuer.Id
                    && query.Listing.MarketIdentifierCode == "XTSE"
                    && query.Symbol == "XTSE:RY"
                    && query.MaxResults == 500
                    && query.Offset == 0
                    && query.FromDate == new DateOnly(2026, 1, 1)
                    && query.ToDate == new DateOnly(2026, 3, 31)
                    && query.TransactionType == "Buy"
                    && query.InsiderName == "Smith"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ProviderSuffix_AfterAUsMiss_ReadsTheListingItNames()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var canada = Source("CA", "Canada (SEDI)");

        var result = await Sut(db, canada).GetInsiderTransactions("RY.TO");

        result.Should().Be("read XTSE:RY");
    }

    [Fact]
    public async Task UncoveredCountry_SaysSoAndNamesWhatIsCovered_NeverAnEmptyList()
    {
        await using var db = NewDb();
        await SeedVenue(db, "BP", "GB", "XLON", "BP p.l.c.");
        var canada = Source("CA", "Canada (SEDI)");

        var result = await Sut(db, canada).GetInsiderTransactions("XLON:BP");

        result
            .Should()
            .Be(
                "No insider regime is covered for XLON:BP (BP p.l.c.), a listing in United Kingdom, so nothing here says "
                    + "whether its insiders traded. Insider transactions cover US listings (SEC Forms 4 and 5), and listings "
                    + "in Canada (SEDI)."
            );
        await canada
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VenueSymbol_WithNoSourceRegistered_NamesTheUsRegimeAlone()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var result = await Sut(db).GetInsiderTransactions("XTSE:RY");

        result.Should().EndWith("Insider transactions cover US listings (SEC Forms 4 and 5).");
    }

    [Fact]
    public async Task VenueSymbol_InvalidDate_IsRefusedBeforeTheSourceReads()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var canada = Source("CA", "Canada (SEDI)");

        var invalid = await Sut(db, canada).GetInsiderTransactions("XTSE:RY", fromDate: "soon");
        var reversed = await Sut(db, canada)
            .GetInsiderTransactions("XTSE:RY", fromDate: "2026-02-01", toDate: "2026-01-01");

        invalid.Should().Contain("fromDate");
        reversed.Should().Be("fromDate must be on or before toDate.");
        await canada
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVenueSymbol_AnswersTheListingMiss()
    {
        await using var db = NewDb();
        var canada = Source("CA", "Canada (SEDI)");

        var result = await Sut(db, canada).GetInsiderTransactions("XTSE:NOPE");

        result.Should().StartWith("Listing 'XTSE:NOPE' not found.");
    }

    [Fact]
    public async Task UsTicker_NeverReachesAListingSource()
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
        var canada = Source("CA", "Canada (SEDI)");

        var result = await Sut(db, canada).GetInsiderTransactions("AAPL");

        result.Should().Be("No insider transactions found for AAPL.");
        await canada
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }
}
