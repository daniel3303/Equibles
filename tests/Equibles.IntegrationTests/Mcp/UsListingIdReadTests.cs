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
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A read asked for by a listing's ID takes exactly that line, never another company's under the same ticker (LO, which
/// was Lorillard's and is a fund's now) nor the same company's other line (BACK, listed until 2009-03-02 and again
/// today). The answer opens by naming the listing and prints its ticker below. None of it needs a host.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class UsListingIdReadTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task CongressTools_ById_ReadOnlyTheTradesOfThatLine()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        var member = Member();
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
            Issuers(),
            ErrorManager,
            NullLogger<CongressTools>()
        );
        var id = ended.Id.ToString();

        var today = await tools.GetCongressionalTrades(id, startDate: "2026-01-01");
        var then = await tools.GetCongressionalTrades(id, startDate: "2009-01-01");
        var memberToday = await tools.GetMemberTrades(
            member.Name,
            startDate: "2026-01-01",
            ticker: id
        );
        var memberThen = await tools.GetMemberTrades(
            member.Name,
            startDate: "2009-01-01",
            ticker: id
        );
        var active = await tools.GetCongressionalTrades(
            current.Id.ToString(),
            startDate: "2009-01-01"
        );
        var bare = await tools.GetCongressionalTrades("BACK", startDate: "2026-01-01");

        foreach (var answer in new[] { today, then, memberToday, memberThen })
            answer.Should().StartWith(Opening(ended));
        today.Should().Contain("No congressional trades found for BACK between");
        then.Should().Contain("Congressional trades for BACK (Listed again),");
        then.Should().Contain("Earlier line").And.NotContain("Current line");
        memberToday.Should().Contain("No trades found for Jane Member");
        memberThen.Should().Contain("Earlier line").And.NotContain("Current line");
        active.Should().StartWith($"Listed again (BACK), active, listing ID {current.Id}");
        active.Should().Contain("Current line").And.NotContain("Earlier line");
        bare.Should().StartWith("Congressional trades for BACK (").And.Contain("Current line");
    }

    // Between two ended lines and the current one, each trade belongs to the line listed that day. Beside an ended line of
    // no known date, no trade can be told to belong to either.
    [Fact]
    public async Task OfLine_TheTradesDayDecidesBetweenLinesOfOneTicker()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        var first = AddLine(issuer, "BACK", new DateOnly(2004, 5, 6));
        var member = Member();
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
        {
            DbContext.Add(Trade(member, issuer, day, $"{day:yyyy-MM-dd}"));
        }
        await DbContext.SaveChangesAsync();

        async Task<List<string>> Assets(EquityListing line) =>
            await CongressionalTradeRepository
                .OfLine(DbContext.Set<CongressionalTrade>(), issuer, line)
                .OrderBy(trade => trade.TransactionDate)
                .Select(trade => trade.AssetName)
                .ToListAsync();

        (await Assets(first)).Should().Equal("2004-05-06");
        (await Assets(ended)).Should().Equal("2004-05-07", "2009-03-02");
        (await Assets(current)).Should().Equal("2009-03-03");

        var undated = AddLine(issuer, "BACK", null);
        await DbContext.SaveChangesAsync();
        (await Assets(ended)).Should().BeEmpty();
        (await Assets(undated)).Should().BeEmpty();
    }

    // The current line split two for one twice since, once recorded on the listing and once by ticker alone. Neither
    // changes what the earlier line reported.
    [Fact]
    public async Task ShortDataTools_ById_ReturnThatLinesRowsOnItsOwnShareBasis()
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
            Issuers(),
            null,
            new StockSplitRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            [],
            ErrorManager,
            NullLogger<ShortDataTools>()
        );
        var id = ended.Id.ToString();

        var volume = await tools.GetShortVolume(id, "2009-02-01", "2009-02-28");
        var interest = await tools.GetShortInterest(id, "2009-02-01", "2009-02-28");
        var volumeToday = await tools.GetShortVolume(id, "2026-01-01", "2026-03-31");
        var interestToday = await tools.GetShortInterest(id, "2026-01-01", "2026-03-31");
        var score = await tools.GetShortSqueezeScores(ticker: id);

        foreach (var answer in new[] { volume, interest, volumeToday, interestToday })
            answer.Should().StartWith(Opening(ended));
        volume.Should().Contain("Daily short volume for BACK (Listed again):");
        volume.Should().Contain("| 2009-02-10 | 1,234 |");
        interest.Should().Contain("Short interest for BACK (Listed again):");
        interest.Should().Contain("| 2009-02-13 | 1,234 |");
        volumeToday.Should().Contain("No short volume data found for BACK");
        volumeToday.Should().NotContain("98,765");
        interestToday.Should().Contain("No short interest data found for BACK");
        interestToday.Should().NotContain("98,765");
        score
            .Should()
            .Be($"{Opening(ended)}: it no longer trades, so it has no short-squeeze score.");
    }

    [Fact]
    public async Task OffExchangeVolumeAndFails_ById_ReturnThatLinesRows()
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
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<OffExchangeVolumeTools>()
        );
        var fails = new FailToDeliverTools(
            new FailToDeliverRepository(DbContext),
            Issuers(),
            new MemoryCache(new MemoryCacheOptions()),
            ErrorManager,
            NullLogger<FailToDeliverTools>()
        );
        var id = ended.Id.ToString();

        var volume = await volumes.GetOffExchangeVolume(id, "2009-02-01", "2009-02-28");
        var failed = await fails.GetFailsToDeliver(id, "2009-02-01", "2009-02-28");
        var volumeToday = await volumes.GetOffExchangeVolume(id, "2026-01-01", "2026-03-31");
        var failedToday = await fails.GetFailsToDeliver(id, "2026-01-01", "2026-03-31");

        volume.Should().StartWith(Opening(ended)).And.Contain("volume for BACK (Listed again):");
        volume.Should().Contain("| 2009-02-09 | 1,234 |");
        failed.Should().StartWith(Opening(ended));
        failed.Should().Contain("Fails-to-deliver for BACK (Listed again):");
        failed.Should().Contain("| 2009-02-10 | 1,234 |");
        volumeToday.Should().Contain("found for BACK").And.NotContain("98,765");
        failedToday.Should().Contain("No FTD data found for BACK").And.NotContain("98,765");
    }

    // A row outside the line's own days is another holder's or a leftover, whatever line it is stored on.
    [Fact]
    public async Task PricesAndDividends_ById_ReadThatLineWithinItsOwnDays()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        ended.ListedOn = new DateOnly(2001, 1, 2);
        foreach (
            var (line, day, close) in new[]
            {
                (ended, new DateOnly(2000, 12, 29), 77m),
                (ended, new DateOnly(2009, 2, 26), 10m),
                (ended, new DateOnly(2009, 2, 27), 11m),
                (ended, new DateOnly(2009, 3, 2), 12m),
                (ended, new DateOnly(2009, 3, 3), 88m),
                (current, new DateOnly(2026, 3, 2), 99.5m),
            }
        )
        {
            DbContext.Add(Bar(line, day, close));
        }
        var trading = EquityIssuerSeed.Create(Ticker: "LIVE", Name: "Trading Co", Cik: "4402");
        DbContext.AddRange(
            trading,
            Bar(trading.Presentation.Listing, new DateOnly(2026, 3, 2), 55.5m),
            Dividend(issuer, ended, new DateOnly(2008, 11, 3), 0.11m),
            Dividend(issuer, ended, new DateOnly(2010, 11, 3), 0.77m),
            Dividend(issuer, current, new DateOnly(2026, 2, 3), 0.99m)
        );
        await DbContext.SaveChangesAsync();
        var prices = Prices();
        var id = ended.Id.ToString();

        var bars = await prices.GetStockPrices(id, "2000-01-01", "2026-12-01");
        var monthly = await prices.GetStockPrices(
            id,
            "2000-01-01",
            "2026-12-01",
            interval: "monthly"
        );
        var after = await prices.GetStockPrices(id, "2026-01-01", "2026-12-01");
        var indicators = await prices.GetTechnicalIndicators(
            id,
            "sma(2)",
            "2000-01-01",
            "2026-12-01"
        );
        var latest = await prices.GetLatestClosingPrices([
            id,
            trading.Presentation.Listing.Id.ToString(),
        ]);
        var dividends = await Dividends().GetDividendHistory(id);
        var later = await Dividends().GetDividendHistory(id, startDate: new DateTime(2026, 1, 1));

        bars.Should()
            .StartWith(Opening(ended))
            .And.Contain("Daily prices for BACK (Listed again):");
        bars.Should().Contain("| 2009-02-26 |").And.Contain("| 2009-03-02 |");
        foreach (var answer in new[] { bars, monthly, indicators })
            answer.Should().NotContain("77.00").And.NotContain("88.00").And.NotContain("99.5");
        monthly.Should().Contain("| 2009-03-02 |");
        after.Should().Contain("This listing is retired").And.Contain("2009-02-26 to 2009-03-02.");
        indicators.Should().StartWith(Opening(ended)).And.Contain("| 2009-03-02 | 12.00 | 11.5");
        // An ended line has no latest close; one that trades is read by its ticker.
        latest.Should().Contain($"| {id} | — | Not found |");
        latest.Should().Contain("US listing 'BACK' (Listed again) was delisted on 2009-03-02");
        latest.Should().Contain("| LIVE | 2026-03-02 | 55.50 |");
        dividends.Should().StartWith(Opening(ended)).And.Contain("2008-11-03 | $0.11");
        dividends.Should().NotContain("0.77").And.NotContain("0.99");
        later.Should().Contain("No stored cash-dividend records match the ex-date range for BACK.");
    }

    // The bars of a company that only changed ticker are kept on the line it trades today. The former line's ID reads
    // that line alone, so it never carries a close of the current one.
    [Fact]
    public async Task Prices_ByTheIdOfAFormerTicker_NeverReadTheLineItsCompanyTradesNow()
    {
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed Corp", Cik: "5101");
        var former = AddLine(renamed, "OLDT", new DateOnly(2020, 6, 1));
        DbContext.Add(renamed);
        DbContext.Add(Bar(renamed.Presentation.Listing, new DateOnly(2020, 5, 29), 12m));
        DbContext.Add(Bar(renamed.Presentation.Listing, new DateOnly(2026, 3, 2), 99.5m));
        await DbContext.SaveChangesAsync();

        var bars = await Prices().GetStockPrices(former.Id.ToString(), "2020-01-01", "2026-12-01");

        bars.Should()
            .StartWith($"Renamed Corp (OLDT), delisted on 2020-06-01, listing ID {former.Id}");
        bars.Should().Contain("No daily price history is stored for OLDT").And.NotContain("99.5");
    }

    [Fact]
    public async Task CompanyTools_ById_ReadTheDepartedCompanyBehindAReusedTicker()
    {
        var departed = await SeedLorillardAndTheFund();
        var line = departed.Presentation.Listing;
        var id = line.Id.ToString();
        var opening = $"Lorillard, Inc. (LO), delisted on 2015-06-15, listing ID {id}";
        var statements = new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );
        var facts = new FinancialFactsTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );
        var insiders = new InsiderTradingTools(
            new InsiderTransactionRepository(DbContext),
            new InsiderOwnerRepository(DbContext),
            new Form144FilingRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<InsiderTradingTools>()
        );
        var holdings = new InstitutionalHoldingRepository(DbContext);
        var institutions = new InstitutionalHoldingsTools(
            holdings,
            new InstitutionalHolderRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            new StockCombinedQuarterService(holdings, new StockSplitRepository(DbContext)),
            ErrorManager,
            NullLogger<InstitutionalHoldingsTools>()
        );
        var ownership = new StockOwnershipTools(
            Issuers(),
            null,
            new StockBeneficialOwnershipReader(holdings, new StockSplitRepository(DbContext)),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );

        var statement = await statements.GetFinancialStatement(id, statement: "income");
        var fact = await facts.GetFinancialFact(id, "revenue");
        var compared = await facts.CompareFinancialFact([id, "LO"], "revenue", 2014);
        var trades = await insiders.GetInsiderTransactions(id);
        var holders = await institutions.GetTopHolders(id);
        var blocks = await ownership.GetBeneficialOwnership(id);

        foreach (var answer in new[] { statement, fact, trades, holders, blocks })
            answer.Should().StartWith(opening);
        statement.Should().Contain("for LO (Lorillard, Inc.)").And.Contain("6,990,000,000");
        fact.Should().Contain("for LO (Lorillard, Inc.)").And.Contain("6,990,000,000");
        compared.Should().Contain($"{id} (LO)").And.Contain("6,990,000,000");
        trades.Should().Contain("for Lorillard, Inc. (LO):").And.Contain("Departed Officer");
        holders.Should().Contain("Top institutional holders of Lorillard, Inc. (LO)");
        holders.Should().Contain("Tobacco Fund").And.NotContain("Loan Fund");
        blocks.Should().Contain("No Schedule 13D or 13G filings found for Lorillard, Inc. (LO).");

        (await statements.GetFinancialStatement("LO", statement: "income"))
            .Should()
            .NotContain("6,990,000,000")
            .And.NotContain("Lorillard");
        (await insiders.GetInsiderTransactions("LO"))
            .Should()
            .Be("No insider transactions found for LO.");
        (await institutions.GetTopHolders("LO"))
            .Should()
            .Contain("Loan Fund")
            .And.NotContain("Tobacco Fund");
    }

    [Fact]
    public async Task UnknownOrForeignId_IsRefusedByEveryKindOfRead()
    {
        var paris = EquityIssuerSeed.Create(
            Ticker: "AIR",
            Name: "Paris Corp",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        paris.Presentation.Listing.IdentitySourceUrl = "https://example.test/exchange/air";
        DbContext.Add(paris);
        await DbContext.SaveChangesAsync();
        var insiders = new InsiderTradingTools(
            new InsiderTransactionRepository(DbContext),
            new InsiderOwnerRepository(DbContext),
            new Form144FilingRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<InsiderTradingTools>()
        );

        foreach (var id in new[] { paris.Presentation.Listing.Id, Guid.NewGuid() })
        {
            var refusal = $"No US listing has the listing ID '{id}'.";
            (await Prices().GetStockPrices($"{id}")).Should().Be(refusal);
            (await Dividends().GetDividendHistory($"{id}")).Should().Be(refusal);
            (await insiders.GetInsiderTransactions($"{id}")).Should().Be(refusal);
        }
        (await insiders.GetInsiderTransactions("2941c5b6-02bc-4810-a9ee-bba26eb5b3dz"))
            .Should()
            .Be("Stock '2941c5b6-02bc-4810-a9ee-bba26eb5b3dz' not found.");
    }

    private EquityIssuerRepository Issuers() => new(DbContext);

    private StockPriceTools Prices() =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>()
        );

    private DividendTools Dividends() =>
        new(
            new CashDividendRepository(DbContext),
            Issuers(),
            ErrorManager,
            NullLogger<DividendTools>()
        );

    private static string Opening(EquityListing ended) =>
        $"Listed again (BACK), delisted on 2009-03-02, listing ID {ended.Id}";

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

    // LO was Lorillard's until 2015-06-15 and is a fund's now.
    private async Task<EquityIssuer> SeedLorillardAndTheFund()
    {
        var departed = EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Cik: "0001424847",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust", Cik: "0001722388");
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        var owner = new InsiderOwner
        {
            OwnerCik = "0001234567",
            Name = "Departed Officer",
            City = "Greensboro",
            StateOrCountry = "NC",
            IsOfficer = true,
            OfficerTitle = "CFO",
        };
        var then = new InstitutionalHolder { Cik = "401", Name = "Tobacco Fund" };
        var now = new InstitutionalHolder { Cik = "402", Name = "Loan Fund" };
        DbContext.AddRange(departed, fund, revenue, owner, then, now);
        DbContext.AddRange(
            new FinancialFact
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = departed.Id,
                FinancialConceptId = revenue.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2014, 1, 1),
                PeriodEnd = new DateOnly(2014, 12, 31),
                Value = 6_990_000_000m,
                FiscalYear = 2014,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2015, 2, 13),
                AccessionNumber = "0001424847-15-000001",
            },
            new InsiderTransaction
            {
                EquityIssuerId = departed.Id,
                InsiderOwnerId = owner.Id,
                InsiderOwner = owner,
                TransactionDate = new DateOnly(2015, 3, 2),
                FilingDate = new DateOnly(2015, 3, 3),
                TransactionCode = TransactionCode.Sale,
                Shares = 1_000,
                PricePerShare = 68m,
                AcquiredDisposed = AcquiredDisposed.Disposed,
                SharesOwnedAfter = 5_000,
                OwnershipNature = OwnershipNature.Direct,
                SecurityTitle = "Common Stock",
                AccessionNumber = "0001424847-15-000002",
            },
            Holding(departed, then, new DateOnly(2015, 3, 31)),
            Holding(fund, now, new DateOnly(2025, 9, 30))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return departed;
    }

    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly reportDate
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            Shares = 9_000,
            Value = 900_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"acc-{holder.Cik}",
        };

    private static EquityDailyStockPrice Bar(EquityListing line, DateOnly day, decimal close) =>
        new()
        {
            EquityListingId = line.Id,
            Date = day,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = 1_000,
        };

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

    private static CongressMember Member() =>
        new() { Name = "Jane Member", Position = CongressPosition.Senator };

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
