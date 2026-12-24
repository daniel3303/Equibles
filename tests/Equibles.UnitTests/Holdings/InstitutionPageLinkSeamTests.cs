using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Contracts;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Equibles.UnitTests.Holdings;

public class InstitutionPageLinkSeamTests
{
    private static readonly DateOnly Q1 = new(2026, 3, 31);
    private static readonly DateOnly Q2 = new(2026, 6, 30);

    private sealed class StubInstitutionLinkBuilder : IInstitutionLinkBuilder
    {
        public List<(string Cik, string Name)> Calls { get; } = [];

        public string BuildInstitutionUrl(string cik, string name)
        {
            Calls.Add((cik, name));
            if (string.IsNullOrWhiteSpace(cik))
                return null;
            var slug = string.IsNullOrWhiteSpace(name)
                ? null
                : name.Trim().ToLowerInvariant().Replace(' ', '-').Replace(".", "");
            return slug == null ? $"/institutions/{cik}" : $"/institutions/{cik}/{slug}";
        }
    }

    [Fact]
    public void SearchInstitutionsAndCandidates_WithLinkBuilder_EmitPageAndOmitWithoutOne()
    {
        var berkshire = new InstitutionalHolder
        {
            Cik = "0001067983",
            Name = "BERKSHIRE HATHAWAY INC",
        };
        var matches = new[]
        {
            new InstitutionalHolderSearchMatch
            {
                Holder = berkshire,
                LatestReportDate = Q2,
                ReportedAum = 300_000_000_000L,
                PositionCount = 40,
            },
        };
        var entityTypes = new Dictionary<Guid, HolderEntityType>();

        var withoutLinks = InstitutionalHoldingsTools.RenderSearchInstitutions(
            "BERKSHIRE",
            "",
            matches,
            entityTypes,
            totalMatches: 1
        );
        withoutLinks.Should().NotContain("| Page |");

        var links = new StubInstitutionLinkBuilder();
        var withLinks = InstitutionalHoldingsTools.RenderSearchInstitutions(
            "BERKSHIRE",
            "",
            matches,
            entityTypes,
            totalMatches: 1,
            links
        );
        withLinks.Should().Contain("| Page |");
        withLinks.Should().Contain("/institutions/0001067983/berkshire-hathaway-inc");
        links.Calls.Should().Contain(("0001067983", "BERKSHIRE HATHAWAY INC"));

        InstitutionalHoldingsTools
            .FormatResolutionCandidates(matches)
            .Should()
            .NotContain(", page ");
        InstitutionalHoldingsTools
            .FormatResolutionCandidates(matches, links)
            .Should()
            .Contain(", page /institutions/0001067983/berkshire-hathaway-inc");

        CloneBacktestTools.FormatCandidatesWithLinks(matches, null).Should().NotContain(", page ");
        CloneBacktestTools
            .FormatCandidatesWithLinks(matches, links)
            .Should()
            .Contain(", page /institutions/0001067983/berkshire-hathaway-inc");
    }

    [Fact]
    public async Task GetTopHoldersAndBuyersSellers_PassStoredHolderNameWithoutRemarks()
    {
        await using var db = NewDb();
        var stock = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc.", Cik: "320193");
        var alpha = new InstitutionalHolder { Cik = "0001000001", Name = "ALPHA CAPITAL" };
        var oldBeta = new InstitutionalHolder { Cik = "0001000099", Name = "OLD BETA PARTNERS" };
        var beta = new InstitutionalHolder { Cik = "0001000002", Name = "BETA PARTNERS" };
        db.AddRange(stock, alpha, oldBeta, beta);
        db.AddRange(
            Holding(alpha, stock, Q1, 100, 10_000),
            Holding(alpha, stock, Q2, 200, 20_000),
            // Old Beta continues as Beta, so Beta renders as "BETA PARTNERS (continues OLD BETA PARTNERS)"
            // in the buyers table while the link builder must still receive raw "BETA PARTNERS".
            Holding(oldBeta, stock, Q1, 100, 10_000),
            Holding(beta, stock, Q2, 300, 30_000),
            Filing(alpha, Q1, new(2026, 5, 1), "acc-a1"),
            Filing(alpha, Q2, new(2026, 8, 1), "acc-a2"),
            Filing(oldBeta, Q1, new(2026, 5, 1), "acc-b1"),
            Filing(beta, Q2, new(2026, 8, 1), "acc-b2"),
            new HolderSuccession
            {
                PredecessorHolderId = oldBeta.Id,
                SuccessorHolderId = beta.Id,
                PredecessorLastReportDate = Q1,
                SuccessorFirstReportDate = Q2,
                Basis = HolderSuccessionBasis.NoticeReportedBy,
                PredecessorGroupValue = 10_000,
                SuccessorGroupValue = 11_000,
                DerivationVersion = 1,
            }
        );
        await db.SaveChangesAsync();

        var links = new StubInstitutionLinkBuilder();
        var tools = HoldingsTools(db, links);

        var topHolders = await tools.GetTopHolders("AAPL", reportDate: "2026-06-30");
        topHolders.Should().Contain("| Page |");
        topHolders.Should().Contain("/institutions/0001000001/alpha-capital");
        topHolders.Should().Contain("/institutions/0001000002/beta-partners");

        links.Calls.Clear();
        var movers = await tools.GetTopInstitutionalBuyersSellers("AAPL", reportDate: "2026-06-30");
        movers.Should().Contain("| Page |");
        movers.Should().Contain("BETA PARTNERS (continues OLD BETA PARTNERS)");
        movers.Should().Contain("/institutions/0001000002/beta-partners");
        links
            .Calls.Should()
            .OnlyContain(call => !call.Name.Contains('(') && !call.Name.Contains("continues"));
    }

    [Fact]
    public async Task SingleAndMultiInstitutionTools_EmitCanonicalPagesWhenBuilderIsRegistered()
    {
        await using var db = NewDb();
        var stock = EquityIssuerSeed.Create(Ticker: "MSFT", Name: "Microsoft Corp.", Cik: "789019");
        var alpha = new InstitutionalHolder { Cik = "0002000001", Name = "ALPHA FUND" };
        var beta = new InstitutionalHolder { Cik = "0002000002", Name = "BETA FUND" };
        var parent = new InstitutionalHolder { Cik = "0002000099", Name = "PARENT GROUP" };
        var predecessor = new InstitutionalHolder { Cik = "0002000000", Name = "OLD ALPHA FUND" };
        db.AddRange(stock, alpha, beta, parent, predecessor);
        db.AddRange(
            Holding(alpha, stock, Q1, 100, 10_000),
            Holding(alpha, stock, Q2, 150, 15_000),
            Holding(beta, stock, Q2, 200, 20_000),
            Filing(alpha, Q1, new(2026, 5, 1), "acc-1"),
            Filing(alpha, Q2, new(2026, 8, 1), "acc-2"),
            Filing(beta, Q2, new(2026, 8, 1), "acc-3"),
            new InstitutionalHolding
            {
                InstitutionalHolderId = alpha.Id,
                EquityIssuerId = stock.Id,
                FilingType = FilingType.Schedule13D,
                ReportDate = Q2,
                FilingDate = new(2026, 7, 1),
                Shares = 500,
                Value = 50_000,
                PercentOfClass = 6.5m,
                AccessionNumber = "acc-13d",
            },
            new HolderRollup
            {
                Cik = "2000001",
                ReportingParentCik = "2000099",
                UltimateCik = "2000099",
                Basis = HolderRollupBasis.ReportingParent,
            },
            new HolderSuccession
            {
                PredecessorHolderId = predecessor.Id,
                SuccessorHolderId = alpha.Id,
                PredecessorLastReportDate = Q1,
                SuccessorFirstReportDate = Q2,
            }
        );
        await db.SaveChangesAsync();

        var links = new StubInstitutionLinkBuilder();
        var tools = HoldingsTools(db, links);

        (await tools.GetInstitutionPortfolio("0002000001"))
            .Should()
            .Contain("Page: /institutions/0002000001/alpha-fund");

        var summary = await tools.GetInstitutionSummary("0002000001");
        summary.Should().Contain("| Page | /institutions/0002000001/alpha-fund |");
        summary.Should().Contain("Page: /institutions/0002000099/parent-group");
        summary.Should().Contain("Page: /institutions/0002000000/old-alpha-fund");

        var style = await tools.GetInstitutionStyleHistory("0002000001");
        style.Should().Contain("Page: /institutions/0002000001/alpha-fund");
        style.Should().Contain("Page: /institutions/0002000000/old-alpha-fund");

        (await tools.GetInstitutionSectorAllocation("0002000001"))
            .Should()
            .Contain("Page: /institutions/0002000001/alpha-fund");

        (await tools.GetInstitutionQuarterlyActivity("0002000001"))
            .Should()
            .Contain("Page: /institutions/0002000001/alpha-fund");

        (await tools.GetInstitutionBeneficialOwnership("0002000001"))
            .Should()
            .Contain("Page: /institutions/0002000001/alpha-fund");

        var overlap = await tools.CompareInstitutionPortfolios("0002000001", "0002000002");
        overlap.Should().Contain("Page (A): /institutions/0002000001/alpha-fund");
        overlap.Should().Contain("Page (B): /institutions/0002000002/beta-fund");

        var consensus = await tools.GetInstitutionConsensusHoldings(["0002000001", "0002000002"]);
        consensus.Should().Contain("Page: /institutions/0002000001/alpha-fund");
        consensus.Should().Contain("Page: /institutions/0002000002/beta-fund");
    }

    [Fact]
    public async Task ResolvedHolderEarlyReturns_EmitCanonicalPagesWhenBuilderIsRegistered()
    {
        await using var db = NewDb();
        var stock = EquityIssuerSeed.Create(Ticker: "MSFT", Name: "Microsoft Corp.", Cik: "789019");
        // Activist has no 13F quarters; singleQuarter only filed Q2; oldOnly only filed Q1.
        var activist = new InstitutionalHolder { Cik = "0003000001", Name = "ACTIVIST LP" };
        var singleQuarter = new InstitutionalHolder { Cik = "0003000002", Name = "NEW FUND LP" };
        var oldOnly = new InstitutionalHolder { Cik = "0003000003", Name = "OLD FUND LP" };
        db.AddRange(stock, activist, singleQuarter, oldOnly);
        db.AddRange(
            Holding(singleQuarter, stock, Q2, 100, 10_000),
            Holding(oldOnly, stock, Q1, 100, 10_000)
        );
        await db.SaveChangesAsync();

        var withoutLinks = HoldingsTools(db);
        (await withoutLinks.GetInstitutionSummary("0003000001")).Should().NotContain("Page:");

        var tools = HoldingsTools(db, new StubInstitutionLinkBuilder());
        (await tools.GetInstitutionSummary("0003000001"))
            .Should()
            .Contain("Page: /institutions/0003000001/activist-lp");
        (await tools.GetInstitutionPortfolio("0003000001"))
            .Should()
            .Contain("Page: /institutions/0003000001/activist-lp");
        (await tools.GetInstitutionQuarterlyActivity("0003000002"))
            .Should()
            .Contain("Page: /institutions/0003000002/new-fund-lp");
        var noCommon = await tools.CompareInstitutionPortfolios("0003000002", "0003000003");
        noCommon.Should().Contain("NEW FUND LP — Page: /institutions/0003000002/new-fund-lp");
        noCommon.Should().Contain("OLD FUND LP — Page: /institutions/0003000003/old-fund-lp");

        var collapsed = await tools.GetInstitutionConsensusHoldings(["0003000002", "3000002"]);
        collapsed.Should().Contain("Page: /institutions/0003000002/new-fund-lp");

        var consensusNoCommon = await tools.GetInstitutionConsensusHoldings([
            "0003000002",
            "0003000003",
        ]);
        consensusNoCommon
            .Should()
            .Contain("NEW FUND LP — Page: /institutions/0003000002/new-fund-lp");
        consensusNoCommon
            .Should()
            .Contain("OLD FUND LP — Page: /institutions/0003000003/old-fund-lp");
    }

    [Fact]
    public void LatestFilingsAndHolderSignals_EmitPageColumnOnlyWhenLinkBuilderReturnsUrls()
    {
        var links = new StubInstitutionLinkBuilder();
        var filing = new RecentFiling
        {
            AccessionNumber = "acc-1",
            FilerCik = "0001167483",
            FilerName = "TIGER GLOBAL",
            ReportDate = Q2,
            FilingDate = new(2026, 8, 14),
            ImportedAt = new(2026, 8, 14, 18, 0, 0, DateTimeKind.Utc),
            PositionCount = 10,
            TotalValue = 1_000_000,
        };
        var summary = new LatestFilingsSummary([(new(2026, 8, 14), 1)], filing.ImportedAt);

        LatestFilingsTools.Render([filing], 0, false, summary, Q2).Should().NotContain("| Page |");
        LatestFilingsTools
            .Render([filing], 0, false, summary, Q2, links)
            .Should()
            .Contain("| Page |")
            .And.Contain("/institutions/0001167483/tiger-global");

        var signals = new StockHolderSignalsView
        {
            ListedTicker = "NVDA",
            Current = new StockQuarterlyHolderSignals
            {
                ReportDate = Q2,
                Filers = 1,
                Shares = 100,
                Value = 1_000_000,
            },
            ConvictionHolders =
            [
                new StockConvictionHolder
                {
                    Cik = "0001067983",
                    Name = "BERKSHIRE HATHAWAY",
                    Weight = 0.25m,
                    Value = 1_000_000,
                    EquityAum = 4_000_000,
                },
            ],
        };
        HolderSignalsTools
            .RenderSignals("NVIDIA (NVDA)", signals, 0)
            .Should()
            .NotContain("| Page |");
        HolderSignalsTools
            .RenderSignals("NVIDIA (NVDA)", signals, 0, links)
            .Should()
            .Contain("| Page |")
            .And.Contain("/institutions/0001067983/berkshire-hathaway");

        var targets = new StockHolderTargets
        {
            ReportDate = Q2,
            TotalTargets = 1,
            Peers = [new StockOverlapPeer(1, Guid.NewGuid(), "AMD", "AMD", 10, 0.5m)],
            Targets =
            [
                new StockHolderTarget
                {
                    Cik = "0001336528",
                    Name = "PERSHING SQUARE",
                    PeerValue = 1_000_000,
                    PeerWeight = 0.1m,
                    PeersHeld = 1,
                    TopPeers = ["AMD"],
                    EquityAum = 10_000_000,
                },
            ],
        };
        HolderSignalsTools.RenderTargets("NVIDIA (NVDA)", targets).Should().NotContain("| Page |");
        HolderSignalsTools
            .RenderTargets("NVIDIA (NVDA)", targets, links)
            .Should()
            .Contain("| Page |")
            .And.Contain("/institutions/0001336528/pershing-square");
    }

    [Fact]
    public async Task StockOwnershipTools_LinksStoredInstitutionsAndLeavesInsidersUnlinked()
    {
        await using var db = NewDb();
        var stock = EquityIssuerSeed.Create(Ticker: "NVDA", Name: "NVIDIA Corp.", Cik: "1045810");
        var fund = new InstitutionalHolder { Cik = "0001067983", Name = "BERKSHIRE HATHAWAY INC" };
        db.AddRange(stock, fund);
        db.Add(
            new InstitutionalHolding
            {
                InstitutionalHolderId = fund.Id,
                EquityIssuerId = stock.Id,
                FilingType = FilingType.Schedule13D,
                ReportDate = Q2,
                FilingDate = new(2026, 7, 1),
                Shares = 1_000,
                Value = 100_000,
                PercentOfClass = 5.5m,
                AccessionNumber = "acc-bo-1",
            }
        );
        await db.SaveChangesAsync();

        var links = new StubInstitutionLinkBuilder();
        var holdingRepo = new InstitutionalHoldingRepository(db);
        var holderRepo = new InstitutionalHolderRepository(db);
        var stockRepo = new EquityIssuerRepository(db);
        var splitRepo = new StockSplitRepository(db);
        var boReader = new StockBeneficialOwnershipReader(holdingRepo, splitRepo);

        var blocks = await boReader.Read(stock, "NVDA");
        blocks.Should().ContainSingle();
        blocks[0].FilerCik.Should().Be("1067983");
        blocks[0].StoredFilerCik.Should().Be("0001067983");

        var tools = new StockOwnershipTools(
            stockRepo,
            ownershipReader: null,
            boReader,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<StockOwnershipTools>.Instance,
            links
        );

        var boOutput = await tools.GetBeneficialOwnership("NVDA");
        boOutput.Should().Contain("Page: /institutions/0001067983/berkshire-hathaway-inc");

        var instRow = new StockHolderRow
        {
            HolderKey = new StockHolderKey(StockHolderKeyKind.Cik, "1067983"),
            Source = StockHolderSource.Form13F,
            Name = "BERKSHIRE HATHAWAY INC",
            Cik = "1067983",
            StoredHolderCik = "0001067983",
            InstitutionalHolderId = fund.Id,
            Shares = 1_000,
            AsOf = Q2,
        };
        var insiderRow = new StockHolderRow
        {
            HolderKey = new StockHolderKey(StockHolderKeyKind.Cik, "1197649"),
            Source = StockHolderSource.Insider,
            Name = "HUANG JEN HSUN",
            Cik = "1197649",
            InstitutionalHolderId = null,
            Shares = 500,
            AsOf = Q2,
        };
        var groups = UltimateAggregation.Build(
            [instRow, insiderRow],
            new Dictionary<string, HolderRollup>(),
            _ => ((string, string)?)null,
            sharesOutstanding: 10_000
        );
        var instGroup = groups.Single(g => g.UltimateCik == "1067983");
        instGroup.StoredHolderCik.Should().Be("0001067983");
        instGroup.StoredHolderName.Should().Be("BERKSHIRE HATHAWAY INC");

        var insiderGroup = groups.Single(g => g.UltimateCik == "1197649");
        insiderGroup.StoredHolderCik.Should().BeNull();
        insiderGroup.StoredHolderName.Should().BeNull();
    }

    [Fact]
    public async Task CloneBacktestTools_EmitsPageWhenBuilderIsRegistered()
    {
        await using var db = NewDb();
        var holder = new InstitutionalHolder
        {
            Cik = "0001067983",
            Name = "BERKSHIRE HATHAWAY INC",
        };
        var spy = EquityIssuerSeed.Create(Ticker: "SPY", Name: "SPDR S&P 500 ETF", Cik: "884394");
        db.AddRange(holder, spy);
        await db.SaveChangesAsync();

        var links = new StubInstitutionLinkBuilder();
        var holdingRepo = new InstitutionalHoldingRepository(db);
        var holderRepo = new InstitutionalHolderRepository(db);
        var stockRepo = new EquityIssuerRepository(db);
        var splitRepo = new StockSplitRepository(db);
        using var priceCache = new BacktestPriceSeriesCache();
        var priceLoader = new BacktestPriceLoader(
            new EquityDailyStockPriceRepository(db),
            stockRepo,
            splitRepo,
            priceCache
        );
        var tools = new CloneBacktestTools(
            new HoldingsCloneBacktestProvider(holderRepo, holdingRepo, stockRepo, priceLoader),
            new FundScoringManager(
                holdingRepo,
                stockRepo,
                priceLoader,
                new FundScoreRepository(db)
            ),
            holderRepo,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<CloneBacktestTools>.Instance,
            links
        );

        var output = await tools.GetInstitutionCloneBacktest("0001067983");
        output.Should().Contain("Page: /institutions/0001067983/berkshire-hathaway-inc");
    }

    private static InstitutionalHoldingsTools HoldingsTools(
        EquiblesFinancialDbContext db,
        IInstitutionLinkBuilder linkBuilder = null
    )
    {
        var holdingRepo = new InstitutionalHoldingRepository(db);
        var holderRepo = new InstitutionalHolderRepository(db);
        var stockRepo = new EquityIssuerRepository(db);
        var splitRepo = new StockSplitRepository(db);
        return new InstitutionalHoldingsTools(
            holdingRepo,
            holderRepo,
            stockRepo,
            splitRepo,
            new StockCombinedQuarterService(holdingRepo, splitRepo),
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<InstitutionalHoldingsTools>.Instance,
            institutionLinkBuilder: linkBuilder
        );
    }

    private static InstitutionalHolding Holding(
        InstitutionalHolder holder,
        EquityIssuer stock,
        DateOnly reportDate,
        long shares,
        long value
    ) =>
        new()
        {
            InstitutionalHolderId = holder.Id,
            EquityIssuerId = stock.Id,
            FilingType = FilingType.Form13F,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(30),
            Shares = shares,
            Value = value,
        };

    private static InstitutionalFiling Filing(
        InstitutionalHolder holder,
        DateOnly reportDate,
        DateOnly filingDate,
        string accession
    ) =>
        new()
        {
            InstitutionalHolderId = holder.Id,
            FilingType = FilingType.Form13F,
            ReportDate = reportDate,
            FilingDate = filingDate,
            AccessionNumber = accession,
            PositionCount = 1,
            TotalValue = 10_000,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase($"institution-page-links-{Guid.NewGuid()}")
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new PricesModuleConfiguration(),
            }
        );
    }
}
