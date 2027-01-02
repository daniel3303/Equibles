using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Helpers;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using File = Equibles.Media.Data.Models.File;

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
            NullLogger<RevenueBreakdownTools>(),
            new DocumentRepository(DbContext)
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

    private FinancialFact AddDimensionalFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        decimal value,
        DateOnly filed,
        params (string Axis, string Member)[] dimensions
    ) => AddDimensionalFact(stock, concept, fy, value, filed, "USD", dimensions);

    private FinancialFact AddDimensionalFact(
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
        return fact;
    }

    [Fact]
    public async Task GetRevenueBreakdown_DualBasisFiling_RendersTheCoreSelection()
    {
        // Emera's FY2019 lines from the filing dated 2021-03-31, amounts in millions of CAD.
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "EMABASIS",
            Name: "Emera Fixture",
            Cik: "0009830008"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var concept = AddConcept("Revenues");
        var filed = new DateOnly(2021, 3, 31);
        const decimal million = 1_000_000m;
        var axis = RevenueBreakdownCore.SegmentAxes[0];
        var start = new DateOnly(2019, 1, 1);
        var end = new DateOnly(2019, 12, 31);
        var rows = new List<DimensionalRevenueRow>();
        foreach (
            var (member, bare, qualified) in new (string, decimal, decimal)[]
            {
                ("ema:CanadianElectricUtilitiesMember", 1430m, 1429m),
                ("ema:FloridaElectricUtilityMember", 2607m, 2596m),
                ("ema:GasUtilitiesAndInfrastructureMember", 1119m, 1097m),
                ("ema:OtherElectricUtilitiesMember", 744m, 744m),
                ("us-gaap:CorporateAndOtherMember", 282m, 245m),
            }
        )
        {
            AddDimensionalFact(stock, concept, 2019, bare * million, filed, "CAD", (axis, member));
            AddDimensionalFact(
                stock,
                concept,
                2019,
                qualified * million,
                filed,
                "CAD",
                (axis, member),
                (
                    RevenueBreakdownCore.ConsolidationItemsAxis,
                    RevenueBreakdownCore.OperatingSegmentsMember
                )
            );
            rows.Add(
                new(axis, member, end, bare * million, "CAD", filed, start)
                {
                    IsOperatingSegmentsQualified = false,
                }
            );
            rows.Add(
                new(axis, member, end, qualified * million, "CAD", filed, start)
                {
                    IsOperatingSegmentsQualified = true,
                }
            );
        }
        AddDimensionalFact(stock, concept, 2019, 6111m * million, filed, "CAD");
        await DbContext.SaveChangesAsync();
        var exact = new RevenueBreakdownTotals([new(start, end, "CAD", 6111m * million, filed, 0)]);
        var table = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            RevenueBreakdownCore.SegmentAxes,
            1,
            null,
            exact
        );
        var rendered = await Sut().GetRevenueBreakdown("EMABASIS");

        foreach (var member in table.Members)
        {
            Assert.Contains(
                $"| {member.Label} | {FactMarkdown.Value(member.Values.Single().Value, "CAD")} |",
                rendered
            );
        }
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

        RevenueBreakdownToolBaseline.AssertOutput("us-gaap", result);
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

        RevenueBreakdownToolBaseline.AssertOutput("ifrs", result);
    }

    [Fact]
    public async Task GetRevenueBreakdown_QualifiedSegmentsWithConsolidatedMember_KeepsReportedReconciliation()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SEGREC",
            Name: "Segment Reconciliation Fixture",
            Cik: "0009830011"
        );
        DbContext.Add(stock);
        var concept = AddConcept("Revenues");
        var filing = AddFiling(stock, "Annual report");
        var filed = new DateOnly(2026, 2, 1);
        var axis = RevenueBreakdownCore.SegmentAxes[0];
        var qualifier = (
            RevenueBreakdownCore.ConsolidationItemsAxis,
            RevenueBreakdownCore.OperatingSegmentsMember
        );
        AddDimensionalFact(stock, concept, 2025, 95m, filed).DocumentId = filing.Id;
        AddDimensionalFact(
            stock,
            concept,
            2025,
            95m,
            filed,
            (axis, "seg:AllSegmentsMember")
        ).DocumentId = filing.Id;
        AddDimensionalFact(
            stock,
            concept,
            2025,
            60m,
            filed,
            (axis, "seg:EastMember"),
            qualifier
        ).DocumentId = filing.Id;
        AddDimensionalFact(
            stock,
            concept,
            2025,
            40m,
            filed,
            (axis, "seg:WestMember"),
            qualifier
        ).DocumentId = filing.Id;
        AddDimensionalFact(
            stock,
            concept,
            2025,
            -5m,
            filed,
            (RevenueBreakdownCore.ConsolidationItemsAxis, "us-gaap:IntersegmentEliminationMember")
        ).DocumentId = filing.Id;
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("SEGREC");

        result.Should().Contain("Intersegment Elimination");
        result.Should().Contain("East").And.Contain("West");
        result.Should().NotContain("All Segments").And.NotContain("Rows on this axis overlap");
    }

    private Document AddFiling(EquityIssuer issuer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            DocumentType = DocumentType.TenK,
            LineCount = 1,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
                Size = bytes.Length,
                FileContent = new FileContent { Bytes = bytes },
            },
        };
        DbContext.Add(document);
        return document;
    }

    [Fact]
    public async Task GetRevenueBreakdown_SeparateFilings_CitesReadableSourcesPerMetricAndPeriod()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SOURCE",
            Name: "Source Inc.",
            Cik: "0009830005"
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHER",
            Name: "Other Inc.",
            Cik: "0009830006"
        );
        DbContext.AddRange(stock, other);
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var income = AddConcept("OperatingIncomeLoss");
        var original = AddFiling(stock, "Cloud revenue 80");
        var revised = AddFiling(stock, "Cloud revenue 100");
        var profit = AddFiling(stock, "Cloud operating income 25");
        var totals = AddFiling(stock, "Revenue 150, operating income 40");
        var wrongIssuer = AddFiling(other, "Cloud revenue 60");
        var empty = AddFiling(stock, "");
        var cloud = ("us-gaap:StatementBusinessSegmentsAxis", "source:CloudMember");
        var filed = new DateOnly(2025, 2, 1);
        AddDimensionalFact(stock, revenue, 2022, 60m, filed.AddYears(-2), cloud).DocumentId =
            wrongIssuer.Id;
        AddDimensionalFact(stock, revenue, 2023, 70m, filed.AddYears(-1), cloud).DocumentId =
            empty.Id;
        AddDimensionalFact(stock, revenue, 2024, 80m, filed, cloud).DocumentId = original.Id;
        AddDimensionalFact(stock, revenue, 2024, 100m, filed.AddDays(1), cloud).DocumentId =
            revised.Id;
        AddDimensionalFact(stock, income, 2024, 25m, filed, cloud).DocumentId = profit.Id;
        AddDimensionalFact(stock, revenue, 2024, 150m, filed).DocumentId = totals.Id;
        AddDimensionalFact(stock, income, 2024, 40m, filed).DocumentId = totals.Id;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var result = (await Sut().GetRevenueBreakdown("SOURCE")).ReplaceLineEndings("\n");

        var marginIds = string.Join(", ", new[] { revised.Id, profit.Id }.Order());
        result
            .Should()
            .Contain($"| Cloud | $60 | $70 | $100 |\n| documentId | — | — | {revised.Id} |")
            .And.Contain(
                $"| **Total revenue (consolidated)** | — | — | $150 |\n| documentId | — | — | {totals.Id} |"
            )
            .And.Contain($"| Cloud | $25 |\n| documentId | {profit.Id} |")
            .And.Contain(
                $"| **Total operating income (consolidated)** | $40 |\n| documentId | {totals.Id} |"
            )
            .And.Contain($"| Cloud | 25.0 |\n| documentId | {marginIds} |")
            .And.Contain("ReadDocumentLines or SearchDocument", Exactly.Times(1));
    }
}
