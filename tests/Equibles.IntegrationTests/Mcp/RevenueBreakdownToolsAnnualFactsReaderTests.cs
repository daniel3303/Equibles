using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// GetRevenueBreakdown's consolidated total row is the annual revenue a host states
/// (<see cref="IAnnualFinancialFactsReader"/>); the members and the totals they reconcile to stay the facts'. Made-up
/// issuer: 2024 and 2025 revenue of 100M and 120M, split into Cloud and Devices.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class RevenueBreakdownToolsAnnualFactsReaderTests : ParadeDbMcpTestBase
{
    private const string SegmentAxis = "us-gaap:StatementBusinessSegmentsAxis";

    public RevenueBreakdownToolsAnnualFactsReaderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private RevenueBreakdownTools Sut(IAnnualFinancialFactsReader reader = null) =>
        new(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<RevenueBreakdownTools>(),
            annualFactsReader: reader
        );

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int year,
        decimal value,
        params (string Axis, string Member)[] dimensions
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(year, 1, 1),
                    PeriodEnd = new DateOnly(year, 12, 31),
                    Value = value,
                    FiscalYear = year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(year + 1, 2, 1),
                    AccessionNumber = $"acc-{Guid.NewGuid():N}"[..20],
                    DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
                        DbContext,
                        dimensions
                    ),
                }
            );

    private async Task<EquityIssuer> Seed()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ACME",
            Name: "Acme Corp",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        DbContext.Set<FinancialConcept>().Add(revenue);
        AddFact(stock, revenue, 2024, 100_000_000m);
        AddFact(stock, revenue, 2024, 60_000_000m, (SegmentAxis, "acme:CloudMember"));
        AddFact(stock, revenue, 2024, 40_000_000m, (SegmentAxis, "acme:DevicesMember"));
        AddFact(stock, revenue, 2025, 120_000_000m);
        AddFact(stock, revenue, 2025, 70_000_000m, (SegmentAxis, "acme:CloudMember"));
        AddFact(stock, revenue, 2025, 50_000_000m, (SegmentAxis, "acme:DevicesMember"));
        await DbContext.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public async Task GetRevenueBreakdown_NoReaderOrUnhandled_AnswersTheSame()
    {
        await Seed();

        var standalone = await Sut().GetRevenueBreakdown("ACME");

        (await Sut(new FakeAnnualFactsReader()).GetRevenueBreakdown("ACME"))
            .Should()
            .Be(standalone);
        standalone
            .Should()
            .Contain("| **Total revenue (consolidated)** | $100,000,000 | $120,000,000 |");
    }

    [Fact]
    public async Task GetRevenueBreakdown_StatedRevenue_IsTheTotalRowAndMembersStay()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 105_000_000m)
        );

        var result = await Sut(reader).GetRevenueBreakdown("ACME");

        result
            .Should()
            .Contain("| **Total revenue (consolidated)** | — | $105,000,000 |", "2024 is withheld");
        result.Should().Contain("$70,000,000").And.Contain("$60,000,000");
        result.Should().Contain("Rows on this axis overlap", "the note reads the total row shown");
    }

    [Fact]
    public async Task GetRevenueBreakdown_EmptyHistory_DropsTheTotalRow()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var result = await Sut(reader).GetRevenueBreakdown("ACME");

        result.Should().NotContain("Total revenue (consolidated)");
        result.Should().Contain("Cloud").And.Contain("$70,000,000");
    }
}
