using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Mcp.Tools;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// A tool consults the optional IRetiredTickerSource only after its own current-ticker miss: a retired ticker then reads
// the line the host names, led by the host's note; the host's refusal (two former claimants) is the answer; without a
// source, or when it has no answer, the tool's own miss stands; a ticker that trades and a MIC:TICKER never reach it.
public class RetiredTickerSourceToolTests
{
    private const string RetiredNote = "Note: 'GONE' no longer trades.";

    [Fact]
    public async Task ListingRead_RetiredTicker_ReadsTheRetiredLineLedByTheNote()
    {
        var (options, retired, listing) = SeedRetired();
        var source = Source(
            new RetiredTickerMatch(retired, listing, "GONE", RetiredNote),
            RetiredTickerRead.Listing
        );
        using var ctx = NewContext(options);

        var answer = await FailsToDeliver(ctx, source)
            .GetFailsToDeliver("GONE", "2026-01-01", "2026-04-01");

        answer.Should().StartWith(RetiredNote);
        answer.Should().Contain("2026-03-02").And.Contain("1,000");
    }

    // A page past the retired line's rows is still an answer about that ticker, so it says the ticker no longer trades.
    [Fact]
    public async Task ListingRead_RetiredTickerPagedPastItsRows_StillLeadsWithTheNote()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;
        using var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CongressModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        var retired = EquityIssuerSeed.Create(
            Ticker: "GONE",
            Name: "Gone Corp",
            Cik: "1",
            Active: false
        );
        ctx.Add(retired);
        ctx.SaveChanges();
        var listing = NativeListingSeed.ForStock(ctx, retired);
        var source = Source(
            new RetiredTickerMatch(retired, listing, "GONE", RetiredNote),
            RetiredTickerRead.Listing
        );
        var tools = new CongressTools(
            new CongressionalTradeRepository(ctx),
            new CongressMemberRepository(ctx),
            new CongressionalAnnualDisclosureRepository(ctx),
            new CongressMemberTermRepository(ctx),
            new EquityIssuerRepository(ctx),
            new ErrorManager(null),
            NullLogger<CongressTools>.Instance,
            source
        );

        var answer = await tools.GetCongressionalTrades("GONE", offset: 5);

        answer.Should().StartWith(RetiredNote);
        answer.Should().Contain("No results at offset 5");
    }

    [Fact]
    public async Task ListingRead_TwoFormerClaimants_AnswersTheHostRefusal()
    {
        var (options, _, _) = SeedRetired();
        var source = Source(
            RetiredTickerMatch.Refused("Listed security 'GONE' is ambiguous."),
            RetiredTickerRead.Listing
        );
        using var ctx = NewContext(options);

        var answer = await FailsToDeliver(ctx, source).GetFailsToDeliver("GONE");

        answer.Should().Be("Listed security 'GONE' is ambiguous.");
    }

    [Fact]
    public async Task ListingRead_NoSourceOrNoAnswer_KeepsTheToolsOwnMiss()
    {
        var (options, _, _) = SeedRetired();
        using var ctx = NewContext(options);
        var withoutSource = await FailsToDeliver(ctx, null).GetFailsToDeliver("GONE");
        var silent = Substitute.For<IRetiredTickerSource>();

        var withSilentSource = await FailsToDeliver(ctx, silent).GetFailsToDeliver("GONE");

        withoutSource.Should().Be("Stock 'GONE' not found.");
        withSilentSource.Should().Be(withoutSource);
    }

    [Theory]
    [InlineData("LIVE")]
    [InlineData("XPAR:AIR")]
    public async Task ListingRead_TradingTickerOrVenueSymbol_NeverReachesTheSource(string ticker)
    {
        var (options, _, _) = SeedRetired();
        var source = Substitute.For<IRetiredTickerSource>();
        using var ctx = NewContext(options);

        var withSource = await FailsToDeliver(ctx, source).GetFailsToDeliver(ticker);
        var withoutSource = await FailsToDeliver(ctx, null).GetFailsToDeliver(ticker);

        withSource.Should().Be(withoutSource);
        await source.DidNotReceiveWithAnyArgs().Resolve(default, default);
    }

    [Fact]
    public async Task LiveOnlyRead_RetiredTicker_KeepsRefusingWithTheHostsReason()
    {
        var (options, _, _) = SeedRetired();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .DescribeLiveOnlyMiss("GONE", "current fund holders")
            .Returns("'GONE' no longer trades, so it has no current fund holders.");
        using var ctx = NewContext(options);

        var answer = await new NportTools(
            new NportFilingRepository(ctx),
            new EquityIssuerRepository(ctx),
            new ErrorManager(null),
            NullLogger<NportTools>.Instance,
            retiredTickers: source
        ).GetFundsHoldingStock("GONE");

        answer.Should().Contain("no longer trades, so it has no current fund holders");
        await source.DidNotReceiveWithAnyArgs().Resolve(default, default);
    }

    // A stored-bar read takes the retired US line after a plain US miss and before a provider suffix: GONE.PA reads the
    // line the host names although a Paris listing GONE exists, from that line's own bars.
    [Fact]
    public async Task PriceRead_RetiredLineIsTriedBeforeAProviderSuffix()
    {
        var options = NewOptions();
        EquityIssuer retired;
        EquityListing listing;
        using (var seed = NewPriceContext(options))
        {
            retired = EquityIssuerSeed.Create(Ticker: "GONE-PA", Name: "Gone Corp", Active: false);
            var paris = EquityIssuerSeed.Create(
                Ticker: "GONE",
                Name: "Paris Corp",
                MarketCountryCode: "FR",
                MarketIdentifierCode: "XPAR",
                IdentityState: EquityIdentityState.Verified,
                TradingCurrency: "EUR",
                QuoteUnitMultiplier: 1m
            );
            paris.Presentation.Listing.IdentitySourceUrl = "https://example.test/exchange/gone";
            seed.AddRange(retired, paris);
            seed.SaveChanges();
            listing = retired.Presentation.Listing;
            seed.Add(Bar(listing.Id, new DateOnly(2026, 3, 2), 12.5m));
            seed.Add(Bar(paris.Presentation.Listing.Id, new DateOnly(2026, 3, 2), 99.5m));
            seed.SaveChanges();
        }
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve("GONE.PA", RetiredTickerRead.PriceHistory)
            .Returns(new RetiredTickerMatch(retired, listing, "GONE-PA", RetiredNote));
        using var ctx = NewPriceContext(options);

        var retiredAnswer = await Prices(ctx, source)
            .GetStockPrices("GONE.PA", "2026-03-01", "2026-03-03");

        retiredAnswer.Should().StartWith(RetiredNote).And.Contain("12.5").And.NotContain("99.5");
    }

    // A host that proves OLDT was NEWT's earlier ticker answers its latest close from NEWT, in one row under the ticker the
    // company trades as now, however many of the line's tickers the batch names.
    [Theory]
    [InlineData("OLDT")]
    [InlineData("OLDT", "NEWT")]
    [InlineData("NEWT", "OLDT")]
    [InlineData("OLDT", "OLDR")]
    public async Task LatestPrice_FormerTicker_AnswersOneRowUnderTheCurrentTicker(
        params string[] tickers
    )
    {
        var options = NewOptions();
        using var ctx = NewPriceContext(options);
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed Corp");
        ctx.Add(renamed);
        ctx.SaveChanges();
        var current = NativeListingSeed.ForStock(ctx, renamed);
        ctx.Add(Bar(current.Id, new DateOnly(2026, 3, 2), 12.5m));
        ctx.SaveChanges();
        var source = Substitute.For<IRetiredTickerSource>();
        foreach (var former in new[] { "OLDT", "OLDR" })
            source
                .Resolve(former, RetiredTickerRead.LatestPrice)
                .Returns(new RetiredTickerMatch(renamed, current, "NEWT", "renamed"));

        var answer = await Prices(ctx, source).GetLatestClosingPrices(tickers);

        answer.Split("| NEWT | 2026-03-02 | 12.50 |").Should().HaveCount(2);
        answer.Should().NotContain("Not found").And.NotContain("| OLDT |");
        answer.Should().Contain("OLDT → NEWT (Renamed Corp)");
    }

    // Without a proven rename the host has no current close to name, so the ticker stays a miss.
    [Fact]
    public async Task LatestPrice_NoCurrentLine_StaysNotFound()
    {
        var (options, _, _) = SeedRetired();
        using var ctx = NewContext(options);

        var answer = await Prices(ctx, Substitute.For<IRetiredTickerSource>())
            .GetLatestClosingPrices(["GONE"]);

        answer.Should().Contain("| GONE | — | Not found |");
    }

    // LO trades for a fund now, so only the dated symbol reaches the company that left it, and the answer prints a symbol
    // that reads it back.
    [Fact]
    public async Task DatedSymbol_OfAReusedTicker_ReadsTheRetiredLineAndEchoesTheDatedSymbol()
    {
        var options = NewOptions();
        using var ctx = NewPriceContext(options);
        var departed = EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust");
        ctx.AddRange(departed, fund);
        ctx.SaveChanges();
        var line = departed.Presentation.Listing;
        ctx.Add(Bar(line.Id, new DateOnly(2015, 6, 1), 72.5m));
        ctx.Add(Bar(fund.Presentation.Listing.Id, new DateOnly(2015, 6, 1), 99.5m));
        ctx.SaveChanges();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve("LO@2015-06-15", RetiredTickerRead.PriceHistory)
            .Returns(new RetiredTickerMatch(departed, line, "LO", RetiredNote));

        var answer = await Prices(ctx, source)
            .GetStockPrices("LO@2015-06-15", "2015-05-01", "2015-06-15");

        answer.Should().StartWith(RetiredNote).And.Contain("72.5").And.NotContain("99.5");
        answer.Should().Contain("LO@2015-06-15 (Lorillard, Inc.)");
        (await Prices(ctx, source).GetStockPrices("LO", "2015-05-01", "2015-06-15"))
            .Should()
            .Contain("99.5")
            .And.NotContain("LO@");
    }

    // A latest close needs a line that trades, so a dated symbol gets the row of any delisted ticker, and the rest of the
    // batch is still answered.
    [Fact]
    public async Task LatestPrice_DatedSymbol_IsRefusedLikeADelistedTicker()
    {
        var options = NewOptions();
        using var ctx = NewPriceContext(options);
        var fund = EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust");
        ctx.AddRange(
            EquityIssuerSeed.Create(
                Ticker: "LO",
                Name: "Lorillard, Inc.",
                Active: false,
                DelistedOn: new DateOnly(2015, 6, 15)
            ),
            EquityIssuerSeed.Create(
                Ticker: "GONE",
                Name: "Gone Corp",
                Active: false,
                DelistedOn: new DateOnly(2019, 4, 1)
            ),
            fund
        );
        ctx.SaveChanges();
        ctx.Add(Bar(fund.Presentation.Listing.Id, new DateOnly(2026, 3, 2), 99.5m));
        ctx.SaveChanges();

        var answer = await Prices(ctx, Substitute.For<IRetiredTickerSource>())
            .GetLatestClosingPrices(["lo@2015-06-15", "GONE", "LO"]);

        answer.Should().Contain("| LO@2015-06-15 | — | Not found |");
        answer.Should().Contain("| GONE | — | Not found |");
        answer.Should().Contain("| LO | 2026-03-02 | 99.50 |");
        answer.Should().Contain("(Lorillard, Inc.) was delisted on 2015-06-15");
        answer.Should().Contain("(Gone Corp) was delisted on 2019-04-01");
    }

    // The host proves OLDT became NEWT and names NEWT for a latest close. Only the bare former ticker takes it: a dated
    // symbol names the line that ended, whatever the host answers.
    [Fact]
    public async Task LatestPrice_DatedFormerTicker_IsRefusedThoughTheHostNamesTheCurrentLine()
    {
        var options = NewOptions();
        using var ctx = NewPriceContext(options);
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed Corp");
        var former = UsEquityDirectory.GetOrAddListing(renamed, "OLDT");
        former.Active = false;
        former.DelistedOn = new DateOnly(2020, 6, 1);
        ctx.Add(renamed);
        ctx.SaveChanges();
        var current = renamed.Presentation.Listing;
        ctx.Add(Bar(current.Id, new DateOnly(2026, 3, 2), 12.5m));
        ctx.SaveChanges();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve(Arg.Any<string>(), RetiredTickerRead.LatestPrice)
            .Returns(new RetiredTickerMatch(renamed, current, "NEWT", "renamed"));

        var dated = await Prices(ctx, source).GetLatestClosingPrices(["OLDT@2020-06-01"]);
        var bare = await Prices(ctx, source).GetLatestClosingPrices(["OLDT"]);

        dated.Should().Contain("| OLDT@2020-06-01 | — | Not found |").And.NotContain("12.50");
        dated.Should().Contain("'OLDT@2020-06-01' is now listed as 'NEWT' (Renamed Corp)");
        bare.Should().Contain("| NEWT | 2026-03-02 | 12.50 |");
    }

    // Current fund holders need a line that trades, so a dated symbol gets the host's refusal, never the holders of the
    // fund that trades as LO now.
    [Fact]
    public async Task LiveOnlyRead_DatedSymbol_KeepsRefusingWithTheHostsReason()
    {
        var (options, _, _) = SeedRetired();
        using var ctx = NewContext(options);
        ctx.AddRange(
            EquityIssuerSeed.Create(
                Ticker: "LO",
                Name: "Lorillard, Inc.",
                Cik: "3",
                Active: false,
                DelistedOn: new DateOnly(2015, 6, 15)
            ),
            EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust", Cik: "4")
        );
        ctx.SaveChanges();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .DescribeLiveOnlyMiss("LO@2015-06-15", "current fund holders")
            .Returns("'LO@2015-06-15' no longer trades, so it has no current fund holders.");

        var answer = await new NportTools(
            new NportFilingRepository(ctx),
            new EquityIssuerRepository(ctx),
            new ErrorManager(null),
            NullLogger<NportTools>.Instance,
            retiredTickers: source
        ).GetFundsHoldingStock("LO@2015-06-15");

        answer.Should().Contain("no longer trades, so it has no current fund holders");
    }

    private static EquityDailyStockPrice Bar(Guid listingId, DateOnly date, decimal close) =>
        new()
        {
            EquityListingId = listingId,
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = 1000,
        };

    private static StockPriceTools Prices(
        EquiblesFinancialDbContext ctx,
        IRetiredTickerSource source
    ) =>
        new(
            new EquityDailyStockPriceRepository(ctx),
            new EquityIssuerRepository(ctx),
            new StockSplitRepository(ctx),
            new ErrorManager(null),
            NullLogger<StockPriceTools>.Instance,
            retiredTickers: source
        );

    private static EquiblesFinancialDbContext NewPriceContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new PricesModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static DbContextOptions<EquiblesFinancialDbContext> NewOptions() =>
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;

    private static IRetiredTickerSource Source(RetiredTickerMatch match, RetiredTickerRead read)
    {
        var source = Substitute.For<IRetiredTickerSource>();
        source.Resolve("GONE", read).Returns(match);
        return source;
    }

    private static FailToDeliverTools FailsToDeliver(
        EquiblesFinancialDbContext ctx,
        IRetiredTickerSource source
    ) =>
        new(
            new FailToDeliverRepository(ctx),
            new EquityIssuerRepository(ctx),
            new MemoryCache(new MemoryCacheOptions()),
            new ErrorManager(null),
            NullLogger<FailToDeliverTools>.Instance,
            source
        );

    // A delisted company whose own line carried GONE, with one stored fail on it, beside a company that trades LIVE.
    private static (
        DbContextOptions<EquiblesFinancialDbContext> Options,
        EquityIssuer Retired,
        EquityListing Listing
    ) SeedRetired()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;
        using var seed = NewContext(options);
        var retired = EquityIssuerSeed.Create(
            Ticker: "GONE",
            Name: "Gone Corp",
            Cik: "1",
            Active: false
        );
        var live = EquityIssuerSeed.Create(Ticker: "LIVE", Name: "Live Corp", Cik: "2");
        seed.AddRange(retired, live);
        seed.SaveChanges();
        var listing = NativeListingSeed.ForStock(seed, retired);
        seed.Add(
            new FailToDeliver
            {
                EquityListingId = listing.Id,
                ListedTicker = "GONE",
                SettlementDate = new DateOnly(2026, 3, 2),
                Quantity = 1000,
                Price = 10m,
            }
        );
        seed.SaveChanges();
        return (options, retired, listing);
    }

    private static EquiblesFinancialDbContext NewContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FailToDeliverOnlyModule(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    // The full Sec module registers document entities the in-memory provider cannot bind; these reads need only the
    // fails-to-deliver and N-PORT tables.
    private sealed class FailToDeliverOnlyModule : IFinancialModule
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<FailToDeliver>();
        }
    }
}
