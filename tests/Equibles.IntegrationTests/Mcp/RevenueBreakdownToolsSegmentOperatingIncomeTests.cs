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

/// <summary>
/// Segment operating income (#7058) is rendered from the same business-segment axis as segment
/// revenue, but it obeys DIFFERENT rules, and getting that wrong states things about the issuer
/// that are not true:
/// <list type="bullet">
/// <item>its total row is operating income, not revenue — the shared renderer's hardcoded
/// "Total revenue (consolidated)" label would answer a revenue question with a profit figure;</item>
/// <item>segments are NOT expected to add up to the consolidated figure (unallocated corporate
/// costs sit outside them), so the revenue-shaped overlap warning would fire on a normal filing
/// and fabricate a claim about the issuer's XBRL tagging;</item>
/// <item>a partial amendment may restate only one member, so unchanged members must carry forward;
/// a newest-filing roster is authoritative only when its members reconcile as a complete
/// re-disaggregation.</item>
/// </list>
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RevenueBreakdownToolsSegmentOperatingIncomeTests : ParadeDbMcpTestBase
{
    private const string SegmentAxis = "us-gaap:StatementBusinessSegmentsAxis";

    public RevenueBreakdownToolsSegmentOperatingIncomeTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private RevenueBreakdownTools Sut() =>
        new(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<RevenueBreakdownTools>()
        );

    [Fact]
    public async Task GetRevenueBreakdown_SegmentOperatingIncome_LabelsItsOwnTotalAndSkipsTheRevenueOverlapWarning()
    {
        EquityIssuer stock = AddStock("AAPL");
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        // Consolidated revenue 416, segments sum to 416 — a clean revenue disaggregation.
        AddFact(stock, revenue, 2024, 416_000_000_000m);
        AddFact(
            stock,
            revenue,
            2024,
            250_000_000_000m,
            (SegmentAxis, "aapl:AmericasSegmentMember")
        );
        AddFact(stock, revenue, 2024, 166_000_000_000m, (SegmentAxis, "aapl:EuropeSegmentMember"));

        // Consolidated operating income 123, segments sum to 133 — a 8% overshoot that is NORMAL
        // for this axis, not evidence of overlapping tagging.
        AddFact(stock, operatingIncome, 2024, 123_000_000_000m);
        AddFact(
            stock,
            operatingIncome,
            2024,
            85_000_000_000m,
            (SegmentAxis, "aapl:AmericasSegmentMember")
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            48_000_000_000m,
            (SegmentAxis, "aapl:EuropeSegmentMember")
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("AAPL");

        result.Should().Contain("**Segment operating income**");
        result.Should().Contain("**Segment operating margin** (%)");
        result.Should().Contain("| Americas Segment | 34.0 |");
        result.Should().Contain("only where the member and exact period match");
        result.Should().Contain("Total operating income (consolidated)");
        // The profit total must never be presented as revenue.
        result.Should().NotContain("| **Total revenue (consolidated)** | $123,000,000,000");
        // The revenue-shaped overlap claim must not be made about this axis.
        var operatingIncomeSection = result[
            result.IndexOf("**Segment operating income**", StringComparison.Ordinal)..
        ];
        operatingIncomeSection.Should().NotContain("Rows on this axis overlap");
        operatingIncomeSection.Should().Contain("need not add up to consolidated operating income");

        DumpForDocs(result);
    }

    [Fact]
    public async Task GetRevenueBreakdown_ConflictingRevenueWithholdsOnlyTheMargin()
    {
        var stock = AddStock("BWAMARGIN");
        var revenue = AddConcept("Revenues");
        var income = AddConcept("OperatingIncomeLoss");
        const decimal million = 1_000_000m;
        var qualifier = ("srt:ConsolidationItemsAxis", "us-gaap:OperatingSegmentsMember");
        var drivetrain = (SegmentAxis, "bwa:DrivetrainMorseSystemsMember");
        var battery = (SegmentAxis, "bwa:BatteryChargingSystemsMember");
        AddFact(stock, revenue, 2025, 5635m * million, drivetrain);
        AddFact(stock, revenue, 2025, 5654m * million, drivetrain, qualifier);
        AddFact(stock, income, 2025, 1041m * million, drivetrain, qualifier);
        AddFact(stock, revenue, 2025, 590m * million, battery);
        AddFact(stock, revenue, 2025, 590m * million, battery, qualifier);
        AddFact(stock, income, 2025, -39m * million, battery, qualifier);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("BWAMARGIN");

        result.Should().Contain("| Drivetrain Morse Systems | $5,635,000,000 |");
        result.Should().Contain("| Drivetrain Morse Systems | $1,041,000,000 |");
        var margins = result[
            result.IndexOf("**Segment operating margin**", StringComparison.Ordinal)..
        ];
        margins.Should().Contain("| Battery Charging Systems | -6.6 |");
        margins.Should().NotContain("Drivetrain Morse Systems");
    }

    [Fact]
    public async Task GetRevenueBreakdown_ASegmentRenamedInRevenueKeepsItsOlderMargins()
    {
        // AMC Networks renamed its international segment in the 2025 report.
        var stock = AddStock("AMCXMARGIN");
        var revenue = AddConcept("Revenues");
        var income = AddConcept("OperatingIncomeLoss");
        (string, string)[] former = [(SegmentAxis, "amcx:InternationalAndOtherMember")];
        (string, string)[] renamed = [(SegmentAxis, "amcx:InternationalMember")];
        AddFact(stock, revenue, 2021, 511_317_000m, 3, former);
        AddFact(stock, revenue, 2022, 442_525_000m, 2, former);
        AddFact(stock, revenue, 2023, 404_476_000m, 1, former);
        AddFact(stock, revenue, 2022, 442_525_000m, 3, renamed);
        AddFact(stock, revenue, 2023, 404_476_000m, 2, renamed);
        AddFact(stock, income, 2021, 37_167_000m, 3, former);
        AddFact(stock, income, 2022, 3_031_000m, 2, former);
        AddFact(stock, income, 2023, -9_624_000m, 1, former);
        AddFact(stock, income, 2022, 3_031_000m, 3, renamed);
        AddFact(stock, income, 2023, -9_624_000m, 2, renamed);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("AMCXMARGIN");

        result.Should().NotContain("International And Other");
        result.Should().Contain("| International | 7.3 | 0.7 | -2.4 |");
    }

    [Fact]
    public async Task GetRevenueBreakdown_IncomeWithoutDimensionalRevenue_StillRendersIncome()
    {
        EquityIssuer stock = AddStock("SOLO");
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        AddFact(stock, revenue, 2024, 100_000_000m);
        AddFact(stock, operatingIncome, 2024, 20_000_000m);
        AddFact(stock, operatingIncome, 2024, 12_000_000m, (SegmentAxis, "solo:CoreMember"));
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("SOLO");

        result.Should().Contain("No dimensional revenue tagging is on record");
        result.Should().Contain("**Segment operating income**");
        result.Should().Contain("| Core | $12,000,000 |");
        result.Should().NotContain("**Segment operating margin**");
        result.Should().NotContain("has no dimensional revenue or segment operating income");
    }

    [Fact]
    public async Task GetRevenueBreakdown_IncomeWithoutAnyRevenueConcept_StillRendersIncome()
    {
        EquityIssuer stock = AddStock("INCOMEONLY");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        AddFact(stock, operatingIncome, 2024, 20_000_000m);
        AddFact(stock, operatingIncome, 2024, 12_000_000m, (SegmentAxis, "incomeonly:CoreMember"));
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("INCOMEONLY");

        result.Should().Contain("No dimensional revenue tagging is on record");
        result.Should().Contain("**Segment operating income**");
        result.Should().Contain("| Core | $12,000,000 |");
        result.Should().NotContain("**Segment operating margin**");
        result.Should().NotContain("has no dimensional revenue or segment operating income");
    }

    [Fact]
    public async Task GetRevenueBreakdown_MultiYearDurationsNeverRenderAsAnnualSegments()
    {
        EquityIssuer stock = AddStock("SPAN");
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        AddFact(stock, revenue, 2024, 100m);
        AddFact(stock, revenue, 2024, 60m, (SegmentAxis, "span:CurrentMember"));
        AddFact(stock, operatingIncome, 2024, 20m);
        AddFact(stock, operatingIncome, 2024, 12m, (SegmentAxis, "span:CurrentMember"));

        AddFactWithSpan(
            stock,
            revenue,
            new DateOnly(2020, 1, 1),
            new DateOnly(2025, 12, 31),
            7_777m
        );
        AddFactWithSpan(
            stock,
            revenue,
            new DateOnly(2020, 1, 1),
            new DateOnly(2025, 12, 31),
            9_999m,
            (SegmentAxis, "span:InceptionToDateMember")
        );
        AddFactWithSpan(
            stock,
            operatingIncome,
            new DateOnly(2020, 1, 1),
            new DateOnly(2025, 12, 31),
            6_666m
        );
        AddFactWithSpan(
            stock,
            operatingIncome,
            new DateOnly(2020, 1, 1),
            new DateOnly(2025, 12, 31),
            8_888m,
            (SegmentAxis, "span:InceptionToDateMember")
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("SPAN");

        result.Should().Contain("Current");
        result.Should().NotContain("Inception To Date");
        result.Should().NotContain("2025-12-31");
        result.Should().NotContain("7,777");
        result.Should().NotContain("6,666");
        result.Should().NotContain("9,999");
        result.Should().NotContain("8,888");
    }

    [Fact]
    public async Task GetRevenueBreakdown_SegmentOperatingIncome_CarriesUnchangedMembersAcrossPartialAmendment()
    {
        // A partial amendment can restate one segment without repeating every unchanged member.
        // Treating that one-row filing as the whole roster silently deletes valid segments.
        EquityIssuer stock = AddStock("NVDA");
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        // Seed matching segment revenue so this case also exercises the derived-margin path.
        AddFact(stock, revenue, 2024, 60_000_000_000m);
        AddFact(stock, revenue, 2024, 35_000_000_000m, (SegmentAxis, "nvda:ComputeMember"));
        AddFact(stock, revenue, 2024, 25_000_000_000m, (SegmentAxis, "nvda:GraphicsMember"));

        AddFact(stock, operatingIncome, 2024, 30_000_000_000m);
        // Original filing reports all three segments.
        AddFact(
            stock,
            operatingIncome,
            2024,
            10_000_000_000m,
            1,
            [(SegmentAxis, "nvda:ComputeMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            8_000_000_000m,
            1,
            [(SegmentAxis, "nvda:GraphicsMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            2_000_000_000m,
            1,
            [(SegmentAxis, "nvda:SingaporeMember")]
        );
        // Amendment restates Compute alone. Its $11B cannot reconcile to the $30B consolidated
        // figure, proving that this is not a complete re-disaggregation. Its margin stays blank: the
        // original filing's own $10B over the same revenue is 28.6%, not 31.4%.
        AddFact(
            stock,
            operatingIncome,
            2024,
            11_000_000_000m,
            2,
            [(SegmentAxis, "nvda:ComputeMember")]
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("NVDA");

        RevenueBreakdownToolBaseline.AssertOutput("income-and-margin", result);
    }

    [Fact]
    public async Task GetRevenueBreakdown_SegmentOperatingIncome_DropsOldMemberAfterCompleteRedisaggregation()
    {
        EquityIssuer stock = AddStock("DROP");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        AddFact(stock, operatingIncome, 2024, 20_000_000_000m);
        AddFact(
            stock,
            operatingIncome,
            2024,
            10_000_000_000m,
            1,
            [(SegmentAxis, "drop:ComputeMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            8_000_000_000m,
            1,
            [(SegmentAxis, "drop:GraphicsMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            2_000_000_000m,
            1,
            [(SegmentAxis, "drop:SingaporeMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            11_000_000_000m,
            2,
            [(SegmentAxis, "drop:ComputeMember")]
        );
        AddFact(
            stock,
            operatingIncome,
            2024,
            9_000_000_000m,
            2,
            [(SegmentAxis, "drop:GraphicsMember")]
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("DROP");

        result.Should().Contain("$11,000,000,000");
        result.Should().Contain("$9,000,000,000");
        result.Should().NotContain("Singapore");
    }

    [Fact]
    public async Task GetRevenueBreakdown_MergesMemberQNameSpellingDriftAcrossYearsBeforeBuildingMargins()
    {
        EquityIssuer stock = AddStock("AMD");
        var revenue = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var operatingIncome = AddConcept("OperatingIncomeLoss");

        AddFact(stock, revenue, 2023, 100m);
        AddFact(stock, revenue, 2023, 60m, (SegmentAxis, "amd:DatacenterMember"));
        AddFact(stock, revenue, 2023, 40m, (SegmentAxis, "amd:ClientMember"));
        AddFact(stock, revenue, 2024, 200m);
        AddFact(stock, revenue, 2024, 120m, (SegmentAxis, "amd:DataCenterMember"));
        AddFact(stock, revenue, 2024, 80m, (SegmentAxis, "amd:ClientMember"));

        AddFact(stock, operatingIncome, 2023, 25m);
        AddFact(stock, operatingIncome, 2023, 15m, (SegmentAxis, "amd:DatacenterMember"));
        AddFact(stock, operatingIncome, 2023, 10m, (SegmentAxis, "amd:ClientMember"));
        AddFact(stock, operatingIncome, 2024, 50m);
        AddFact(stock, operatingIncome, 2024, 30m, (SegmentAxis, "amd:DataCenterMember"));
        AddFact(stock, operatingIncome, 2024, 20m, (SegmentAxis, "amd:ClientMember"));
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetRevenueBreakdown("AMD");
        var marginSection = result[
            result.IndexOf("**Segment operating margin**", StringComparison.Ordinal)..
        ];

        marginSection.Should().Contain("| Component | 2023-12-31 | 2024-12-31 |");
        marginSection.Should().Contain("| Data Center | 25.0 | 25.0 |");
        marginSection.Should().NotContain("| Datacenter |");
    }

    // Writes the real rendering so a docs example is copied from tool output rather than written
    // by hand. Off unless explicitly requested, so the suite stays side-effect free in CI.
    private static void DumpForDocs(string result)
    {
        if (Environment.GetEnvironmentVariable("EQUIBLES_DUMP_DOCS_EXAMPLE") != "1")
            return;

        File.WriteAllText(
            Path.Combine(Path.GetTempPath(), "revenue-breakdown-docs-example.txt"),
            result
        );
    }

    private EquityIssuer AddStock(string ticker)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Inc.",
            Cik: "0000320193"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private FinancialConcept AddConcept(string tag)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        decimal value,
        params (string Axis, string Member)[] dimensions
    ) => AddFact(stock, concept, fy, value, 1, dimensions);

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        decimal value,
        int filedYearOffset,
        (string Axis, string Member)[] dimensions
    )
    {
        var fact = new FinancialFact
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(fy, 1, 1),
            PeriodEnd = new DateOnly(fy, 12, 31),
            Value = value,
            FiscalYear = fy,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(fy + filedYearOffset, 2, 1),
            AccessionNumber = $"acc-{Guid.NewGuid():N}"[..20],
            DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(DbContext, dimensions),
        };
        DbContext.Set<FinancialFact>().Add(fact);
    }

    private void AddFactWithSpan(
        EquityIssuer stock,
        FinancialConcept concept,
        DateOnly periodStart,
        DateOnly periodEnd,
        decimal value,
        params (string Axis, string Member)[] dimensions
    )
    {
        var fact = new FinancialFact
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            Value = value,
            FiscalYear = periodEnd.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = periodEnd.AddDays(45),
            AccessionNumber = $"acc-{Guid.NewGuid():N}"[..20],
            DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(DbContext, dimensions),
        };
        DbContext.Set<FinancialFact>().Add(fact);
    }
}
