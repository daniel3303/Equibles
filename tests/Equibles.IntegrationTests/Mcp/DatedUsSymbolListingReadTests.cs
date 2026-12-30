using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Mcp.Tools;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A read kept per listing takes the rows of the line a dated symbol names, never those of another line of the same
/// company under the same ticker: BACK was listed until 2009-03-02 and is listed again today. A line whose company only
/// changed ticker (OLDT, now NEWT) keeps its bars on the line that trades, so a dated read of it ends where OLDT did.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DatedUsSymbolListingReadTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Dated = "BACK@2009-03-02";
    private const string Note = "Note: read by its dated symbol.";
    private const string DatedFormerTicker = "OLDT@2020-06-01";

    [Fact]
    public async Task CongressTools_DatedSymbol_ReadOnlyTheTradesOfItsOwnLine()
    {
        var (issuer, ended, _) = await SeedListedTwice();
        var member = new CongressMember
        {
            Name = "Jane Member",
            Position = CongressPosition.Senator,
        };
        DbContext.AddRange(
            member,
            Trade(member, issuer, new DateOnly(2009, 2, 10), "Earlier line"),
            Trade(member, issuer, new DateOnly(2026, 1, 20), "Current line")
        );
        await DbContext.SaveChangesAsync();
        var tools = new CongressTools(
            new CongressionalTradeRepository(DbContext),
            new CongressMemberRepository(DbContext),
            new CongressionalAnnualDisclosureRepository(DbContext),
            new CongressMemberTermRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<CongressTools>(),
            Source(issuer, ended)
        );

        var datedToday = await tools.GetCongressionalTrades(Dated, startDate: "2026-01-01");
        var datedThen = await tools.GetCongressionalTrades(Dated, startDate: "2009-01-01");
        var memberToday = await tools.GetMemberTrades(
            "Jane Member",
            startDate: "2026-01-01",
            ticker: Dated
        );
        var memberThen = await tools.GetMemberTrades(
            "Jane Member",
            startDate: "2009-01-01",
            ticker: Dated
        );
        var bare = await tools.GetCongressionalTrades("BACK", startDate: "2026-01-01");

        datedToday.Should().Contain($"No congressional trades found for {Dated} between");
        datedThen.Should().Contain($"Congressional trades for {Dated} (Listed again),");
        datedThen.Should().Contain("Earlier line").And.NotContain("Current line");
        memberToday
            .Should()
            .Contain("No trades found for Jane Member")
            .And.Contain($" in {Dated} ");
        memberThen.Should().Contain("Trades by Jane Member").And.Contain($" in {Dated},");
        memberThen.Should().Contain("Earlier line").And.NotContain("Current line");
        bare.Should().Contain("Congressional trades for BACK (").And.Contain("Current line");
    }

    // Between two ended lines and the current one, each trade belongs to the line listed that day. With an ended line of
    // no known date in between, no trade can be told to belong to either.
    [Fact]
    public async Task OfRetiredLine_TheTradesDayDecidesBetweenLinesOfOneTicker()
    {
        var (issuer, ended, _) = await SeedListedTwice();
        var first = AddLine(issuer, "BACK", new DateOnly(2004, 5, 6));
        var member = new CongressMember
        {
            Name = "Jane Member",
            Position = CongressPosition.Senator,
        };
        DbContext.Add(member);
        foreach (
            var day in new[]
            {
                new DateOnly(2004, 5, 6),
                new DateOnly(2004, 5, 7),
                new DateOnly(2009, 3, 2),
                new DateOnly(2009, 3, 3),
            }
        )
            DbContext.Add(Trade(member, issuer, day, $"{day:yyyy-MM-dd}"));
        await DbContext.SaveChangesAsync();

        async Task<List<string>> Assets(EquityListing line) =>
            await CongressionalTradeRepository
                .OfRetiredLine(DbContext.Set<CongressionalTrade>(), issuer, line)
                .OrderBy(trade => trade.TransactionDate)
                .Select(trade => trade.AssetName)
                .ToListAsync();

        (await Assets(first)).Should().Equal("2004-05-06");
        (await Assets(ended)).Should().Equal("2004-05-07", "2009-03-02");

        AddLine(issuer, "BACK", null);
        await DbContext.SaveChangesAsync();
        (await Assets(ended)).Should().BeEmpty();
    }

    // The current line split two for one twice since, once recorded on the listing and once by ticker alone. Neither
    // changes what the earlier line reported.
    [Fact]
    public async Task ShortDataTools_DatedSymbol_ReturnTheEndedLinesRowsOnItsOwnShareBasis()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        SeedSplitsOfTheCurrentLine(issuer, current);
        foreach (
            var (line, year, shares) in new[] { (ended, 2009, 1_234), (current, 2026, 98_765) }
        )
        {
            DbContext.Add(
                new DailyShortVolume
                {
                    EquityListingId = line.Id,
                    ListedTicker = "BACK",
                    Date = new DateOnly(year, 2, 10),
                    ShortVolume = shares,
                    TotalVolume = 1_000_000,
                    Market = "Q",
                }
            );
            DbContext.Add(
                new ShortInterest
                {
                    EquityListingId = line.Id,
                    ListedTicker = "BACK",
                    SettlementDate = new DateOnly(year, 2, 13),
                    CurrentShortPosition = shares,
                    PreviousShortPosition = shares,
                    AverageDailyVolume = 500,
                    DaysToCover = 2m,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        var tools = new ShortDataTools(
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            null,
            new StockSplitRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            [],
            ErrorManager,
            NullLogger<ShortDataTools>(),
            retiredTickers: Source(issuer, ended)
        );

        var volume = await tools.GetShortVolume(Dated, "2009-02-01", "2009-02-28");
        var interest = await tools.GetShortInterest(Dated, "2009-02-01", "2009-02-28");
        var volumeToday = await tools.GetShortVolume(Dated, "2026-01-01", "2026-03-31");
        var interestToday = await tools.GetShortInterest(Dated, "2026-01-01", "2026-03-31");

        volume.Should().Contain($"Daily short volume for {Dated} (Listed again):");
        volume.Should().Contain("| 2009-02-10 | 1,234 |");
        interest.Should().Contain($"Short interest for {Dated} (Listed again):");
        interest.Should().Contain("| 2009-02-13 | 1,234 |");
        volumeToday.Should().Contain($"No short volume data found for {Dated}");
        volumeToday.Should().NotContain("98,765");
        interestToday.Should().Contain($"No short interest data found for {Dated}");
        interestToday.Should().NotContain("98,765");
    }

    [Fact]
    public async Task OffExchangeVolumeAndFails_DatedSymbol_ReturnTheEndedLinesRows()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        SeedSplitsOfTheCurrentLine(issuer, current);
        foreach (
            var (line, year, shares) in new[] { (ended, 2009, 1_234), (current, 2026, 98_765) }
        )
        {
            DbContext.Add(
                new OffExchangeVolume
                {
                    EquityListingId = line.Id,
                    ListedTicker = "BACK",
                    WeekStartDate = new DateOnly(year, 2, 9),
                    AtsVolume = shares,
                    AtsTradeCount = 7,
                }
            );
            DbContext.Add(
                new FailToDeliver
                {
                    EquityListingId = line.Id,
                    ListedTicker = "BACK",
                    SettlementDate = new DateOnly(year, 2, 10),
                    Quantity = shares,
                    Price = 3m,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        var volumes = new OffExchangeVolumeTools(
            new OffExchangeVolumeRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<OffExchangeVolumeTools>(),
            Source(issuer, ended)
        );
        var fails = new FailToDeliverTools(
            new FailToDeliverRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            ErrorManager,
            NullLogger<FailToDeliverTools>(),
            Source(issuer, ended)
        );

        var volume = await volumes.GetOffExchangeVolume(Dated, "2009-02-01", "2009-02-28");
        var failed = await fails.GetFailsToDeliver(Dated, "2009-02-01", "2009-02-28");
        var volumeToday = await volumes.GetOffExchangeVolume(Dated, "2026-01-01", "2026-03-31");
        var failedToday = await fails.GetFailsToDeliver(Dated, "2026-01-01", "2026-03-31");

        volume.Should().Contain($"volume for {Dated} (Listed again):");
        volume.Should().Contain("| 2009-02-09 | 1,234 |");
        failed.Should().Contain($"Fails-to-deliver for {Dated} (Listed again):");
        failed.Should().Contain("| 2009-02-10 | 1,234 |");
        volumeToday.Should().Contain($"found for {Dated}").And.NotContain("98,765");
        failedToday.Should().Contain($"No FTD data found for {Dated}").And.NotContain("98,765");
    }

    [Fact]
    public async Task DividendHistory_DatedSymbol_ReturnsTheEndedLinesPayments()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        DbContext.AddRange(
            Dividend(issuer, ended, new DateOnly(2008, 11, 3), 0.11m),
            Dividend(issuer, current, new DateOnly(2026, 2, 3), 0.99m)
        );
        await DbContext.SaveChangesAsync();
        var tools = Dividends(Source(issuer, ended));

        var history = await tools.GetDividendHistory(Dated);
        var later = await tools.GetDividendHistory(Dated, startDate: new DateTime(2026, 1, 1));

        history.Should().Contain($"Dividend history for Listed again ({Dated})");
        history.Should().Contain("2008-11-03 | $0.11").And.NotContain("0.99");
        later
            .Should()
            .Contain($"No stored cash-dividend records match the ex-date range for {Dated}.");
    }

    // The host proves OLDT became NEWT and answers price history from NEWT's bars. The bare former ticker reads them all;
    // the dated symbol stops where OLDT ended, so none of its history reads can carry a current close.
    [Fact]
    public async Task PriceAndDividendHistory_DatedFormerTicker_EndWithTheLineTheSymbolNames()
    {
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed Corp", Cik: "5101");
        renamed.Presentation.Listing.TradingCurrency = "USD";
        AddLine(renamed, "OLDT", new DateOnly(2020, 6, 1));
        DbContext.Add(renamed);
        var trading = renamed.Presentation.Listing;
        foreach (
            var (day, close) in new[]
            {
                (new DateOnly(2020, 5, 27), 10m),
                (new DateOnly(2020, 5, 28), 11m),
                (new DateOnly(2020, 5, 29), 12m),
                (new DateOnly(2026, 3, 2), 99.5m),
            }
        )
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = trading.Id,
                    Date = day,
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = close,
                    Volume = 1_000,
                }
            );
        DbContext.AddRange(
            Dividend(renamed, trading, new DateOnly(2020, 3, 2), 0.11m),
            Dividend(renamed, trading, new DateOnly(2026, 2, 2), 0.99m)
        );
        await DbContext.SaveChangesAsync();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve(Arg.Is<string>(t => t.StartsWith("OLDT")), RetiredTickerRead.PriceHistory)
            .Returns(new RetiredTickerMatch(renamed, trading, "NEWT", Note));
        var prices = new StockPriceTools(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            retiredTickers: source
        );

        var dated = await prices.GetStockPrices(DatedFormerTicker, "2020-05-01", "2026-12-01");
        var after = await prices.GetStockPrices(DatedFormerTicker, "2026-01-01", "2026-12-01");
        var indicators = await prices.GetTechnicalIndicators(
            DatedFormerTicker,
            "sma(2)",
            "2020-05-01",
            "2026-12-01"
        );
        var bare = await prices.GetStockPrices("OLDT", "2020-05-01", "2026-12-01");
        var datedDividends = await Dividends(source).GetDividendHistory(DatedFormerTicker);
        var bareDividends = await Dividends(source).GetDividendHistory("OLDT");

        dated.Should().Contain($"Daily prices for {DatedFormerTicker} (Renamed Corp):");
        dated.Should().Contain("| 2020-05-29 |").And.NotContain("99.5");
        after.Should().Contain("This listing is retired").And.Contain("to 2020-05-29.");
        after.Should().Contain(DatedFormerTicker).And.NotContain("99.5");
        indicators.Should().Contain("| 2020-05-29 | 12.00 | 11.5");
        indicators.Should().NotContain("2026-03-02").And.NotContain("99.5");
        bare.Should().Contain("Daily prices for NEWT (Renamed Corp):").And.Contain("99.5");
        datedDividends.Should().Contain($"Renamed Corp ({DatedFormerTicker})");
        datedDividends.Should().Contain("2020-03-02").And.NotContain("2026-02-02");
        bareDividends.Should().Contain("Renamed Corp (NEWT)").And.Contain("2026-02-02");
    }

    // Company-level answers name the departed company by the symbol that reads it, never by the reused ticker alone.
    [Fact]
    public async Task OwnershipTools_DatedSymbolOfAReusedTicker_NameTheCompanyByItsDatedSymbol()
    {
        const string lorillard = "LO@2015-06-15";
        var departed = EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Cik: "0001424847",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust", Cik: "0001722388");
        DbContext.AddRange(departed, fund);
        await DbContext.SaveChangesAsync();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve(lorillard, RetiredTickerRead.Company)
            .Returns(new RetiredTickerMatch(departed, departed.Presentation.Listing, "LO", Note));
        var issuers = new EquityIssuerRepository(DbContext);
        var holdings = new InstitutionalHoldingRepository(DbContext);
        var holders = new InstitutionalHolderRepository(DbContext);
        var ownership = new StockOwnershipTools(
            issuers,
            null,
            new StockBeneficialOwnershipReader(holdings, new StockSplitRepository(DbContext)),
            ErrorManager,
            NullLogger<StockOwnershipTools>(),
            retiredTickers: source
        );
        var signals = new HolderSignalsTools(
            issuers,
            new HolderSignalsReader(
                new HolderSignalsRepository(DbContext),
                holdings,
                holders,
                issuers,
                new MemoryCache(new MemoryCacheOptions())
            ),
            null,
            ErrorManager,
            NullLogger<HolderSignalsTools>(),
            retiredTickers: source
        );

        (await ownership.GetBeneficialOwnership(lorillard))
            .Should()
            .Be($"No Schedule 13D or 13G filings found for Lorillard, Inc. ({lorillard}).");
        (await ownership.GetBeneficialOwnership("LO"))
            .Should()
            .Be("No Schedule 13D or 13G filings found for Fund trust (LO).");
        (await signals.GetOwnershipSignals(lorillard))
            .Should()
            .Contain($"Lorillard, Inc. ({lorillard}): ");
    }

    // One company, one ticker, two lines: the first ended on 2009-03-02 and the second trades today.
    private async Task<(
        EquityIssuer Issuer,
        EquityListing Ended,
        EquityListing Current
    )> SeedListedTwice()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "BACK", Name: "Listed again", Cik: "4401");
        issuer.Presentation.Listing.TradingCurrency = "USD";
        var ended = AddLine(issuer, "BACK", new DateOnly(2009, 3, 2));
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return (issuer, ended, issuer.Presentation.Listing);
    }

    private EquityListing AddLine(EquityIssuer issuer, string ticker, DateOnly? delistedOn)
    {
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var line = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            // A stored dividend must be in its listing's currency.
            TradingCurrency = "USD",
            Active = false,
            DelistedOn = delistedOn,
        };
        security.Listings.Add(line);
        issuer.Securities.Add(security);
        if (DbContext.Entry(issuer).State != EntityState.Detached)
            DbContext.Add(security);
        return line;
    }

    private void SeedSplitsOfTheCurrentLine(EquityIssuer issuer, EquityListing current)
    {
        DbContext.AddRange(
            Split(new DateOnly(2020, 6, 1), current.Id),
            Split(new DateOnly(2022, 6, 1), null)
        );

        StockSplit Split(DateOnly effective, Guid? listingId) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = listingId,
                PriceSeriesTicker = "BACK",
                EffectiveDate = effective,
                Numerator = 2,
                Denominator = 1,
            };
    }

    private DividendTools Dividends(IRetiredTickerSource source) =>
        new(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<DividendTools>(),
            retiredTickers: source
        );

    // A host that names the ended line for every read of the dated symbol.
    private static IRetiredTickerSource Source(EquityIssuer issuer, EquityListing line)
    {
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve(Dated, Arg.Any<RetiredTickerRead>())
            .Returns(new RetiredTickerMatch(issuer, line, line.Ticker, Note));
        return source;
    }

    private static CashDividend Dividend(
        EquityIssuer issuer,
        EquityListing line,
        DateOnly exDate,
        decimal amount
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = line.Id,
            Currency = "USD",
            ExDate = exDate,
            AmountPerShare = amount,
        };

    private static CongressionalTrade Trade(
        CongressMember member,
        EquityIssuer issuer,
        DateOnly day,
        string asset
    ) =>
        new()
        {
            CongressMember = member,
            CongressMemberId = member.Id,
            EquityIssuerId = issuer.Id,
            FiledTicker = "BACK",
            TransactionDate = day,
            FilingDate = day.AddDays(30),
            TransactionType = CongressTransactionType.Purchase,
            OwnerType = "",
            AssetName = asset,
            AssetType = "ST",
            AmountFrom = 1_001,
            AmountTo = 15_000,
        };
}
