using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class RevenueBreakdownToolsTests : ParadeDbMcpTestBase
{
    public RevenueBreakdownToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private RevenueBreakdownTools Sut() =>
        new(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<RevenueBreakdownTools>()
        );

    private FinancialConcept AddConcept(string tag)
    {
        var c = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(c);
        return c;
    }

    private void AddDimensionalFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        decimal value,
        DateOnly filed,
        params (string Axis, string Member)[] dimensions
    ) => AddDimensionalFact(stock, concept, fy, value, filed, "USD", dimensions);

    private void AddDimensionalFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        decimal value,
        DateOnly filed,
        string unit,
        params (string Axis, string Member)[] dimensions
    )
    {
        var fact = new FinancialFact
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(fy, 1, 1),
            PeriodEnd = new DateOnly(fy, 12, 31),
            Value = value,
            FiscalYear = fy,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = filed,
            AccessionNumber = $"acc-{Guid.NewGuid():N}"[..20],
            // Production stores the SHA-256 of the ordinal-sorted dimensions (varchar(64)),
            // not the raw QName pairs; mirror that so the value fits the column.
            DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(DbContext, dimensions),
        };
        DbContext.Set<FinancialFact>().Add(fact);
    }

    // Issuers like Apple tag operating-segment revenue with the srt:ConsolidationItemsAxis
    // qualifier from FY2025 on (segment × ConsolidationItems=OperatingSegments). The single-
    // dimension filter used to drop those facts, so the latest fiscal year vanished from the
    // segment axis (#3628). The qualifier must count as a single-axis segment cut, while any
    // other ConsolidationItems member (corporate, eliminations) stays excluded.
    [Fact]
    public async Task GetRevenueBreakdown_OperatingSegmentsQualifier_SurfacesLatestYear()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "OPSEG",
            Name: "Operating Segments Corp.",
            Cik: "0009830003"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var asc606 = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");

        // FY2024 — Cloud reported single-axis (old-style filing).
        AddDimensionalFact(
            stock,
            asc606,
            2024,
            100m,
            new DateOnly(2025, 2, 1),
            ("us-gaap:StatementBusinessSegmentsAxis", "opseg:CloudMember")
        );
        // FY2025 — operating segments carry the OperatingSegments qualifier.
        AddDimensionalFact(
            stock,
            asc606,
            2025,
            130m,
            new DateOnly(2026, 2, 1),
            ("us-gaap:StatementBusinessSegmentsAxis", "opseg:CloudMember"),
            ("srt:ConsolidationItemsAxis", "us-gaap:OperatingSegmentsMember")
        );
        AddDimensionalFact(
            stock,
            asc606,
            2025,
            70m,
            new DateOnly(2026, 2, 1),
            ("us-gaap:StatementBusinessSegmentsAxis", "opseg:HardwareMember"),
            ("srt:ConsolidationItemsAxis", "us-gaap:OperatingSegmentsMember")
        );
        // FY2025 — a corporate/non-segment cut on the same axis must never surface.
        AddDimensionalFact(
            stock,
            asc606,
            2025,
            25m,
            new DateOnly(2026, 2, 1),
            ("us-gaap:StatementBusinessSegmentsAxis", "opseg:CorporateMember"),
            ("srt:ConsolidationItemsAxis", "us-gaap:CorporateNonSegmentMember")
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("OPSEG");

        result.Should().Contain("By segment");
        result
            .Should()
            .Contain(
                "2025-12-31",
                "the OperatingSegments-qualified FY2025 facts surface on the segment axis"
            );
        result.Should().Contain("Cloud");
        result.Should().Contain("Hardware");
        result
            .Should()
            .NotContain("Corporate", "the corporate/non-segment cut is not an operating segment");
    }

    // IFRS filers tag revenue on the IFRS 8 axes, with ifrs-full:SegmentConsolidationItemsAxis
    // as the consolidation qualifier. Values are Nokia's FY2025 Form 20-F facts. The
    // operating-segments member is a transparent qualifier; eliminations and reconciling
    // items never surface, and the table keeps the reporting currency.
    [Fact]
    public async Task GetRevenueBreakdown_IfrsAxes_BreaksDownInReportingCurrencyWithoutEliminations()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "IFRSN",
            Name: "IFRS Networks Oyj",
            Cik: "0009830004"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "RevenueFromContractsWithCustomers",
            Label = "RevenueFromContractsWithCustomers",
        };
        DbContext.Set<FinancialConcept>().Add(revenue);
        var filed = new DateOnly(2026, 3, 5);
        const string segments = "ifrs-full:SegmentsAxis";
        const string consolidation = "ifrs-full:SegmentConsolidationItemsAxis";
        const string operating = "ifrs-full:OperatingSegmentsMember";

        AddDimensionalFact(stock, revenue, 2025, 19_889_000_000m, filed, "EUR");
        AddDimensionalFact(
            stock,
            revenue,
            2025,
            7_800_000_000m,
            filed,
            "EUR",
            (segments, "ifrsn:MobileNetworksMember"),
            (consolidation, operating)
        );
        AddDimensionalFact(
            stock,
            revenue,
            2025,
            2_606_000_000m,
            filed,
            "EUR",
            (segments, "ifrsn:CloudAndNetworkServicesMember"),
            (consolidation, operating)
        );
        AddDimensionalFact(
            stock,
            revenue,
            2025,
            -12_000_000m,
            filed,
            "EUR",
            (segments, "ifrsn:OtherSegmentsMember"),
            (consolidation, "ifrs-full:MaterialReconcilingItemsMember")
        );
        AddDimensionalFact(
            stock,
            revenue,
            2025,
            6_000_000m,
            filed,
            "EUR",
            (segments, "ifrsn:EliminatedSegmentMember"),
            (consolidation, "ifrs-full:EliminationOfIntersegmentAmountsMember")
        );
        AddDimensionalFact(
            stock,
            revenue,
            2025,
            5_871_000_000m,
            filed,
            "EUR",
            ("ifrs-full:GeographicalAreasAxis", "country:US")
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("IFRSN");

        result.Should().Contain("**By segment** (EUR)");
        result.Should().Contain("| Mobile Networks | 7,800,000,000 |");
        result.Should().Contain("Cloud And Network Services");
        result.Should().Contain("**By geography** (EUR)");
        result.Should().Contain("| United States | 5,871,000,000 |");
        result.Should().NotContain("Other Segments", "a reconciling item is not a segment");
        result.Should().NotContain("Eliminated Segment", "an elimination is not a segment");
        result.Should().NotContain("$", "figures stay in the reporting currency, never converted");
    }
}
