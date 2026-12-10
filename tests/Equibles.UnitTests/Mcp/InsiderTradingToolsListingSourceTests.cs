using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Contracts;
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

// A listing outside the US files no Form 4: GetInsiderTransactions hands it, with the checked arguments, to the source
// the host registered, and says plainly when no source is registered instead of answering with an empty list.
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
        IListingInsiderSource source = null
    ) =>
        new(
            new InsiderTransactionRepository(db),
            new InsiderOwnerRepository(db),
            new Form144FilingRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InsiderTradingTools>>(),
            source
        );

    private static IListingInsiderSource Source()
    {
        var source = Substitute.For<IListingInsiderSource>();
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
    public async Task VenueSymbol_ReachesTheHostSource_WithTheCheckedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var result = await Sut(db, source)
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
        await source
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
                    && !query.MonthlyTotals
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task VenueSymbol_MonthlyTotals_ReachTheHostSourceAsAsked()
    {
        await using var db = NewDb();
        await SeedVenue(db, "WEGE3", "BR", "BVMF", "WEG S.A.");
        var source = Source();

        var result = await Sut(db, source)
            .GetInsiderTransactions("BVMF:WEGE3", maxResults: 100, offset: 12, monthlyTotals: true);

        result.Should().Be("read BVMF:WEGE3");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingInsiderQuery>(query =>
                    query.MonthlyTotals && query.MaxResults == 100 && query.Offset == 12
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ProviderSuffix_AfterAUsMiss_ReadsTheListingItNames()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var result = await Sut(db, Source()).GetInsiderTransactions("RY.TO");

        result.Should().Be("read XTSE:RY");
    }

    // The host picks the regimes, by the listing's country or the issuer's identity, so every listing outside the US
    // reaches it, whatever its country.
    [Fact]
    public async Task VenueSymbol_InAnyCountry_ReachesTheHostSource()
    {
        await using var db = NewDb();
        await SeedVenue(db, "NDA-FI", "FI", "XHEL", "Nordea Bank Abp");
        var source = Source();

        var result = await Sut(db, source).GetInsiderTransactions("XHEL:NDA-FI");

        result.Should().Be("read XHEL:NDA-FI");
    }

    [Fact]
    public async Task VenueSymbol_WithNoSourceRegistered_SaysOnlyUsListingsAreCovered()
    {
        await using var db = NewDb();
        await SeedVenue(db, "BP", "GB", "XLON", "BP p.l.c.");

        var result = await Sut(db).GetInsiderTransactions("XLON:BP");

        result
            .Should()
            .Be(
                "No insider regime is covered for XLON:BP (BP p.l.c.), a listing in United Kingdom, so nothing here says "
                    + "whether its insiders traded. Insider transactions cover US listings (SEC Forms 4 and 5)."
            );
    }

    [Fact]
    public async Task VenueSymbol_InvalidDate_IsRefusedBeforeTheSourceReads()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var invalid = await Sut(db, source).GetInsiderTransactions("XTSE:RY", fromDate: "soon");
        var reversed = await Sut(db, source)
            .GetInsiderTransactions("XTSE:RY", fromDate: "2026-02-01", toDate: "2026-01-01");

        invalid.Should().Contain("fromDate");
        reversed.Should().Be("fromDate must be on or before toDate.");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVenueSymbol_AnswersTheListingMiss()
    {
        await using var db = NewDb();
        var outcome = AnswerOutcome.Begin();

        var result = await Sut(db, Source()).GetInsiderTransactions("XTSE:NOPE");

        result.Should().StartWith("Listing 'XTSE:NOPE' not found.");
        outcome.Read().Should().Be((AnswerOutcome.UnknownIdentifier, "XTSE:NOPE"));
    }

    private static async Task SeedApple(EquiblesFinancialDbContext db)
    {
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple Inc.",
                Cik: "0000320193"
            )
        );
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task UsTicker_NeverReachesTheListingSource()
    {
        await using var db = NewDb();
        await SeedApple(db);
        var source = Source();

        var result = await Sut(db, source).GetInsiderTransactions("AAPL");

        result.Should().Be("No insider transactions found for AAPL.");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }

    // A foreign private issuer files no Form 4: a US ticker with no rows ends with the host's pointer to the company's
    // covered listings outside the US, resolved from the issuer, never from the ticker text.
    [Fact]
    public async Task UsTicker_WithNoRows_EndsWithTheListingsTheHostCoversElsewhere()
    {
        await using var db = NewDb();
        await SeedApple(db);
        var source = Source();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(call => $"Ask about {call.Arg<EquityIssuer>().Name} with XTSE:AAPL.");

        var result = await Sut(db, source).GetInsiderTransactions("AAPL");

        result
            .Should()
            .Be("No insider transactions found for AAPL. Ask about Apple Inc. with XTSE:AAPL.");
    }

    // A host with nothing to point to leaves the US answer as it was.
    [Fact]
    public async Task UsTicker_WithNoRows_AndNoListingsElsewhere_KeepsItsAnswer()
    {
        await using var db = NewDb();
        await SeedApple(db);
        var source = Source();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns((string)null);

        var result = await Sut(db, source).GetInsiderTransactions("AAPL", insiderName: "Cook");

        result.Should().Be("No insider transactions found for AAPL matching the given filters.");
    }

    // SEC Forms 4 and 5 report transactions, not monthly totals: a US ticker asking for totals is told so rather than
    // handed a transaction list it did not ask for.
    [Fact]
    public async Task UsTicker_MonthlyTotals_AreRefused()
    {
        await using var db = NewDb();
        await SeedApple(db);
        var source = Source();

        var result = await Sut(db, source).GetInsiderTransactions("AAPL", monthlyTotals: true);

        result
            .Should()
            .StartWith("monthlyTotals reads the monthly totals a regime outside the US states");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingInsiderQuery>(), Arg.Any<CancellationToken>());
    }
}
