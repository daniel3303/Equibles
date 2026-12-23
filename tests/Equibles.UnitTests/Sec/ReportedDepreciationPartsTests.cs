using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The FY2025 cash-flow add-back lines of ESEF reports, as each report anchors them, in millions: Legrand states four
/// lines under the add-back that includes impairment (409.1 in all), Schneider two under the plain one (871 plus 781)
/// beside a separate impairment line, Worldline three under the plain one with impairment inside one of them, Safran
/// one line that bundles provisions with the charge, and BICO a total "including discontinued operations" beside its
/// discontinued part. A fact under the <see cref="Constructed"/> accession is made up for its test.
/// </summary>
public class ReportedDepreciationPartsTests
{
    private const string Constructed = "0000000000-00-000000";
    private const string WithImpairment = ReportedDepreciationParts.WithImpairmentTag;
    private const string Plain = ReportedDepreciationParts.PlainTag;
    private const string Depreciation = "AdjustmentsForDepreciationExpense";
    private const string Impairment =
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss";

    private sealed record Report(
        Guid IssuerId,
        Guid DocumentId,
        string Accession,
        string Filed,
        string Unit = "EUR"
    );

    private static readonly Report Legrand = new(
        Guid.NewGuid(),
        new Guid("523b21a7-47d6-463a-8e93-afccdf5b8bda"),
        "969500XXRPGD7HCAFA90-20251231-FR",
        "2026-04-09"
    );

    private static readonly Report Schneider = new(
        Guid.NewGuid(),
        new Guid("af6fa700-bcc2-4248-94f8-4b481a1e26b3"),
        "969500A1YF1XUYYXS284-20251231-FR",
        "2026-04-07"
    );

    private static readonly Report Safran = new(
        Guid.NewGuid(),
        new Guid("b94c043a-51bc-4098-8fac-1b4377ee0ada"),
        "969500UIC89GT3UL7L24-20251231-FR",
        "2026-04-07"
    );

    private static readonly Guid WorldlineIssuer = Guid.NewGuid();

    private static readonly Report Worldline2025 = new(
        WorldlineIssuer,
        new Guid("083707df-d1cc-4071-a402-aa7cf0797faf"),
        "549300CJMQNCA0U4TS33-20251231-FR",
        "2026-03-10"
    );

    private static readonly Report Worldline2024 = new(
        WorldlineIssuer,
        new Guid("4db95c85-69c1-47da-85c6-cd9925dc0f7a"),
        "549300CJMQNCA0U4TS33-20241231-FR",
        "2025-04-15"
    );

    private static readonly Report Bico = new(
        Guid.NewGuid(),
        new Guid("92e0dc65-335b-4c7d-b955-8fa2dbd093c3"),
        "549300FE4PT8NDXXNK85-20251231-SE",
        "2026-10-26"
    );

    // One company line of a report: its concept, its name, the IFRS add-backs it is a part of, and those it is wider
    // than.
    private sealed record CompanyLine(
        Report Report,
        Guid ConceptId,
        string Name,
        string[] Under,
        string[] Over = null
    )
    {
        public ReportedDepreciationParts.Line Anchors =>
            new(Report.DocumentId, ConceptId, Name, Under.ToHashSet(), (Over ?? []).ToHashSet());

        public FinancialFact Year(int year, decimal millions, string accession = null) =>
            Fact(Report, ConceptId, year, millions, accession);
    }

    private static FinancialFact Fact(
        Report report,
        Guid conceptId,
        int year,
        decimal millions,
        string accession = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = report.IssuerId,
            DocumentId = report.DocumentId,
            FinancialConceptId = conceptId,
            Unit = report.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = millions * 1_000_000m,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.EsefAnnualReport,
            FiledDate = DateOnly.Parse(report.Filed),
            AccessionNumber = accession ?? report.Accession,
            DimensionsKey = "",
        };

    private static readonly CompanyLine[] LegrandLines =
    [
        new(
            Legrand,
            new Guid("1d32f4cb-db9b-4dd1-aa99-ecb46a24c601"),
            "legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets Adjustments for depreciation and amortisation of tangible assets",
            [WithImpairment]
        ),
        new(
            Legrand,
            new Guid("de9e96df-228c-405f-bdbf-1072cb75fbaf"),
            "legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets Adjustments for depreciation and amortisation of intangible assets",
            [WithImpairment]
        ),
        new(
            Legrand,
            new Guid("48ad3bdc-9fb4-4bdb-9075-2daf6c5f162a"),
            "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts Adjustments for depreciation and amortisation of capitalized development costs",
            [WithImpairment]
        ),
        new(
            Legrand,
            new Guid("f18c57f1-1118-41d5-99a9-f2f0d1ca3331"),
            "legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets Adjustments for depreciation and amortisation of right-of-use assets",
            [WithImpairment]
        ),
    ];

    private static readonly ReportedDepreciationParts.Line[] LegrandAnchors =
    [
        .. LegrandLines.Select(line => line.Anchors),
    ];

    private static readonly FinancialFact[] LegrandYear =
    [
        LegrandLines[0].Year(2025, 146.6m),
        LegrandLines[1].Year(2025, 145.3m),
        LegrandLines[2].Year(2025, 23.7m),
        LegrandLines[3].Year(2025, 93.5m),
    ];

    // Legrand's report tags goodwill impairment as nil.
    private static readonly FinancialFact LegrandImpairment = Fact(
        Legrand,
        Guid.NewGuid(),
        2025,
        0m
    );

    private static readonly CompanyLine SchneiderPlant = new(
        Schneider,
        new Guid("6aa458e0-a0d9-4c61-930e-13b5f27c53b8"),
        "schneiderelectric:AdjustmentsForDepreciationOfPropertyPlantAndEquipment Adjustments for depreciation of property, plant and equipment",
        [Plain]
    );

    private static readonly CompanyLine SchneiderIntangibles = new(
        Schneider,
        new Guid("27953871-fc2c-4e19-9101-573ee1eee2d6"),
        "schneiderelectric:AdjustmentsForDepreciationOfIntangibleAssetsOtherThanGoodwill Adjustments for depreciation of intangible assets other than goodwill",
        [Plain]
    );

    private static readonly CompanyLine SchneiderAssociatesImpairment = new(
        Schneider,
        new Guid("878ebe01-10a8-475a-8b73-70df034ced5b"),
        "schneiderelectric:AdjustmentsForImpairmentOfInvestmentsInAssociatesAndJointVentures Adjustments for impairment of investments in associates and joint ventures",
        [Impairment]
    );

    private static readonly ReportedDepreciationParts.Line[] SchneiderAnchors =
    [
        SchneiderPlant.Anchors,
        SchneiderIntangibles.Anchors,
        SchneiderAssociatesImpairment.Anchors,
    ];

    private static readonly FinancialFact[] SchneiderYear =
    [
        SchneiderPlant.Year(2025, 871m),
        SchneiderIntangibles.Year(2025, 781m),
        SchneiderAssociatesImpairment.Year(2025, -388m),
    ];

    // Schneider's report tags its impairment add-back on the standard line: 53M.
    private static readonly FinancialFact SchneiderImpairment = Fact(
        Schneider,
        Guid.NewGuid(),
        2025,
        53m
    );

    private static readonly CompanyLine SafranBundle = new(
        Safran,
        new Guid("4cdd5dfd-a875-4966-9998-4be3ea8d8f7c"),
        "safran:AdjustmentsForProvisionsDepreciationAndAmortisationExpense Adjustments for provisions, depreciation and amortisation expense",
        [],
        [WithImpairment]
    );

    // Worldline's lines keep their concepts from one report to the next.
    private static readonly Guid WorldlineRightOfUse = Guid.NewGuid();
    private static readonly Guid WorldlineAssets = Guid.NewGuid();
    private static readonly Guid WorldlineCustomerRelationships = Guid.NewGuid();

    private static CompanyLine[] WorldlineLines(Report report)
    {
        var rightOfUse = new CompanyLine(
            report,
            WorldlineRightOfUse,
            "wln:AdjustementsForDepreciationOfRightOfUse Adjustements For Depreciation Of Right Of Use",
            [Depreciation]
        );
        var assets = new CompanyLine(
            report,
            WorldlineAssets,
            "wln:AdjustmentsForDepreciationOfAssetsExcludingRightOfUseAssetAndCustomerRelationshipsAndPatentAmortization Adjustments For Depreciation Of Assets Excluding Right Of Use Asset And Customer Relationships And Patent Amortization",
            [Plain]
        );
        var customerRelationships = new CompanyLine(
            report,
            WorldlineCustomerRelationships,
            "wln:AdjustmentsForNoncurrentAssetsCustomerRelationshipsAndPatentAmortization Adjustments For Noncurrent Assets Customer Relationships And Patent Amortization",
            [Plain]
        );
        return [rightOfUse, assets, customerRelationships];
    }

    private static List<FinancialFact> Sums(
        IEnumerable<ReportedDepreciationParts.Line> lines,
        IEnumerable<FinancialFact> lineFacts,
        IEnumerable<FinancialFact> statingFacts = null,
        IEnumerable<FinancialFact> impairmentFacts = null,
        ReportedDepreciationParts.Statement statement = null
    ) =>
        ReportedDepreciationParts.Sums(
            [.. lines],
            [.. lineFacts],
            [.. statingFacts ?? []],
            [.. impairmentFacts ?? []],
            statement ?? ReportedDepreciationParts.Statement.None
        );

    // An IFRS concept a report states itself, beside its add-backs.
    private sealed record StatedConcept(Report Report, string Tag)
    {
        public Guid ConceptId { get; } = Guid.NewGuid();

        public FinancialFact Year(int year, decimal millions) =>
            Fact(Report, ConceptId, year, millions);
    }

    private static ReportedDepreciationParts.Statement Statement(
        CompanyLine[] lines,
        StatedConcept[] concepts,
        FinancialFact[] facts
    ) =>
        new(
            [.. lines.Select(line => line.Anchors)],
            concepts.ToDictionary(concept => concept.ConceptId, concept => concept.Tag),
            facts
        );

    // A copy of a stated fact with another amount, made up for its test.
    private static FinancialFact Restated(FinancialFact fact, decimal millions)
    {
        var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
        copy.Value = millions * 1_000_000m;
        copy.AccessionNumber = Constructed;
        return copy;
    }

    [Fact]
    public void Sums_LegrandLinesUnderTheChargeWithImpairment_SumsAsIncludingImpairment()
    {
        var sums = Sums(LegrandAnchors, LegrandYear, impairmentFacts: [LegrandImpairment]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(409_100_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
        sum.FiscalYear.Should().Be(2025);
        sum.EquityIssuerId.Should().Be(Legrand.IssuerId);
        DepreciationTotal.IsSum(sum).Should().BeTrue();
        DepreciationTotal.IsImpairmentInclusive(sum).Should().BeTrue();
        DepreciationTotal.MarkerFor(sum).Should().Be(DepreciationTotal.ImpairmentSumMarker);
        var note = DepreciationTotal.SumNote + " " + DepreciationTotal.ImpairmentNote;
        DepreciationTotal.NoteFor(sum).Should().Be(note);
    }

    // Made up: Schneider's lines and 53M impairment add-back, without the 457M of impairment its report states besides.
    [Fact]
    public void Sums_PlainLinesBesideAnAddBackCoveringTheImpairmentStated_SumsAsPlain()
    {
        var sums = Sums(SchneiderAnchors, SchneiderYear, impairmentFacts: [SchneiderImpairment]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(1_652_000_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
        DepreciationTotal.IsImpairmentInclusive(sum).Should().BeFalse();
        DepreciationTotal.MarkerFor(sum).Should().Be(DepreciationTotal.SumMarker);
        DepreciationTotal.NoteFor(sum).Should().Be(DepreciationTotal.SumNote);
    }

    [Fact]
    public void Sums_WorldlinePlainLinesWithNoImpairmentStatedApart_SumsAsIncludingImpairment()
    {
        var lines = WorldlineLines(Worldline2025);

        var sums = Sums(
            lines.Select(line => line.Anchors),
            [
                lines[0].Year(2025, 108.4m),
                lines[1].Year(2025, 244.6m),
                lines[2].Year(2025, 4_937.4m),
            ]
        );

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(5_290_400_000m);
        DepreciationTotal.IsImpairmentInclusive(sum).Should().BeTrue();
    }

    [Fact]
    public void Sums_WorldlineYearRestatedInTheNextReport_ReadsTheLatestFiling()
    {
        var restating = WorldlineLines(Worldline2025);
        var original = WorldlineLines(Worldline2024);

        var sums = Sums(
            [.. restating.Select(line => line.Anchors), .. original.Select(line => line.Anchors)],
            [
                restating[0].Year(2024, 100.7m),
                restating[1].Year(2024, 222.8m),
                restating[2].Year(2024, 260m),
                original[0].Year(2024, 109.5m),
                original[1].Year(2024, 240.8m),
                original[2].Year(2024, 260m),
            ]
        );

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(583_500_000m);
        sum.AccessionNumber.Should().Be(Worldline2025.Accession);
    }

    // Made up: Worldline's FY2025 report restating FY2024 without anchoring its lines.
    [Fact]
    public void Sums_YearRestatedInALaterReportThatSumsNothing_GivesNone()
    {
        var restating = WorldlineLines(Worldline2025);
        var original = WorldlineLines(Worldline2024);

        var sums = Sums(
            original.Select(line => line.Anchors),
            [
                restating[0].Year(2024, 100.7m),
                restating[1].Year(2024, 222.8m),
                restating[2].Year(2024, 260m),
                original[0].Year(2024, 109.5m),
                original[1].Year(2024, 240.8m),
                original[2].Year(2024, 260m),
            ]
        );

        sums.Should().BeEmpty();
    }

    private static readonly Guid ZalarisIssuer = Guid.NewGuid();

    private static readonly Report Zalaris2024 = new(
        ZalarisIssuer,
        new Guid("d2717337-bc6f-4179-9f4d-7b1a1df41ce7"),
        "549300XBITM62HH7HW18-20241231-NO",
        "2025-05-08"
    );

    private static readonly Report Zalaris2025 = new(
        ZalarisIssuer,
        new Guid("7586029c-3cb7-4754-b175-e344750d45a7"),
        "549300XBITM62HH7HW18-20251231-NO",
        "2026-10-21"
    );

    private static readonly Guid ZalarisContractCosts = Guid.NewGuid();
    private static readonly Guid ZalarisIntangibles = Guid.NewGuid();
    private static readonly Guid ZalarisPlant = Guid.NewGuid();
    private static readonly Guid ZalarisRightOfUse = Guid.NewGuid();

    // Zalaris's add-back lines as one report anchors them, in millions of kroner.
    private static (CompanyLine ContractCosts, CompanyLine[] Assets) ZalarisLines(Report report) =>
        (
            new(
                report,
                ZalarisContractCosts,
                "zal:AdjustmentsForAmortisationAssetsRecognisedFromCostsIncurredToObtainOrFulfilContractsWithCustomers Adjustments for amortisation, assets recognised from costs incurred to obtain or fulfil contracts with customers",
                ["AdjustmentsForAmortisationExpense"]
            ),
            [
                new(
                    report,
                    ZalarisIntangibles,
                    "zal:AdjustmentsForAmortisationExpenseIntangibleAssets Adjustments for amortisation expense, intangible assets",
                    ["AdjustmentsForAmortisationExpense"]
                ),
                new(
                    report,
                    ZalarisPlant,
                    "zal:AdjustmentsForDepreciationPropertyPlantAndEquipment Adjustments for depreciation, property, plant and equipment",
                    [Depreciation]
                ),
                new(
                    report,
                    ZalarisRightOfUse,
                    "zal:AdjustmentsForDepreciationRightOfUseAssets Adjustments for depreciation, right-of-use assets",
                    [Depreciation]
                ),
            ]
        );

    private static FinancialFact Kroner(FinancialFact fact)
    {
        fact.Unit = "NOK";
        return fact;
    }

    // Zalaris's FY2024 report adds back contract-cost amortisation; its FY2025 report restates FY2024 without it.
    private static List<FinancialFact> ZalarisFacts(decimal? restatedContractCosts)
    {
        var (contractCosts2024, assets2024) = ZalarisLines(Zalaris2024);
        var (contractCosts2025, assets2025) = ZalarisLines(Zalaris2025);
        List<FinancialFact> facts =
        [
            contractCosts2024.Year(2024, 49.581m),
            assets2024[0].Year(2024, 32.272m),
            assets2024[1].Year(2024, 5.045m),
            assets2024[2].Year(2024, 25.741m),
            contractCosts2024.Year(2023, 33.765m),
            assets2024[0].Year(2023, 31.068m),
            assets2024[1].Year(2023, 4.269m),
            assets2024[2].Year(2023, 23.002m),
            assets2025[0].Year(2025, 33.18m),
            assets2025[1].Year(2025, 4.356m),
            assets2025[2].Year(2025, 32.744m),
            assets2025[0].Year(2024, 32.272m),
            assets2025[1].Year(2024, 5.045m),
            assets2025[2].Year(2024, 25.741m),
        ];
        if (restatedContractCosts is { } millions)
            facts.Add(contractCosts2025.Year(2024, millions, Constructed));
        return [.. facts.Select(Kroner)];
    }

    private static IEnumerable<ReportedDepreciationParts.Line> ZalarisAnchors(bool restated)
    {
        foreach (var report in new[] { Zalaris2024, Zalaris2025 })
        {
            var (contractCosts, assets) = ZalarisLines(report);
            if (report == Zalaris2024 || restated)
                yield return contractCosts.Anchors;
            foreach (var line in assets)
                yield return line.Anchors;
        }
    }

    [Fact]
    public void Sums_ZalarisYearRestatedWithoutItsContractCosts_LeavesTheOlderYearEmpty()
    {
        var sums = Sums(ZalarisAnchors(restated: false), ZalarisFacts(restatedContractCosts: null));

        sums.Select(sum => (sum.FiscalYear, sum.Value))
            .Should()
            .BeEquivalentTo([(2025, 70_280_000m), (2024, 63_058_000m)]);
    }

    // The year left empty is reported, so a calculation sum never fills it on the old basis either.
    [Fact]
    public void SumsAndRestated_ZalarisYearRestatedWithoutItsContractCosts_ReportsTheOlderYear()
    {
        var (_, restated) = ReportedDepreciationParts.SumsAndRestated(
            [.. ZalarisAnchors(restated: false)],
            [.. ZalarisFacts(restatedContractCosts: null)],
            [],
            [],
            ReportedDepreciationParts.Statement.None
        );

        restated
            .Should()
            .BeEquivalentTo([
                (ZalarisIssuer, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), "NOK"),
            ]);
    }

    // Made up: the FY2025 report restating FY2024 with the same lines keeps FY2023 on that basis.
    [Fact]
    public void Sums_ZalarisYearRestatedWithTheSameLines_KeepsTheOlderYear()
    {
        var sums = Sums(
            ZalarisAnchors(restated: true),
            ZalarisFacts(restatedContractCosts: 49.581m)
        );

        sums.Select(sum => (sum.FiscalYear, sum.Value))
            .Should()
            .BeEquivalentTo([(2025, 70_280_000m), (2024, 112_639_000m), (2023, 92_104_000m)]);
    }

    private static readonly Report Oxford2024 = new(
        Guid.NewGuid(),
        new Guid("883b0418-590b-45f1-9cd9-aed7486706f6"),
        "213800J364EZD6UCE231-20240331-GB",
        "2024-07-04"
    );

    private static readonly CompanyLine[] OxfordLines =
    [
        new(
            Oxford2024,
            new Guid("9ebe4c6f-b669-4b5b-b1c2-a63eb15633c6"),
            "oxfordinstrumentplc:AdjustmentsForDepreciationOfPropertyPlantAndEquipment Adjustments for depreciation of property, plant and equipment",
            [Depreciation]
        ),
        new(
            Oxford2024,
            new Guid("046ef741-81eb-4790-8b8a-5ca5598392ae"),
            "oxfordinstrumentplc:AdjustmentsForAmortisationOfRightOfUseAssets Adjustments for amoritisation of right-of-use assets",
            ["AdjustmentsForAmortisationExpense"]
        ),
        new(
            Oxford2024,
            new Guid("b760a9f2-9314-4d4a-8191-f8a7c9c3ef6c"),
            "oxfordinstrumentplc:AdjustmentsForAmortisationOfIntangibles Adjustments for amortisation of intangibles",
            ["AdjustmentsForAmortisationExpense"]
        ),
        new(
            Oxford2024,
            new Guid("191e27d0-f958-4737-888a-8208ad6e8225"),
            "oxfordinstrumentplc:AdjustmentsForImpairmentOfCapitalisedDevelopmentCosts Adjustments for impairment of capitalised development costs",
            [Impairment]
        ),
    ];

    // A fiscal year to March, in millions of pounds.
    private static FinancialFact OxfordYear(CompanyLine line, int endYear, decimal millions)
    {
        var fact = line.Year(endYear, millions);
        fact.PeriodStart = new DateOnly(endYear - 1, 4, 1);
        fact.PeriodEnd = new DateOnly(endYear, 3, 31);
        fact.Unit = "GBP";
        return fact;
    }

    // Oxford Instruments' FY2024 report dates its comparatives April 2021 to March 2022, but they hold the year to
    // March 2023: 4.8M of plant depreciation, as its FY2023 report states for that year.
    [Fact]
    public void Sums_OxfordComparativesDatedTwoYearsBack_SumOnlyTheReportsOwnYear()
    {
        var sums = Sums(
            OxfordLines.Select(line => line.Anchors),
            [
                OxfordYear(OxfordLines[0], 2024, 5.3m),
                OxfordYear(OxfordLines[1], 2024, 5m),
                OxfordYear(OxfordLines[2], 2024, 9.8m),
                OxfordYear(OxfordLines[3], 2024, 0m),
                OxfordYear(OxfordLines[0], 2022, 4.8m),
                OxfordYear(OxfordLines[1], 2022, 4.6m),
                OxfordYear(OxfordLines[2], 2022, 10.7m),
                OxfordYear(OxfordLines[3], 2022, 0.8m),
            ]
        );

        sums.Select(sum => (sum.PeriodEnd, sum.Value))
            .Should()
            .Equal((new DateOnly(2024, 3, 31), 20_100_000m));
    }

    // Made up: a report that states two quarters in a row misdates neither.
    [Fact]
    public void Sums_ConsecutiveQuartersOfOneReport_SumsBoth()
    {
        var (_, assets) = ZalarisLines(Zalaris2025);
        FinancialFact Quarter(CompanyLine line, int lastMonth, decimal millions)
        {
            var fact = Kroner(line.Year(2025, millions, Constructed));
            fact.PeriodStart = new DateOnly(2025, lastMonth - 2, 1);
            fact.PeriodEnd = new DateOnly(2025, lastMonth, 1).AddMonths(1).AddDays(-1);
            return fact;
        }

        var sums = Sums(
            assets.Select(line => line.Anchors),
            [
                Quarter(assets[0], 3, 8m),
                Quarter(assets[1], 3, 1m),
                Quarter(assets[2], 3, 8.3m),
                Quarter(assets[0], 6, 8.5m),
                Quarter(assets[1], 6, 1.1m),
                Quarter(assets[2], 6, 8.2m),
            ]
        );

        (DateOnly, decimal)[] expected =
        [
            (new DateOnly(2025, 3, 31), 17_300_000m),
            (new DateOnly(2025, 6, 30), 17_800_000m),
        ];
        sums.Select(sum => (sum.PeriodEnd, sum.Value)).Should().BeEquivalentTo(expected);
    }

    private static readonly Guid HowdenIssuer = Guid.NewGuid();

    private static readonly Report Howden2025 = new(
        HowdenIssuer,
        new Guid("ca6c5e24-30dc-4242-87f0-ee37e10bb109"),
        "213800KC1LJOJTY3JP45-20251227-GB",
        "2026-03-18"
    );

    // The same FY2025 report stored a second time the same day, without anchors, under an accession that sorts after
    // the first.
    private static readonly Report Howden2025Copy = new(
        HowdenIssuer,
        new Guid("2fe5022f-ca8e-48f7-9ac4-a0dde11a54eb"),
        "940e548a4e9b42fca95ca3ad1594c66e",
        "2026-03-18"
    );

    // Made up: the next year's report, stored without anchors.
    private static readonly Report Howden2026 = new(
        HowdenIssuer,
        Guid.NewGuid(),
        Constructed,
        "2027-03-17"
    );

    private static readonly CompanyLine[] HowdenLines =
    [
        new(
            Howden2025,
            new Guid("70139cfa-7353-45b7-85ec-0b7a950e97d8"),
            "howdenjoinerygroup:AdjustmentsForDepreciationAmortisationAndImpairmentOfOwnedAssets Adjustments for depreciation, amortisation and impairment of owned assets",
            [Plain]
        ),
        new(
            Howden2025,
            new Guid("1c326248-4dfc-4290-a38a-e7728f701314"),
            "howdenjoinerygroup:AdjustmentsForDepreciationImpairmentAndLossOnTerminationOfLeasedAssets Adjustments for depreciation, impairment and loss on termination of leased assets",
            [Plain]
        ),
    ];

    // Howden's fiscal year ends on the last Saturday of December, in millions of pounds.
    private static FinancialFact HowdenYear(
        Report report,
        CompanyLine line,
        int year,
        decimal millions
    )
    {
        static DateOnly YearEnd(int year)
        {
            var end = new DateOnly(year, 12, 31);
            while (end.DayOfWeek != DayOfWeek.Saturday)
                end = end.AddDays(-1);
            return end;
        }

        var fact = Fact(report, line.ConceptId, year, millions);
        fact.PeriodStart = YearEnd(year - 1).AddDays(1);
        fact.PeriodEnd = YearEnd(year);
        fact.Unit = "GBP";
        return fact;
    }

    // The FY2025 report: owned assets 57.1M in FY2024 and 68.6M in FY2025, leased assets 97M and 102.2M.
    private static FinancialFact[] HowdenFacts(Report report, decimal leased2025 = 102.2m) =>
        [
            HowdenYear(report, HowdenLines[0], 2024, 57.1m),
            HowdenYear(report, HowdenLines[1], 2024, 97m),
            HowdenYear(report, HowdenLines[0], 2025, 68.6m),
            HowdenYear(report, HowdenLines[1], 2025, leased2025),
        ];

    [Fact]
    public void Sums_HowdenReportStoredTwice_SumsThroughTheCopyWithAnchors()
    {
        var sums = Sums(
            HowdenLines.Select(line => line.Anchors),
            [.. HowdenFacts(Howden2025), .. HowdenFacts(Howden2025Copy)]
        );

        sums.Select(sum => (sum.PeriodEnd, sum.Value, sum.AccessionNumber))
            .Should()
            .BeEquivalentTo([
                (new DateOnly(2025, 12, 27), 170_800_000m, Howden2025.Accession),
                (new DateOnly(2024, 12, 28), 154_100_000m, Howden2025.Accession),
            ]);
    }

    // Made up: a second copy that states another figure is not the same report.
    [Fact]
    public void Sums_SecondCopyStatingAnotherFigure_GivesNone()
    {
        var sums = Sums(
            HowdenLines.Select(line => line.Anchors),
            [.. HowdenFacts(Howden2025), .. HowdenFacts(Howden2025Copy, leased2025: 102.3m)]
        );

        sums.Should().BeEmpty();
    }

    // Made up: the FY2026 report restates FY2025 with the same figures, but stores no anchors to show which of its
    // lines are parts now.
    [Fact]
    public void Sums_LaterReportWithoutAnchorsRestatingTheYear_LeavesThatYearEmpty()
    {
        var sums = Sums(
            HowdenLines.Select(line => line.Anchors),
            [
                .. HowdenFacts(Howden2025),
                HowdenYear(Howden2026, HowdenLines[0], 2025, 68.6m),
                HowdenYear(Howden2026, HowdenLines[1], 2025, 102.2m),
                HowdenYear(Howden2026, HowdenLines[0], 2026, 70m),
                HowdenYear(Howden2026, HowdenLines[1], 2026, 105m),
            ]
        );

        sums.Select(sum => (sum.PeriodEnd, sum.Value))
            .Should()
            .Equal((new DateOnly(2024, 12, 28), 154_100_000m));
    }

    [Fact]
    public void Sums_SafranLineBundlingProvisions_GivesNone()
    {
        var sums = Sums([SafranBundle.Anchors], [SafranBundle.Year(2025, 1_818m)]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_PartsBesideALineWiderThanTheCharge_GivesNone()
    {
        var depreciation = new CompanyLine(Safran, Guid.NewGuid(), "Depreciation", [Plain]);
        var amortisation = new CompanyLine(Safran, Guid.NewGuid(), "Amortisation", [Plain]);

        var sums = Sums(
            [SafranBundle.Anchors, depreciation.Anchors, amortisation.Anchors],
            [
                SafranBundle.Year(2025, 1_818m),
                depreciation.Year(2025, 900m, Constructed),
                amortisation.Year(2025, 700m, Constructed),
            ]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_PartWiderThanAnotherPart_GivesNone()
    {
        var plant = new CompanyLine(Schneider, Guid.NewGuid(), "Plant", [Plain], [Depreciation]);
        var rightOfUse = new CompanyLine(Schneider, Guid.NewGuid(), "Right of use", [Depreciation]);

        var sums = Sums(
            [plant.Anchors, rightOfUse.Anchors],
            [plant.Year(2025, 871m, Constructed), rightOfUse.Year(2025, 373m, Constructed)]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_BicoTotalBesideItsDiscontinuedPart_GivesNone()
    {
        var total = new CompanyLine(
            Bico,
            Guid.NewGuid(),
            "bico:AvskrivningarOchNedskrivningarInkDiscOp Avskrivningar och nedskrivningar inkl disc op",
            [Plain]
        );
        var discontinued = new CompanyLine(
            Bico,
            Guid.NewGuid(),
            "bico:AdjustmentsForDepreciationAndAMortizationExpenseDiscOp AdjustmentsForDepreciationAndAMortizationExpenseDiscOp",
            [Plain]
        );

        var sums = Sums(
            [total.Anchors, discontinued.Anchors],
            [total.Year(2025, 1_271.6m), discontinued.Year(2025, 17.1m)]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_ReportStatingTheCharge_GivesNone()
    {
        var stated = Fact(Schneider, Guid.NewGuid(), 2025, 1_652m, Constructed);

        var sums = Sums(
            SchneiderAnchors,
            SchneiderYear,
            statingFacts: [stated],
            impairmentFacts: [SchneiderImpairment]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_PartsWithImpairmentBesideAStatedImpairment_GiveNone()
    {
        var impairment = Fact(Legrand, Guid.NewGuid(), 2025, 12m, Constructed);

        var sums = Sums(LegrandAnchors, LegrandYear, impairmentFacts: [impairment]);

        sums.Should().BeEmpty();
    }

    // Made up: a receivables write-down beside Legrand's lines is not the impairment they may include.
    [Fact]
    public void Sums_PartsWithImpairmentBesideAReceivablesImpairmentLine_KeepTheSum()
    {
        var receivables = new CompanyLine(
            Legrand,
            Guid.NewGuid(),
            "legrand:AdjustmentsForImpairmentOfTradeReceivables Adjustments for impairment of trade receivables",
            [Impairment]
        );

        var sums = Sums(
            [.. LegrandAnchors, receivables.Anchors],
            [.. LegrandYear, receivables.Year(2025, 12m, Constructed)],
            impairmentFacts: [LegrandImpairment]
        );

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(409_100_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
    }

    // Schneider's report without the 53M on the standard impairment line: its line for associates and joint ventures
    // states no impairment of the assets its parts write down, so the parts may include it.
    [Fact]
    public void Sums_SchneiderPlainLinesBesideOnlyItsAssociatesImpairment_SumsAsIncludingImpairment()
    {
        var sums = Sums(SchneiderAnchors, SchneiderYear);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(1_652_000_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
    }

    // Schneider's FY2025 report states 457M of impairment of intangible assets and goodwill, adds back 53M of
    // impairment apart, and states no line of the expense its parts could add up to: nothing proves the parts leave the
    // rest of the impairment out.
    [Fact]
    public void Sums_SchneiderPartsBesideLessImpairmentThanItStates_GiveNone()
    {
        var impairment = new StatedConcept(
            Schneider,
            "ImpairmentLossRecognisedInProfitOrLossIntangibleAssetsAndGoodwill"
        );

        var sums = Sums(
            SchneiderAnchors,
            SchneiderYear,
            impairmentFacts: [SchneiderImpairment],
            statement: Statement([], [impairment], [impairment.Year(2025, 457m)])
        );

        sums.Should().BeEmpty();
    }

    private static readonly Report Emgs = new(
        Guid.NewGuid(),
        new Guid("44dcebd9-9e64-4bcb-b0cb-1519042a1bec"),
        "5967007LIEEXZXI7OG55-20251231-NO",
        "2026-10-21",
        "USD"
    );

    // EMGS's FY2025 report, in millions of dollars: its cash flow adds back 7.351 in three lines and 3.274 of
    // impairment, while its income statement charges 2.388 of multi-client amortisation, 1.782 of other depreciation
    // and amortisation and 4.092 of impairment, and its lease note 2.355 of right-of-use depreciation. The multi-client
    // add-back (3.206) holds the other 0.818 of impairment, so the parts are not the 6.525 charge.
    [Fact]
    public void Sums_EmgsPartsHoldingImpairmentAddedBackOnlyInPart_GiveNone()
    {
        CompanyLine[] parts =
        [
            new(
                Emgs,
                Guid.NewGuid(),
                "emgs:AdjustmentsForDepreciationRightOfUseAssets Adjustments For Depreciation Right Of Use Assets",
                [Depreciation]
            ),
            new(
                Emgs,
                Guid.NewGuid(),
                "emgs:AdjustmentsForMultiClientAmortisation Adjustments For Multi Client Amortisation",
                ["AdjustmentsForAmortisationExpense"]
            ),
            new(
                Emgs,
                Guid.NewGuid(),
                "emgs:AdjustmentsForOtherDepreciationAndAmortisation Adjustments For Other Depreciation And Amortisation",
                [Plain]
            ),
        ];
        CompanyLine[] expense =
        [
            new(
                Emgs,
                Guid.NewGuid(),
                "emgs:MulticlientAmortisationExpenses Multiclient Amortisation Expenses",
                ["AmortisationExpense"]
            ),
            new(
                Emgs,
                Guid.NewGuid(),
                "emgs:OtherDepreciationAndAmortisation Other Depreciation And Amortisation",
                ["DepreciationAndAmortisationExpense"]
            ),
        ];
        var rightOfUse = new StatedConcept(Emgs, "DepreciationRightofuseAssets");
        var impairment = new StatedConcept(
            Emgs,
            "ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment"
        );

        var sums = Sums(
            parts.Select(line => line.Anchors),
            [parts[0].Year(2025, 2.363m), parts[1].Year(2025, 3.206m), parts[2].Year(2025, 1.782m)],
            impairmentFacts: [Fact(Emgs, Guid.NewGuid(), 2025, 3.274m)],
            statement: Statement(
                expense,
                [rightOfUse, impairment],
                [
                    expense[0].Year(2025, 2.388m),
                    expense[1].Year(2025, 1.782m),
                    rightOfUse.Year(2025, 2.355m),
                    impairment.Year(2025, 4.092m),
                ]
            )
        );

        sums.Should().BeEmpty();
    }

    // Zalaris adds back no impairment apart, but its FY2025 report charges amortisation of intangible assets on a line
    // of its own and depreciation of property, plant and equipment and of right-of-use assets on the IFRS concepts, in
    // the very amounts its parts add back: none includes impairment.
    [Fact]
    public void Sums_ZalarisPartsAddingUpToItsExpenseLines_SumAsPlain()
    {
        var intangibles = new CompanyLine(
            Zalaris2025,
            Guid.NewGuid(),
            "zal:AmortisationIntangibleAssets Amortisation, intangible assets",
            ["AmortisationExpense"]
        );
        var plant = new StatedConcept(Zalaris2025, "DepreciationPropertyPlantAndEquipment");
        var rightOfUse = new StatedConcept(Zalaris2025, "DepreciationRightofuseAssets");
        FinancialFact[] stated =
        [
            intangibles.Year(2025, 33.18m),
            plant.Year(2025, 4.356m),
            rightOfUse.Year(2025, 32.744m),
            intangibles.Year(2024, 32.272m),
            plant.Year(2024, 5.045m),
            rightOfUse.Year(2024, 25.741m),
        ];

        var sums = Sums(
            ZalarisAnchors(restated: false),
            ZalarisFacts(restatedContractCosts: null),
            statement: Statement([intangibles], [plant, rightOfUse], [.. stated.Select(Kroner)])
        );

        sums.Should().OnlyContain(sum => sum.FinancialConceptId == DepreciationTotal.ConceptId);
        sums.Select(sum => (sum.FiscalYear, sum.Value))
            .Should()
            .BeEquivalentTo([(2025, 70_280_000m), (2024, 63_058_000m)]);
    }

    private static readonly Report Brinova = new(
        Guid.NewGuid(),
        new Guid("3c79028f-5d7d-4468-8099-9d214826b194"),
        "5493002JE0BBAIJ06O61-20251231-SE",
        "2026-10-26",
        "SEK"
    );

    // Brinova's FY2025 report, for FY2024: 3.3M and 0.7M of depreciation, and an impairment add-back of 10.1M that
    // covers the 10.1M of impairment it states.
    [Fact]
    public void Sums_BrinovaPartsBesideAnAddBackCoveringItsImpairment_SumAsPlain()
    {
        CompanyLine[] parts =
        [
            new(
                Brinova,
                Guid.NewGuid(),
                "brin:AvskrivningNyttjanderaettstillgang Depreciation of right-of-use assets",
                [Depreciation]
            ),
            new(
                Brinova,
                Guid.NewGuid(),
                "brin:AvskrivningarAvMateriellaAnlaeggningstillgangar Depreciation of property, plant and equipment",
                [Depreciation]
            ),
        ];
        var impairment = new StatedConcept(
            Brinova,
            "ImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss"
        );

        var sums = Sums(
            parts.Select(line => line.Anchors),
            [parts[0].Year(2024, 3.3m), parts[1].Year(2024, 0.7m)],
            impairmentFacts: [Fact(Brinova, Guid.NewGuid(), 2024, 10.1m)],
            statement: Statement([], [impairment], [impairment.Year(2024, 10.1m)])
        );

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(4_000_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
    }

    private static readonly Report Viridien = new(
        Guid.NewGuid(),
        new Guid("742f9fa2-0375-47a5-80a3-6740934ecf0f"),
        "969500FCVQ5SLAAUJV59-20251231-FR",
        "2026-04-07",
        "USD"
    );

    // Viridien's FY2025 report, for FY2024: two lines under the add-back that includes impairment (124.7M and 261.4M)
    // and, under a wider add-back, -16.6M of the charge it capitalises in its surveys, so the parts read 386.1M against
    // a 369.5M charge.
    [Fact]
    public void Sums_ViridienPartsBesideTheChargeItCapitalises_GiveNone()
    {
        CompanyLine[] parts =
        [
            new(
                Viridien,
                Guid.NewGuid(),
                "viridien:AdjustmentForDepreciationAmortizationImpairmentExcludingMulticlientSurveys Adjustment For Depreciation amortization impairment excluding multiclient surveys",
                [WithImpairment]
            ),
            new(
                Viridien,
                Guid.NewGuid(),
                "viridien:AdjustmentForEarthDataSurveysImpairmentAmortization Adjustment For Earth Data surveys impairment amortization",
                [WithImpairment]
            ),
        ];
        var capitalised = new CompanyLine(
            Viridien,
            Guid.NewGuid(),
            "viridien:AdjustmentForDepreciationAmortizationCapitalizedEarthDataSurveys Adjustment For Depreciation amortization capitalized Earth Data surveys",
            ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"]
        );

        var sums = Sums(
            parts.Select(line => line.Anchors),
            [parts[0].Year(2024, 124.7m), parts[1].Year(2024, 261.4m)],
            statement: Statement([capitalised], [], [capitalised.Year(2024, -16.6m)])
        );

        sums.Should().BeEmpty();
    }

    // Made up: Schneider's lines with the plant line renamed. French "dépréciation" is impairment, the English
    // "depreciation" is not.
    [Theory]
    [InlineData(
        "Dotations aux amortissements et dépréciations des immobilisations corporelles",
        true
    )]
    [InlineData("dotations aux amortissements et depreciations des immobilisations", true)]
    [InlineData(
        "Amortizações, depreciações e perdas por imparidade de ativos fixos tangíveis",
        true
    )]
    [InlineData("Amortyzacja i odpisy z tytułu utraty wartości rzeczowych aktywów trwałych", true)]
    [InlineData("Poistot ja arvonalentumiset aineellisista hyödykkeistä", true)]
    [InlineData(
        "Adjustments for depreciation and write down of property, plant and equipment",
        true
    )]
    [InlineData("Adjustments for depreciation of property, plant and equipment", false)]
    public void Sums_PartName_DecidesWhetherTheSumIncludesImpairment(string name, bool inclusive)
    {
        var plant = new CompanyLine(Schneider, SchneiderPlant.ConceptId, name, [Plain]);

        var sums = Sums(
            [plant.Anchors, SchneiderIntangibles.Anchors],
            [plant.Year(2025, 871m), SchneiderIntangibles.Year(2025, 781m)],
            impairmentFacts: [Restated(SchneiderImpairment, 0m)]
        );

        var expected = inclusive
            ? DepreciationTotal.ImpairmentInclusiveSumConceptId
            : DepreciationTotal.ConceptId;
        sums.Should().ContainSingle().Which.FinancialConceptId.Should().Be(expected);
    }

    [Theory]
    [InlineData(Impairment, true)]
    [InlineData(
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment",
        true
    )]
    [InlineData("AdjustmentsForImpairmentLossRecognisedInProfitOrLossGoodwill", true)]
    [InlineData(
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLossInventories",
        false
    )]
    [InlineData(
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLossTradeAndOtherReceivables",
        false
    )]
    [InlineData(
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLossLoansAndAdvances",
        false
    )]
    [InlineData(
        "AdjustmentsForImpairmentLossesReversalOfImpairmentLossesRecognisedInProfitOrLossFinancialAssets",
        false
    )]
    public void IsAssetImpairmentTag_IfrsImpairmentAddBacks(string tag, bool asset)
    {
        ReportedDepreciationParts.IsAssetImpairmentTag(tag).Should().Be(asset);
    }

    [Fact]
    public void Sums_OnePartStatingACharge_GivesNone()
    {
        var sums = Sums(
            LegrandAnchors,
            [LegrandYear[0], .. LegrandYear.Skip(1).Select(fact => Restated(fact, 0m))]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_NegativePart_GivesNone()
    {
        var sums = Sums(LegrandAnchors, [.. LegrandYear[..^1], Restated(LegrandYear[^1], -93.5m)]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_TwoPartsStatingOneAmount_GiveNone()
    {
        var sums = Sums(
            SchneiderAnchors,
            [SchneiderPlant.Year(2025, 871m), SchneiderIntangibles.Year(2025, 871m, Constructed)],
            impairmentFacts: [SchneiderImpairment]
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_DimensionalFacts_AreLeftOut()
    {
        var segments = LegrandYear.Select(fact => Restated(fact, fact.Value / 1_000_000m)).ToList();
        foreach (var fact in segments)
            fact.DimensionsKey = "SegmentsAxis=EuropeMember";

        var sums = Sums(LegrandAnchors, segments);

        sums.Should().BeEmpty();
    }
}
