using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins <c>GetMarketWide13FActivity</c>. The tool dispatches by `bucket` argument over
/// the same `InstitutionalHoldingRepository.GetQuarterlyActivity` /
/// `GetQuarterlyNewSoldOutPositions` queries used by the web page; each `Fact` exercises
/// one bucket to keep its assertions narrow.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsGetMarketWide13FActivityTests : ParadeDbMcpTestBase
{
    public InstitutionalHoldingsToolsGetMarketWide13FActivityTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetMarketWide13FActivity_UnknownBucket_ReportsValidValues()
    {
        await using var verify = Fixture.CreateDbContext();
        var sut = NewSut(verify);

        var output = await sut.GetMarketWide13FActivity(bucket: "garbage");

        output.Should().Contain("Unknown bucket");
        output.Should().Contain("top-buys");
        output.Should().Contain("sold-out-positions");
    }

    [Fact]
    public async Task GetMarketWide13FActivity_NoData_ReportsNoHoldings()
    {
        await using var verify = Fixture.CreateDbContext();
        var sut = NewSut(verify);

        var output = await sut.GetMarketWide13FActivity(bucket: "top-buys");

        output.Should().Contain("No 13F holdings data");
    }

    [Fact]
    public async Task GetMarketWide13FActivity_TopBuysBucket_RanksByDeltaValueDescending()
    {
        var prior = new DateOnly(2024, 9, 30);
        var current = new DateOnly(2024, 12, 31);
        EquityIssuer aapl = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "C1"
        );
        EquityIssuer msft = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Name: "Microsoft Corp.",
            Cik: "C2"
        );
        var holder = new InstitutionalHolder { Cik = "1", Name = "Big Fund" };
        DbContext.AddRange(aapl, msft, holder);
        // AAPL: Δ +500_000 value
        DbContext.Add(MakeHolding(aapl, holder, prior, shares: 1_000, value: 1_000_000));
        DbContext.Add(MakeHolding(aapl, holder, current, shares: 1_500, value: 1_500_000));
        // MSFT: Δ +200_000 value
        DbContext.Add(MakeHolding(msft, holder, prior, shares: 500, value: 500_000));
        DbContext.Add(MakeHolding(msft, holder, current, shares: 700, value: 700_000));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = NewSut(verify);

        var output = await sut.GetMarketWide13FActivity(bucket: "top-buys");

        output.Should().Contain("Market-wide 13F **top-buys**");
        output.Should().Contain("for 2024-12-31");
        output
            .IndexOf("AAPL", StringComparison.Ordinal)
            .Should()
            .BeLessThan(output.IndexOf("MSFT", StringComparison.Ordinal));
        output.Should().Contain("Δ Value is the change in published position value");
        output.Should().Contain("the change includes price movement");
        output.Should().Contain("read Δ Shares for the position change itself");
    }

    [Fact]
    public async Task GetMarketWide13FActivity_NewPositionsBucket_RanksByInitiatedCount()
    {
        var prior = new DateOnly(2024, 9, 30);
        var current = new DateOnly(2024, 12, 31);
        EquityIssuer aapl = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "C1"
        );
        EquityIssuer msft = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Name: "Microsoft Corp.",
            Cik: "C2"
        );
        EquityIssuer ko = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "KO",
            Name: "Coca-Cola Co.",
            Cik: "C3"
        );
        DbContext.AddRange(aapl, msft, ko);
        // AAPL gets 3 new filers (each filed prior without it), MSFT gets 1 such filer plus 5
        // first-time filers, whose books are not buys.
        for (var i = 0; i < 3; i++)
        {
            var h = new InstitutionalHolder { Cik = $"newAAPL{i}", Name = $"New AAPL {i}" };
            DbContext.Add(h);
            DbContext.Add(MakeHolding(ko, h, prior, shares: 1, value: 100));
            DbContext.Add(MakeHolding(aapl, h, current, shares: 100, value: 10_000));
        }
        var msftNew = new InstitutionalHolder { Cik = "newMSFT", Name = "New MSFT" };
        DbContext.Add(msftNew);
        DbContext.Add(MakeHolding(ko, msftNew, prior, shares: 1, value: 100));
        DbContext.Add(MakeHolding(msft, msftNew, current, shares: 100, value: 10_000));
        for (var i = 0; i < 5; i++)
        {
            var h = new InstitutionalHolder { Cik = $"firstMSFT{i}", Name = $"First MSFT {i}" };
            DbContext.Add(h);
            DbContext.Add(MakeHolding(msft, h, current, shares: 100, value: 10_000));
        }
        // Seed at least one prior-quarter row anywhere so the prior date exists in distinct dates.
        var anchor = new InstitutionalHolder { Cik = "anchor", Name = "Anchor" };
        DbContext.Add(anchor);
        DbContext.Add(MakeHolding(aapl, anchor, prior, shares: 1, value: 100));
        DbContext.Add(MakeHolding(aapl, anchor, current, shares: 1, value: 100));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = NewSut(verify);

        var output = await sut.GetMarketWide13FActivity(bucket: "new-positions");

        output.Should().Contain("new-positions");
        output.Should().Contain("# Filers Initiated");
        output
            .IndexOf("AAPL", StringComparison.Ordinal)
            .Should()
            .BeLessThan(output.IndexOf("MSFT", StringComparison.Ordinal));
        output.Should().Contain("| MSFT | Microsoft Corp. | 1 |");
        output.Should().Contain("a first-time filer's book");
    }

    [Theory]
    [InlineData("new-positions")]
    [InlineData("sold-out-positions")]
    public async Task GetMarketWide13FActivity_MixedPositions_ExplainsIssuerFilerCount(
        string bucket
    )
    {
        var prior = new DateOnly(2026, 6, 30);
        var current = new DateOnly(2026, 9, 30);
        var held = bucket == "new-positions" ? current : prior;
        var other = held == current ? prior : current;
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SKHY",
            Name: "Example Issuer",
            Cik: "C1",
            SecondaryTickers: ["SKHY.B"]
        );
        var anchor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "KO",
            Name: "Coca-Cola Co.",
            Cik: "C2"
        );
        DbContext.AddRange(issuer, anchor);
        var shares = new InstitutionalHolder { Cik = "1", Name = "Shares" };
        var options = new InstitutionalHolder { Cik = "2", Name = "Options" };
        var principal = new InstitutionalHolder { Cik = "3", Name = "Principal" };
        var zero = new InstitutionalHolder { Cik = "4", Name = "Zero" };
        foreach (var filer in new[] { shares, options, principal, zero })
        {
            DbContext.Add(filer);
            DbContext.Add(MakeHolding(anchor, filer, other, shares: 1, value: 100));
        }

        var call = MakeHolding(issuer, options, held, shares: 100, value: 10_000);
        call.OptionType = OptionType.Call;
        call.ListedTicker = "SKHY.B";
        var debt = MakeHolding(issuer, principal, held, shares: 1_000, value: 1_000);
        debt.ShareType = ShareType.Principal;
        DbContext.AddRange(
            MakeHolding(issuer, shares, held, shares: 100, value: 10_000),
            call,
            debt,
            MakeHolding(issuer, zero, held, shares: 0, value: 0)
        );
        await DbContext.SaveChangesAsync();

        await using var verify = Fixture.CreateDbContext();
        var output = await NewSut(verify)
            .GetMarketWide13FActivity(bucket, reportDate: "2026-09-30", maxResults: 25);

        output.Should().Contain("| SKHY | Example Issuer | 4 |");
        output
            .Should()
            .Contain(
                "a company's share classes together, and entries and exits count a filer once per row"
            );
        output.Should().Contain("options, principal amounts and zero-quantity rows");
        output
            .Should()
            .Contain("can exceed the number of filers holding at least one common share");
    }

    [Fact]
    public async Task GetMarketWide13FActivity_OpenWindow_ExplainsPriorQuarterCarryForward()
    {
        var prior = new DateOnly(2099, 9, 30);
        var current = new DateOnly(2099, 12, 31);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "C1"
        );
        var currentFiler = new InstitutionalHolder { Cik = "current", Name = "Current Filer" };
        var carriedFiler = new InstitutionalHolder { Cik = "carried", Name = "Carried Filer" };
        DbContext.AddRange(stock, currentFiler, carriedFiler);
        DbContext.Add(MakeHolding(stock, currentFiler, prior, shares: 100, value: 10_000));
        DbContext.Add(MakeHolding(stock, currentFiler, current, shares: 200, value: 20_000));
        DbContext.Add(MakeHolding(stock, carriedFiler, prior, shares: 50, value: 5_000));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        // The open window answers once the worker has ranked it.
        await RecordedMostHeldQuarter.Rank(Fixture.CreateDbContext, prior);
        await RecordedMostHeldQuarter.Rank(Fixture.CreateDbContext, current);

        await using var verify = Fixture.CreateDbContext();
        var output = await NewSut(verify)
            .GetMarketWide13FActivity(bucket: "top-buys", reportDate: "2099-12-31");

        output
            .Should()
            .Contain(
                "combined view: funds that have not filed yet carry their 2099-09-30 positions"
            );
        output.Should().MatchRegex("\\| 1 \\| AAPL .*\\| \\+100 \\|");
        output.Should().Contain("Δ Value is the change in published position value");
        output.Should().NotContain("figures cover only the funds that have already filed");
        output.Should().NotContain("change in stored quarter-end position value");
    }

    private InstitutionalHoldingsTools NewSut(Equibles.Data.EquiblesFinancialDbContext ctx) =>
        new(
            new InstitutionalHoldingRepository(ctx),
            new InstitutionalHolderRepository(ctx),
            new EquityIssuerRepository(ctx),
            new StockSplitRepository(ctx),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(ctx),
                new StockSplitRepository(ctx)
            ),
            ErrorManager,
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

    private static InstitutionalHolding MakeHolding(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly reportDate,
        long shares,
        long value
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            Shares = shares,
            Value = value,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"acc-{holder.Cik}-{reportDate:yyyyMMdd}",
        };
}
