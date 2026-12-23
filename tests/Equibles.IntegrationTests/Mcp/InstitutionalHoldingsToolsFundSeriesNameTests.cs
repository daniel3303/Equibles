using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A multi-series trust files every fund under one issuer, so a holding line names the fund whose
/// series claims the listed ticker, and keeps its former name where no single series does.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsFundSeriesNameTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Quarter = new(2024, 12, 31);
    private static readonly DateOnly PriorQuarter = new(2024, 9, 30);

    [Fact]
    public async Task HoldingLines_OfAMultiSeriesTrust_NameEachFund()
    {
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAAF",
            Name: "Umbrella Trust",
            Cik: "0000000501"
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ZZZF",
            Name: "Other Trust",
            Cik: "0000000502"
        );
        var first = new InstitutionalHolder { Cik = "601", Name = "First Manager" };
        var second = new InstitutionalHolder { Cik = "602", Name = "Second Manager" };
        DbContext.AddRange(trust, other, first, second);
        DbContext.AddRange(
            Series(trust, "S000000001", "Alpha Growth Fund", "AAAF"),
            Series(trust, "S000000002", "Beta Income Fund", "BBBF", "BBBF-I"),
            Series(trust, "S000000003", "Gamma One Fund", "CCCF"),
            Series(trust, "S000000004", "Gamma Two Fund", "CCCF"),
            Series(other, "S000000005", "Foreign Claim Fund", "DDDF")
        );
        foreach (var holder in new[] { first, second })
        foreach (var quarter in new[] { PriorQuarter, Quarter })
        foreach (var ticker in new[] { null, "BBBF", "CCCF", "DDDF" })
            DbContext.Add(Holding(trust, holder, quarter, ticker));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var portfolio = await Sut().GetInstitutionPortfolio("601");
        var activity = await Sut().GetInstitutionQuarterlyActivity("601");
        var overlap = await Sut().CompareInstitutionPortfolios("601", "602");
        var consensus = await Sut().GetInstitutionConsensusHoldings(["601", "602"]);

        portfolio
            .Should()
            .Contain("| AAAF | Alpha Growth Fund |")
            .And.Contain("| BBBF | Beta Income Fund |")
            .And.Contain("| CCCF | Umbrella Trust |", "two series claim the ticker")
            .And.Contain("| DDDF | Umbrella Trust |", "another issuer's series claims it");
        foreach (var answer in new[] { activity, overlap, consensus })
            answer
                .Should()
                .Contain("| Alpha Growth Fund |")
                .And.Contain("| BBBF | Beta Income Fund |")
                .And.NotContain("Gamma")
                .And.NotContain("Foreign Claim Fund");
    }

    private InstitutionalHoldingsTools Sut() =>
        new(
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
            fundSeriesRepository: new FundSeriesRepository(DbContext)
        );

    private static FundSeries Series(
        EquityIssuer issuer,
        string seriesId,
        string name,
        params string[] tickers
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            IdentityKey = $"cs:{issuer.Id}:{seriesId}",
            Slug = seriesId.ToLowerInvariant(),
            SeriesId = seriesId,
            SeriesName = name,
            RegistrantName = issuer.Name,
            ClassTickers = [.. tickers],
            LatestNportFilingId = Guid.NewGuid(),
        };

    // Shares grow between the quarters, so every line lands in the activity's Increased section.
    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly quarter,
        string listedTicker
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ListedTicker = listedTicker,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            FilingType = FilingType.Form13F,
            Shares = quarter == Quarter ? 200 : 100,
            Value = quarter == Quarter ? 2_000 : 1_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"{holder.Cik}-{quarter:yyyyMMdd}",
            TitleOfClass = "COM",
            Cusip = $"0000000{listedTicker?[..1] ?? "A"}1",
        };
}
