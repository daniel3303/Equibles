using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Tools;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// GetDividendHistory hands a host the returned dividend page, total matching count, and listing context,
// and records nothing when no dividend rows are returned.
public class DividendToolsCaptureTests
{
    [Fact]
    public async Task GetDividendHistory_UsListingWithClassifiedDividends_RecordsExactPageAndFields()
    {
        await using var ctx = NewContext();
        var stock = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc.", Cik: "0000320193");
        ctx.Add(stock);
        ctx.SaveChanges();
        var listing = stock.Presentation.Listing;

        var newer = new CashDividend
        {
            EquityIssuerId = stock.Id,
            EquityListingId = listing.Id,
            Currency = "USD",
            ExDate = new DateOnly(2025, 5, 12),
            RecordDate = new DateOnly(2025, 5, 13),
            PaymentDate = new DateOnly(2025, 5, 16),
            AmountPerShare = 5m,
            InKindPerShare = 3m,
            ReturnOfCapitalPerShare = 1m,
            Kinds =
                CashDividendKinds.Dividend
                | CashDividendKinds.Amortization
                | CashDividendKinds.DistributionInShares,
            Source = CashDividendSource.External,
        };
        var older = new CashDividend
        {
            EquityIssuerId = stock.Id,
            EquityListingId = listing.Id,
            Currency = "USD",
            ExDate = new DateOnly(2025, 2, 10),
            AmountPerShare = 0.25m,
            InKindPerShare = 0m,
            Source = CashDividendSource.ChartFeed,
        };
        ctx.AddRange(older, newer);
        ctx.SaveChanges();

        using var scope = McpResultCapture.Begin();
        var text = await Tools(ctx).GetDividendHistory("AAPL");

        var capture = scope.Get<DividendHistoryCapture>();
        capture.Should().NotBeNull();
        capture.ListingId.Should().Be(listing.Id);
        capture.Symbol.Should().Be("AAPL");
        capture.Label.Should().Be("Apple Inc. (AAPL)");
        capture.IsVenue.Should().BeFalse();
        capture.TotalCount.Should().Be(2);
        capture.Offset.Should().Be(0);
        capture.StartDate.Should().BeNull();
        capture.EndDate.Should().BeNull();
        capture.RetiredNotice.Should().BeNull();
        capture
            .Dividends.Select(d => d.ExDate)
            .Should()
            .Equal(new DateOnly(2025, 5, 12), new DateOnly(2025, 2, 10));
        capture.Dividends[0].RecordDate.Should().Be(new DateOnly(2025, 5, 13));
        capture.Dividends[0].PaymentDate.Should().Be(new DateOnly(2025, 5, 16));
        capture.Dividends[0].AmountPerShare.Should().Be(5m);
        capture.Dividends[0].InKindPerShare.Should().Be(3m);
        capture.Dividends[0].ReturnOfCapitalPerShare.Should().Be(1m);
        capture.Dividends[0].Kinds.Should().Be(newer.Kinds);
        text.Should().Contain("2025-05-12 | 2025-05-13 | 2025-05-16 | $2.00 | $3.00");
    }

    [Fact]
    public async Task GetDividendHistory_VenueListingAndPagedRange_RecordsVenueFlagRangeAndOffset()
    {
        await using var ctx = NewContext();
        var lvmh = EquityIssuerSeed.Create(
            Ticker: "MC",
            Name: "LVMH",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        lvmh.Presentation.Listing.IdentitySourceUrl = "https://example.test/amf/mc";
        ctx.Add(lvmh);
        ctx.SaveChanges();
        var listing = lvmh.Presentation.Listing;

        ctx.AddRange(
            Dividend(lvmh.Id, listing.Id, "EUR", new DateOnly(2024, 12, 2), 5.5m),
            Dividend(lvmh.Id, listing.Id, "EUR", new DateOnly(2025, 4, 24), 7.5m),
            Dividend(lvmh.Id, listing.Id, "EUR", new DateOnly(2025, 12, 1), 6.0m),
            Dividend(lvmh.Id, listing.Id, "EUR", new DateOnly(2026, 4, 23), 8.0m)
        );
        ctx.SaveChanges();

        using var scope = McpResultCapture.Begin();
        var text = await Tools(ctx)
            .GetDividendHistory(
                "XPAR:MC",
                startDate: new DateTime(2025, 1, 1),
                endDate: new DateTime(2026, 12, 31),
                maxResults: 1,
                offset: 1
            );

        var capture = scope.Get<DividendHistoryCapture>();
        capture.Should().NotBeNull();
        capture.ListingId.Should().Be(listing.Id);
        capture.Symbol.Should().Be("XPAR:MC");
        capture.Label.Should().Be("LVMH (XPAR:MC)");
        capture.IsVenue.Should().BeTrue();
        capture.TotalCount.Should().Be(3);
        capture.Offset.Should().Be(1);
        capture.StartDate.Should().Be(new DateOnly(2025, 1, 1));
        capture.EndDate.Should().Be(new DateOnly(2026, 12, 31));
        capture.RetiredNotice.Should().BeNull();
        capture.Dividends.Should().ContainSingle();
        capture.Dividends[0].ExDate.Should().Be(new DateOnly(2025, 12, 1));
        capture.Dividends[0].AmountPerShare.Should().Be(6.0m);
        capture.Dividends[0].Currency.Should().Be("EUR");
        text.Should().Contain("2025-12-01 | 6.00 EUR").And.Contain("pass offset=2 to continue");
    }

    [Fact]
    public async Task GetDividendHistory_RetiredUsTicker_RecordsRetiredNotice()
    {
        await using var ctx = NewContext();
        var retired = EquityIssuerSeed.Create(
            Ticker: "GONE",
            Name: "Gone Corp",
            Cik: "0000000001",
            Active: false
        );
        ctx.Add(retired);
        ctx.SaveChanges();
        var listing = retired.Presentation.Listing;
        ctx.Add(Dividend(retired.Id, listing.Id, "USD", new DateOnly(2024, 5, 1), 0.5m));
        ctx.SaveChanges();

        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve("GONE", RetiredTickerRead.PriceHistory)
            .Returns(
                new RetiredTickerMatch(retired, listing, "GONE", "Note: 'GONE' no longer trades.")
            );

        using var scope = McpResultCapture.Begin();
        var text = await Tools(ctx, source).GetDividendHistory("GONE");

        var capture = scope.Get<DividendHistoryCapture>();
        capture.Should().NotBeNull();
        capture.ListingId.Should().Be(listing.Id);
        capture.Symbol.Should().Be("GONE");
        capture.RetiredNotice.Should().Be("Note: 'GONE' no longer trades.");
        text.Should().StartWith("Note: 'GONE' no longer trades.");
    }

    [Fact]
    public async Task GetDividendHistory_InvertedDateRange_RecordsNothing()
    {
        await using var ctx = NewContext();

        using var scope = McpResultCapture.Begin();
        var text = await Tools(ctx)
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2025, 8, 1),
                endDate: new DateTime(2025, 5, 1)
            );

        text.Should().Contain("is after endDate");
        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task GetDividendHistory_UnknownTicker_RecordsNothing()
    {
        await using var ctx = NewContext();

        using var scope = McpResultCapture.Begin();
        var text = await Tools(ctx).GetDividendHistory("ZZZZ");

        text.Should().Contain("not found");
        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task GetDividendHistory_EmptyHistoryOrOffsetPastEnd_RecordsNothing()
    {
        await using var ctx = NewContext();
        var empty = EquityIssuerSeed.Create(Ticker: "NODV", Name: "No Div Corp", Cik: "0000000002");
        var paid = EquityIssuerSeed.Create(Ticker: "PAID", Name: "Paid Corp", Cik: "0000000003");
        ctx.AddRange(empty, paid);
        ctx.SaveChanges();
        ctx.Add(
            Dividend(paid.Id, paid.Presentation.Listing.Id, "USD", new DateOnly(2025, 5, 1), 1m)
        );
        ctx.SaveChanges();

        using (var emptyScope = McpResultCapture.Begin())
        {
            var text = await Tools(ctx).GetDividendHistory("NODV");
            text.Should().Contain("No cash-dividend records are stored");
            emptyScope.Results.Should().BeEmpty();
        }

        using (var pastEndScope = McpResultCapture.Begin())
        {
            var text = await Tools(ctx).GetDividendHistory("PAID", offset: 1);
            text.Should().Contain("No results at offset 1");
            pastEndScope.Results.Should().BeEmpty();
        }
    }

    private static CashDividend Dividend(
        Guid issuerId,
        Guid listingId,
        string currency,
        DateOnly exDate,
        decimal amount
    ) =>
        new()
        {
            EquityIssuerId = issuerId,
            EquityListingId = listingId,
            Currency = currency,
            ExDate = exDate,
            AmountPerShare = amount,
            Source = CashDividendSource.ChartFeed,
        };

    private static DividendTools Tools(
        EquiblesFinancialDbContext ctx,
        IRetiredTickerSource retiredTickers = null
    ) =>
        new(
            new CashDividendRepository(ctx),
            new EquityIssuerRepository(ctx),
            new ErrorManager(null),
            NullLogger<DividendTools>.Instance,
            retiredTickers: retiredTickers
        );

    private static EquiblesFinancialDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }
}
