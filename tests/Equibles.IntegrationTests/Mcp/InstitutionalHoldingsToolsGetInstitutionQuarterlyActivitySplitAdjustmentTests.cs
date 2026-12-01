using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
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
/// Pins the split adjustment on <c>GetInstitutionQuarterlyActivity</c>. The tool diffs a
/// holder's positions across two report dates; when a split falls between them the two share
/// counts sit on different bases, so an economically FLAT position reads as a phantom
/// Increased move unless each side is restated onto today's basis before bucketing. This is
/// an integration test because the tool resolves the holder via a Postgres ILike name search
/// (GH-2879).
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsGetInstitutionQuarterlyActivitySplitAdjustmentTests
    : ParadeDbMcpTestBase
{
    public InstitutionalHoldingsToolsGetInstitutionQuarterlyActivitySplitAdjustmentTests(
        ParadeDbFixture fixture
    )
        : base(fixture) { }

    [Fact]
    public async Task GetInstitutionQuarterlyActivity_FlatPositionAcrossSplit_IsNotClassifiedIncreased()
    {
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        EquityIssuer microsoft = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Name: "Microsoft Corp.",
            Cik: "0000789019"
        );
        var holder = new InstitutionalHolder { Cik = "1", Name = "Fund One Capital" };
        DbContext.AddRange(apple, microsoft, holder);

        var prior = new DateOnly(2024, 9, 30);
        var current = new DateOnly(2024, 12, 31);

        // Apple did a 2:1 split between the quarters; the fund's economic position is flat
        // (1,000 pre-split → 2,000 post-split) with a flat dollar value.
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = apple.Id,
                EquityListingId = apple.Presentation.EquityListingId,
                PriceSeriesTicker = apple.Presentation.Listing.Ticker,
                EffectiveDate = new DateOnly(2024, 11, 15),
                Numerator = 2,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
            }
        );
        DbContext.Add(MakeHolding(holder, apple, prior, shares: 1_000, value: 100_000));
        DbContext.Add(MakeHolding(holder, apple, current, shares: 2_000, value: 100_000));

        // Microsoft has no split and a genuine share increase (1,000 → 3,000).
        DbContext.Add(MakeHolding(holder, microsoft, prior, shares: 1_000, value: 100_000));
        DbContext.Add(MakeHolding(holder, microsoft, current, shares: 3_000, value: 300_000));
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

        var output = await sut.GetInstitutionQuarterlyActivity("Fund One Capital");

        // The genuine Microsoft increase is bucketed as Increased with its real +2,000 delta.
        output.Should().Contain("## Increased");
        output.Should().Contain("MSFT");
        output.Should().Contain("+2,000");
        // The flat Apple position restates to Unchanged and is dropped — never Increased,
        // never a phantom +1,000.
        output.Should().NotContain("Apple");
        output.Should().NotContain("+1,000");
    }

    // A call leg and a principal amount are separate positions from the common shares, and a filed
    // principal amount is never split-restated into a phantom move.
    [Fact]
    public async Task GetInstitutionQuarterlyActivity_InstrumentLegs_AreSeparateRowsAndPrincipalIsNotRestated()
    {
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var holder = new InstitutionalHolder { Cik = "2", Name = "Fund Two Capital" };
        DbContext.AddRange(apple, holder);

        var prior = new DateOnly(2024, 9, 30);
        var current = new DateOnly(2024, 12, 31);
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = apple.Id,
                EquityListingId = apple.Presentation.EquityListingId,
                PriceSeriesTicker = apple.Presentation.Listing.Ticker,
                EffectiveDate = new DateOnly(2024, 11, 15),
                Numerator = 2,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
            }
        );
        // Flat common stake across the split, a new call leg, and a flat convertible principal.
        DbContext.Add(MakeHolding(holder, apple, prior, shares: 1_000, value: 100_000));
        DbContext.Add(MakeHolding(holder, apple, current, shares: 2_000, value: 100_000));
        var call = MakeHolding(holder, apple, current, shares: 700, value: 35_000);
        call.OptionType = OptionType.Call;
        DbContext.Add(call);
        foreach (var date in new[] { prior, current })
        {
            var principal = MakeHolding(holder, apple, date, shares: 5_000, value: 5_000);
            principal.ShareType = ShareType.Principal;
            DbContext.Add(principal);
        }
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

        var output = await sut.GetInstitutionQuarterlyActivity("Fund Two Capital");

        output.Should().Contain("| Call | 0 | 700 | +700 |");
        output.Should().MatchRegex(@"## Increased\r?\n_No stocks in this bucket this quarter\._");
        output.Should().NotContain("Common");
        output.Should().NotContain("Principal");
    }

    private static InstitutionalHolding MakeHolding(
        InstitutionalHolder holder,
        EquityIssuer stock,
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
            FilingType = FilingType.Form13F,
            Shares = shares,
            Value = value,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"acc-{stock.Presentation.Listing.Ticker}-{reportDate:yyyyMMdd}",
        };
}
