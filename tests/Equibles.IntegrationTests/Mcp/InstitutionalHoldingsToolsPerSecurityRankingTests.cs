using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The market-wide 13F tools over recorded books: each fund on its own holders, a company's share
/// classes together, a filer once per row. The expected figures were computed from the same rows
/// outside this code.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsPerSecurityRankingTests : ParadeDbMcpTestBase
{
    private static readonly string[] Boards =
    [
        "top-buys",
        "top-sells",
        "new-positions",
        "sold-out-positions",
    ];

    private static readonly string[] Sorts = ["filers", "filersDelta", "filersDeltaAsc", "value"];

    // Inside the 45-day filing window, so the combined lane is the one served.
    private static readonly DateOnly OpenCurrent = DateOnly
        .FromDateTime(DateTime.UtcNow)
        .AddDays(-20);

    public InstitutionalHoldingsToolsPerSecurityRankingTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetMostHeldStocks_DisplayNameBatchCoversTheCompaniesOnThePage()
    {
        var recorded = new RecordedMostHeldQuarter();
        await SeedRanked(recorded);
        await using var read = Fixture.CreateDbContext();
        var nvidia = new DisplayNameRequest.Company(
            recorded.Listing("NVDA").Security.EquityIssuerId,
            "NVIDIA Corp"
        );
        var alphabet = new DisplayNameRequest.Company(
            recorded.Listing("GOOGL").Security.EquityIssuerId,
            "Alphabet Inc."
        );
        var spy = recorded.Listing("SPY");
        var companyNames = Substitute.For<IDisplayNameSource>();
        companyNames
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [nvidia] = "Nvidia Corporation",
                    [
                        new DisplayNameRequest.Company(
                            spy.Security.EquityIssuerId,
                            "SPDR S&P 500 ETF Trust"
                        )
                    ] = "Trust Name",
                }
            );
        var productNames = Substitute.For<IListedProductNameSource>();
        productNames
            .ResolveExchangeTraded(
                Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new Dictionary<Guid, string> { [spy.Id] = "S&P 500 Exchange-Traded Fund" });

        var sut = NewSut(read, companyNames, productNames);
        var rows = Rows(await sut.GetMostHeldStocks(maxResults: 3));

        rows.Select(row => (row[1], row[2], row[3]))
            .Should()
            .Equal(
                ("NVDA", "Nvidia Corporation", "12"),
                ("GOOGL", "Alphabet Inc.", "10"),
                ("SPY", "S&P 500 Exchange-Traded Fund", "9")
            );
        await companyNames
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 2 && items.Contains(nvidia) && items.Contains(alphabet)
                ),
                Arg.Any<CancellationToken>()
            );
        companyNames.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task GetMostHeldStocks_RecordedBooks_RanksEachFundOnItsOwnHolders()
    {
        await SeedRanked(new RecordedMostHeldQuarter());
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);

        var byFilers = Rows(await sut.GetMostHeldStocks());

        byFilers
            .Select(row => $"{row[1]} {row[3]} {row[4]}")
            .Should()
            .Equal(
                "NVDA 12 +4",
                "GOOGL 10 +1",
                "SPY 9 +3",
                "IVV 9 +4",
                "QQQ 8 +2",
                "VOO 8 +3",
                "VTI 7 +2",
                "IWM 6 +2",
                "CRWD 6 +3",
                "VB 5 +4",
                "IJH 4 +2",
                "BMO 4 +3",
                "AGG 3 +2",
                "BKLC 3 +2",
                "VUG 3 +1",
                "BKIE 2 0",
                "EFA 2 +1",
                "FNGU 2 +2",
                "BKAG 1 0",
                "ITOT 1 +1",
                "GDXU 1 0",
                "DGRO 1 +1"
            );
        byFilers.Single(row => row[1] == "IVV")[5].Should().Be("318.3");

        var byValue = Rows(await sut.GetMostHeldStocks(sort: "value", maxResults: 8));
        byValue
            .Select(row => row[1])
            .Should()
            .Equal("NVDA", "GOOGL", "SPY", "IWM", "QQQ", "IVV", "CRWD", "AGG");

        var byDelta = Rows(await sut.GetMostHeldStocks(sort: "filersDelta", maxResults: 6));
        byDelta.Select(row => row[1]).Should().Equal("NVDA", "IVV", "VB", "SPY", "VOO", "CRWD");
    }

    // A fund takes its series' name, a trust of one fund its own, and a fund neither settles none:
    // never the trust's name or a sibling's.
    [Fact]
    public async Task GetMostHeldStocks_RecordedBooks_NamesTheFundAndNeverItsTrust()
    {
        await SeedRanked(new RecordedMostHeldQuarter());
        await using var read = Fixture.CreateDbContext();

        var output = await NewSut(read).GetMostHeldStocks();

        var names = Rows(output).ToDictionary(row => row[1], row => row[2]);
        names["IVV"].Should().Be("iShares Core S&P 500 ETF");
        names["VOO"].Should().Be("VANGUARD 500 INDEX FUND");
        names["VB"].Should().Be("VANGUARD MORNINGSTAR SMALL-CAP INDEX FUND");
        names["SPY"].Should().Be("SPDR S&P 500 ETF Trust");
        names["BMO"].Should().Be("Bank of Montreal");
        names["GOOGL"].Should().Be("Alphabet Inc.");
        names["ITOT"].Should().Be("-");
        names["FNGU"].Should().Be("-");
        names["BKAG"].Should().Be("-", "the fund presenting its trust is not the trust");
        output.Should().NotContain("iShares Trust").And.NotContain("Vanguard Index Funds");
    }

    // CrowdStrike split 4 for 1 and two BNY Mellon funds 3 for 1 between the quarter ends: on the
    // filed counts the bank's large-cap fund reads as bought, and it was sold.
    [Fact]
    public async Task GetMarketWide13FActivity_RecordedBooks_ComparesOneSecurityOnOneSplitBasis()
    {
        await SeedRanked(new RecordedMostHeldQuarter());
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);

        var buys = Rows(await sut.GetMarketWide13FActivity("top-buys"));
        var sells = Rows(await sut.GetMarketWide13FActivity("top-sells"));

        buys.Select(row => $"{row[1]} {row[3]}")
            .Should()
            .Equal(
                "SPY +1,565,397",
                "IWM +1,707,541",
                "QQQ +481,956",
                "IVV +136,582",
                "CRWD +116,080",
                "BMO +32,489",
                "ITOT +5,533",
                "FNGU +23,585",
                "AGG +3,289",
                "VB +761",
                "IJH +3,373",
                "GOOGL +136,851"
            );
        sells
            .Select(row => $"{row[1]} {row[3]}")
            .Should()
            .Equal(
                "BKIE -729,829",
                "VTI -35,508",
                "VOO -13,259",
                "BKAG -119,150",
                "VUG -18,811",
                "BKLC -29,562",
                "GDXU -8,206",
                "BULZ -10,120",
                "NVDA -3,500,560"
            );
    }

    // Funds of one trust tie often, so equal counts order by issuer and then by listing.
    [Fact]
    public async Task GetMarketWide13FActivity_RecordedBooks_CountsEntriesAndExitsPerSecurity()
    {
        var recorded = new RecordedMostHeldQuarter();
        await SeedRanked(recorded);
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);

        var entered = Rows(await sut.GetMarketWide13FActivity("new-positions"));
        var left = Rows(await sut.GetMarketWide13FActivity("sold-out-positions"));

        entered
            .Select(row => $"{row[1]} {row[3]}")
            .Should()
            .Equal(
                Tied(recorded, 3, "QQQ")
                    .Concat(Tied(recorded, 2, "NVDA", "SPY", "IVV", "IWM", "CRWD"))
                    .Concat(
                        Tied(recorded, 1, "GOOGL", "VOO", "VB", "IJH", "BMO", "AGG", "FNGU", "ITOT")
                    )
            );
        left.Select(row => $"{row[1]} {row[3]}")
            .Should()
            .Equal(
                Tied(recorded, 3, "QQQ")
                    .Concat(Tied(recorded, 2, "GOOGL", "SPY", "IWM"))
                    .Concat(Tied(recorded, 1, "VUG", "IJH", "GDXU", "BULZ"))
            );
    }

    // Until the worker ranks a closed quarter the tools compute it, one security at a time and to
    // the same figures: an answer never changes its unit with the state of the snapshots.
    [Fact]
    public async Task MarketTools_BeforeAndAfterTheQuarterIsRanked_AnswerAlike()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        var computed = await AllAnswers();

        await recorded.Rank(Fixture.CreateDbContext);

        var stored = await AllAnswers();
        stored.Should().Equal(computed);
        Rows(stored[0]).Single(row => row[1] == "IVV")[3].Should().Be("9");
        Rows(stored[0]).Select(row => row[1]).Should().NotContain("AAXJ");
    }

    // The first 13Fs of a new quarter are in, and the worker ranks it about an hour later. Computing
    // the open window takes longer than a call lives, so the newest ranked quarter answers under its
    // own date, and a request for the new one is told that it is not computed yet.
    [Fact]
    public async Task MarketTools_NewQuarterNotRankedYet_AnswerFromTheNewestRankedQuarter()
    {
        var recorded = new RecordedMostHeldQuarter(OpenCurrent.AddDays(-92), OpenCurrent);
        await Seed(recorded);
        await RecordedMostHeldQuarter.Rank(Fixture.CreateDbContext, recorded.Previous);
        await Execute(db =>
            db.Set<StockQuarterlyRankingActivity>()
                .Where(row => row.IsCombined)
                .ExecuteDeleteAsync()
        );
        var (current, previous) = ($"{OpenCurrent:yyyy-MM-dd}", $"{recorded.Previous:yyyy-MM-dd}");
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);

        var newest = await sut.GetMostHeldStocks(maxResults: 100);
        var later = await sut.GetMostHeldStocks(reportDate: $"{OpenCurrent.AddDays(9):yyyy-MM-dd}");
        var named = await sut.GetMostHeldStocks(reportDate: current);
        var namedBoard = await sut.GetMarketWide13FActivity("top-buys", reportDate: current);

        newest.Should().Contain($"Most-held 13F stocks and ETFs as of {previous}");
        newest.Should().Contain($"The ranking for {current} is not computed yet");
        Rows(newest).Single(row => row[1] == "IVV")[3].Should().Be("5");
        later.Should().Contain($"as of {previous}");
        foreach (var answer in new[] { named, namedBoard })
        {
            answer.Should().StartWith($"The ranking for {current} is not computed yet");
            answer.Should().Contain($"The newest quarter available is {previous}");
            Rows(answer).Should().BeEmpty();
        }

        await recorded.Rank(Fixture.CreateDbContext);
        await using var ranked = Fixture.CreateDbContext();
        var after = await NewSut(ranked).GetMostHeldStocks(maxResults: 100);
        after.Should().Contain($"as of {current}").And.NotContain("not computed yet");
        // Two filers of June have not filed for the open quarter, and the fund is carried for both.
        Rows(after).Single(row => row[1] == "IVV")[3].Should().Be("11");
    }

    // The issuer rows of the quarter stay in place and must not be read instead.
    [Fact]
    public async Task GetMostHeldStocks_FundEndsAfterTheRankingIsCached_LeavesPastQuartersToo()
    {
        var recorded = new RecordedMostHeldQuarter();
        await SeedRanked(recorded);
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);
        var before = Rows(await sut.GetMostHeldStocks(maxResults: 100));

        await using (var update = Fixture.CreateDbContext())
        {
            await update
                .Set<Equibles.CommonStocks.Data.Models.EquityListing>()
                .Where(listing => listing.Id == recorded.Listing("AGG").Id)
                .ExecuteUpdateAsync(set => set.SetProperty(listing => listing.Active, false));
            // A renamed fund answers with the symbol it trades under today.
            await update
                .Set<Equibles.CommonStocks.Data.Models.EquityListing>()
                .Where(listing => listing.Id == recorded.Listing("EFA").Id)
                .ExecuteUpdateAsync(set => set.SetProperty(listing => listing.Ticker, "EFAX"));
        }
        var after = Rows(await sut.GetMostHeldStocks(maxResults: 100));

        before.Select(row => row[1]).Should().Contain(["AGG", "EFA"]).And.NotContain("IBDR");
        after.Select(row => row[1]).Should().Contain("EFAX").And.NotContain(["AGG", "EFA"]);
        after.Should().HaveCount(before.Count - 1);
        (
            await read.Set<StockQuarterlyRankingActivity>()
                .CountAsync(row =>
                    row.ProductTicker == "IBDR"
                    && row.ReportDate == RecordedMostHeldQuarter.September
                )
        )
            .Should()
            .Be(1, "the fund ended before today keeps its stored row");
    }

    private async Task<List<string>> AllAnswers()
    {
        await using var read = Fixture.CreateDbContext();
        var sut = NewSut(read);
        var answers = new List<string>();
        foreach (var sort in Sorts)
            answers.Add(await sut.GetMostHeldStocks(sort: sort, maxResults: 100));
        foreach (var board in Boards)
            answers.Add(await sut.GetMarketWide13FActivity(board, maxResults: 100));
        return answers;
    }

    private async Task Execute(Func<EquiblesFinancialDbContext, Task<int>> write)
    {
        await using var db = Fixture.CreateDbContext();
        await write(db);
    }

    private static IEnumerable<string> Tied(
        RecordedMostHeldQuarter recorded,
        int count,
        params string[] tickers
    ) =>
        tickers
            .Select(ticker => (Ticker: ticker, Listing: recorded.Listing(ticker)))
            .OrderBy(tied => tied.Listing.Security.EquityIssuerId)
            .ThenBy(tied => tied.Listing.IsReferenceListed ? tied.Listing.Id : (Guid?)null)
            .Select(tied => $"{tied.Ticker} {count}");

    private async Task SeedRanked(RecordedMostHeldQuarter recorded)
    {
        await Seed(recorded);
        await recorded.Rank(Fixture.CreateDbContext);
    }

    private async Task Seed(RecordedMostHeldQuarter recorded)
    {
        DbContext.AddRange(recorded.Entities);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private static List<string[]> Rows(string answer) =>
        answer
            .Split('\n')
            .Where(line => line.Length > 2 && line.StartsWith("| ") && char.IsDigit(line[2]))
            .Select(line => line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray())
            .ToList();

    private InstitutionalHoldingsTools NewSut(
        EquiblesFinancialDbContext context,
        IDisplayNameSource displayNameSource = null,
        IListedProductNameSource productNameSource = null
    ) =>
        new(
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context),
            new EquityIssuerRepository(context),
            new StockSplitRepository(context),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(context),
                new StockSplitRepository(context)
            ),
            ErrorManager,
            NullLogger<InstitutionalHoldingsTools>(),
            fundSeriesRepository: new FundSeriesRepository(context),
            productNameSource: productNameSource,
            displayNameSource: displayNameSource
        );
}
