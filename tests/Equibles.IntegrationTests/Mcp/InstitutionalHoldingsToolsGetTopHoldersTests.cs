using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Contracts;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Captures;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins <c>GetTopHolders</c> — the third of four InstitutionalHoldingsTools.
/// The tool ranks institutions by Shares descending and renders the
/// "% of Total" column relative to the overall sum across all holders for
/// the target stock and report date. The most realistic failure modes are
/// (a) ranking by Value instead of Shares (would silently reorder rows on
/// every quarter where a large-share/low-value holder exists) and (b)
/// computing the percentage against a single row's shares instead of the
/// total (would emit 100% for every row). Both are caught here.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsGetTopHoldersTests : ParadeDbMcpTestBase
{
    public InstitutionalHoldingsToolsGetTopHoldersTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetTopHolders_DisplayNamesKeepCompanyAndHolderIdentitySeparateOnThePage()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACME",
            Name: "ACME INC",
            Cik: "0000123456"
        );
        var sameIdentity = new InstitutionalHolder
        {
            Id = stock.Id,
            Cik = stock.Cik,
            Name = stock.Name,
        };
        var stale = new InstitutionalHolder { Cik = "654321", Name = "CHANGED ADVISER LLC" };
        var priorPage = new InstitutionalHolder { Cik = "999999", Name = "LARGER HOLDER" };
        var quarter = new DateOnly(2024, 12, 31);
        DbContext.AddRange(stock, sameIdentity, stale, priorPage);
        DbContext.AddRange(
            MakeHolding(stock, priorPage, quarter, shares: 700),
            MakeHolding(stock, sameIdentity, quarter, shares: 200),
            MakeHolding(stock, stale, quarter, shares: 100)
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var company = new DisplayNameRequest.Company(stock.Id, stock.Name);
        var holder = new DisplayNameRequest.InstitutionalHolder(
            sameIdentity.Cik,
            sameIdentity.Name
        );
        var changed = new DisplayNameRequest.InstitutionalHolder(stale.Cik, stale.Name);
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [company] = "Acme Incorporated",
                    [holder] = "Acme Institutional",
                    [changed with { FiledName = "FORMER ADVISER LLC" }] = "Former Adviser",
                }
            );
        var links = Substitute.For<IInstitutionLinkBuilder>();
        links
            .BuildInstitutionUrl(sameIdentity.Cik, sameIdentity.Name)
            .Returns("/institutions/acme-inc");
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(DbContext),
            new InstitutionalHolderRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext)
            ),
            ErrorManager,
            NullLogger<InstitutionalHoldingsTools>(),
            institutionLinkBuilder: links,
            displayNameSource: source
        );

        using var scope = McpResultCapture.Begin();
        var result = await sut.GetTopHolders("ACME", maxResults: 2, offset: 1);

        var capture = scope.Get<TopHoldersCapture>();
        capture.CompanyName.Should().Be("Acme Incorporated");
        capture.Stock.Name.Should().Be("ACME INC");
        capture.Rows.Select(row => row.Name).Should().Equal("Acme Institutional", stale.Name);
        capture.Rows.Select(row => row.FiledName).Should().Equal(sameIdentity.Name, stale.Name);
        capture.Rows[0].PercentOfTotal.Should().Be(20);
        result
            .Should()
            .Contain("of Acme Incorporated (ACME)")
            .And.Contain("| 2 | Acme Institutional | 0000123456 | Common | 200 | 0.0 | 20.00% |")
            .And.Contain("| 3 | CHANGED ADVISER LLC | 654321 |")
            .And.Contain("| /institutions/acme-inc |");
        await source
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 3
                    && items.Contains(company)
                    && items.Contains(holder)
                    && items.Contains(changed)
                ),
                Arg.Any<CancellationToken>()
            );
        source.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task GetTopHolders_TwoHoldersWithLargeRatio_RanksByShareCountWithCorrectPercentages()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var bigHolder = new InstitutionalHolder { Cik = "1", Name = "Vanguard Group Inc." };
        var smallHolder = new InstitutionalHolder { Cik = "2", Name = "Tiny Capital LLC" };
        DbContext.Add(stock);
        DbContext.Add(bigHolder);
        DbContext.Add(smallHolder);

        var reportDate = new DateOnly(2024, 12, 31);
        // 9,000 + 1,000 = 10,000 total → Vanguard = 90%, Tiny = 10%.
        DbContext.Add(MakeHolding(stock, bigHolder, reportDate, shares: 9_000));
        DbContext.Add(MakeHolding(stock, smallHolder, reportDate, shares: 1_000));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(verify),
            new InstitutionalHolderRepository(verify),
            new EquityIssuerRepository(verify),
            new StockSplitRepository(verify),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(verify),
                new StockSplitRepository(verify)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

        var output = await sut.GetTopHolders("AAPL");

        // Vanguard ranks first by Shares with 90% of total.
        var vanguardIdx = output.IndexOf("Vanguard Group Inc.", StringComparison.Ordinal);
        var tinyIdx = output.IndexOf("Tiny Capital LLC", StringComparison.Ordinal);
        vanguardIdx.Should().BeGreaterThan(0);
        tinyIdx.Should().BeGreaterThan(vanguardIdx, "ranking must be by Shares descending");
        output.Should().Contain("90.00%");
        output.Should().Contain("10.00%");
    }

    [Fact]
    public async Task GetTopHolders_SiblingListingSplit_RestatesBeforeRankingAndPercentage()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACME",
            Name: "Acme Inc.",
            Cik: "0000000100"
        );
        var primaryHolder = new InstitutionalHolder { Cik = "101", Name = "Primary Fund" };
        var siblingHolder = new InstitutionalHolder { Cik = "102", Name = "Sibling Fund" };
        var reportDate = new DateOnly(2024, 12, 31);
        DbContext.AddRange(stock, primaryHolder, siblingHolder);
        DbContext.Add(MakeHolding(stock, primaryHolder, reportDate, shares: 100));
        DbContext.Add(
            MakeHolding(stock, siblingHolder, reportDate, shares: 100, listedTicker: "ACME.B")
        );
        DbContext
            .Set<StockSplit>()
            .AddRange(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.EquityListingId,
                    PriceSeriesTicker = stock.Presentation.Listing.Ticker,
                    EffectiveDate = new DateOnly(2025, 1, 15),
                    Numerator = 2m,
                    Denominator = 1m,
                    Source = StockSplitSource.Manual,
                },
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    PriceSeriesTicker = "ACME.B",
                    EffectiveDate = new DateOnly(2025, 2, 15),
                    Numerator = 10m,
                    Denominator = 1m,
                    Source = StockSplitSource.Manual,
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(verify),
            new InstitutionalHolderRepository(verify),
            new EquityIssuerRepository(verify),
            new StockSplitRepository(verify),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(verify),
                new StockSplitRepository(verify)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

        var output = await sut.GetTopHolders("ACME");

        var siblingIndex = output.IndexOf("Sibling Fund", StringComparison.Ordinal);
        var primaryIndex = output.IndexOf("Primary Fund", StringComparison.Ordinal);
        siblingIndex.Should().BeGreaterThan(0);
        primaryIndex.Should().BeGreaterThan(siblingIndex);
        output.Should().Contain("1,200 shares");
        output.Should().Contain("| Common (ACME.B) | 1,000 |");
        output.Should().Contain("83.33%");
        output.Should().Contain("16.67%");
    }

    [Fact]
    public async Task GetTopHolders_CombinedViewRestatesCarriedRowsFromTheirSourceDate()
    {
        // GetTopHolders resolves the filing-window mode from the system clock. Keep this
        // synthetic newest report safely inside that window so a fixed date cannot expire.
        var current = DateOnly
            .FromDateTime(DateTime.UtcNow)
            .AddDays(-(CombinedQuarterHelper.FilingDeadlineDays - 1));
        var previous = current.AddMonths(-3);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CARR",
            Name: "Carried Position Corp.",
            Cik: "0000000101"
        );
        var currentFiler = new InstitutionalHolder { Cik = "103", Name = "Current Fund" };
        var carriedFiler = new InstitutionalHolder { Cik = "104", Name = "Carried Fund" };
        DbContext.AddRange(stock, currentFiler, carriedFiler);
        DbContext.Add(MakeHolding(stock, currentFiler, current, shares: 100));
        var call = MakeHolding(stock, currentFiler, current, shares: 800);
        call.OptionType = OptionType.Call;
        DbContext.Add(call);
        DbContext.Add(
            MakeHolding(stock, carriedFiler, previous, shares: 10, listedTicker: "CARR.B")
        );
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                PriceSeriesTicker = "CARR.B",
                EffectiveDate = current.AddDays(-30),
                Numerator = 10m,
                Denominator = 1m,
                Source = StockSplitSource.Manual,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(verify),
            new InstitutionalHolderRepository(verify),
            new EquityIssuerRepository(verify),
            new StockSplitRepository(verify),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(verify),
                new StockSplitRepository(verify)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

        var output = await sut.GetTopHolders(stock.Presentation.Listing.Ticker);

        output.Should().Contain("Combined view");
        output.Should().Contain("1,000 shares").And.Contain("(200 shares held outright;");
        output
            .Should()
            .MatchRegex(
                @"\| Carried Fund \\\* \| 104 \| Common \(CARR\.B\) \| 100 \| [\d.]+ \| 50\.00% \|"
            );
        // Only the filer that has not filed yet is marked, and the footnote names its quarter.
        output.Should().Contain("| Current Fund | 103 | Common | 100 |");
        output
            .Should()
            .Contain(
                $"\\* Carried, not yet filed for the newest quarter: the row is the filer's {previous:yyyy-MM-dd} position"
            );
    }

    [Fact]
    public async Task GetTopHolders_CombinedView_MarksACarriedRowOfAFilerThatWithheldTheQuarter()
    {
        var current = DateOnly
            .FromDateTime(DateTime.UtcNow)
            .AddDays(-(CombinedQuarterHelper.FilingDeadlineDays - 1));
        var previous = current.AddMonths(-3);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "WHLD",
            Name: "Withheld Book Corp.",
            Cik: "0000000201"
        );
        var currentFiler = new InstitutionalHolder { Cik = "203", Name = "Current Fund" };
        var withholding = new InstitutionalHolder { Cik = "204", Name = "Withholding Fund" };
        // It held only an option on the stock, so no common-share list names it.
        var put = MakeHolding(stock, withholding, previous, shares: 50);
        put.OptionType = OptionType.Put;
        DbContext.AddRange(stock, currentFiler, withholding);
        DbContext.AddRange(
            MakeHolding(stock, currentFiler, current, shares: 100),
            put,
            new Form13FConfidentialFiling
            {
                AccessionNumber = "withheld",
                FilerCik = withholding.Cik,
                ReportDate = current,
                FilingDate = current.AddDays(40),
                DisclosedPositionCount = 0,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(verify),
            new InstitutionalHolderRepository(verify),
            new EquityIssuerRepository(verify),
            new StockSplitRepository(verify),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(verify),
                new StockSplitRepository(verify)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

        var output = await sut.GetTopHolders(stock.Presentation.Listing.Ticker);

        output.Should().Contain("| Withholding Fund \u2020 | 204 | Put | 50 |");
        output.Should().Contain("\u2020 Withheld under confidential treatment");
        output.Should().NotContain("Carried, not yet filed", "it filed, and withheld the book");
    }

    [Fact]
    public async Task GetTopHolders_DelistedCompany_AnswersItsLastQuarterBeforeTheDelisting()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GONE",
            Active: false,
            DelistedOn: new DateOnly(2025, 8, 29),
            Name: "Taken Private Co",
            Cik: "0000000300"
        );
        var anchorHolder = new InstitutionalHolder { Cik = "301", Name = "Anchor Fund" };
        var smallHolder = new InstitutionalHolder { Cik = "302", Name = "Small Fund" };
        var straggler = new InstitutionalHolder { Cik = "303", Name = "Straggler Fund" };
        DbContext.AddRange(stock, anchorHolder, smallHolder, straggler);
        DbContext.Add(MakeHolding(stock, anchorHolder, new DateOnly(2025, 6, 30), shares: 9_000));
        DbContext.Add(MakeHolding(stock, smallHolder, new DateOnly(2025, 6, 30), shares: 1_000));
        // A filer still reporting the company a quarter after it stopped trading.
        DbContext.Add(MakeHolding(stock, straggler, new DateOnly(2025, 9, 30), shares: 50));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = CreateTools(verify);

        var latest = await sut.GetTopHolders("GONE");
        var later = await sut.GetTopHolders("GONE", reportDate: "2025-09-30");

        latest.Should().Contain("Anchor Fund").And.Contain("Small Fund");
        latest.Should().NotContain("Straggler Fund");
        latest.Should().Contain("GONE was delisted on 2025-08-29; showing 2025-06-30");
        later.Should().Contain("Straggler Fund");
    }

    [Fact]
    public async Task GetTopHolders_RetiredWarrantOfACompanyThatTrades_NeverAnswersWithTheCompanysHolders()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MAIN",
            Name: "Main Co",
            Cik: "0000000400"
        );
        UsEquityDirectory.GetOrAddListing(stock, "MAIN-WT").Active = false;
        var holder = new InstitutionalHolder { Cik = "401", Name = "Loyal Fund" };
        DbContext.AddRange(stock, holder);
        DbContext.Add(MakeHolding(stock, holder, new DateOnly(2024, 12, 31), shares: 700));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();

        var output = await CreateTools(verify).GetTopHolders("MAIN-WT");

        output.Should().StartWith("Stock 'MAIN-WT' not found.");
        output.Should().NotContain("Loyal Fund");
    }

    private InstitutionalHoldingsTools CreateTools(EquiblesFinancialDbContext db) =>
        new(
            new InstitutionalHoldingRepository(db),
            new InstitutionalHolderRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(db),
                new StockSplitRepository(db)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

    private static InstitutionalHolding MakeHolding(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly reportDate,
        long shares,
        string listedTicker = null
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            Shares = shares,
            Value = shares * 100,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            ListedTicker = listedTicker,
            AccessionNumber = $"acc-{holder.Cik}",
        };
}
