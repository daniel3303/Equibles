using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Costs of revenue tagged below zero, as filed: Vale's half year 2023 (a 6-K/A that tags what it
/// prints in brackets) and Momentus's year 2021, whose costs were a true credit.
/// </summary>
public class CostSignTests
{
    private static readonly Guid Cost = Guid.NewGuid();
    private static readonly Guid Revenue = Guid.NewGuid();
    private static readonly Guid OtherRevenue = Guid.NewGuid();
    private static readonly Guid GrossProfit = Guid.NewGuid();

    private static readonly Dictionary<Guid, (FactTaxonomy, string)> Evidence = new()
    {
        [Revenue] = (FactTaxonomy.IfrsFull, "Revenue"),
        [OtherRevenue] = (FactTaxonomy.UsGaap, "Revenues"),
        [GrossProfit] = (FactTaxonomy.IfrsFull, "GrossProfit"),
    };

    private static readonly DateOnly Start = new(2023, 1, 1);
    private static readonly DateOnly End = new(2023, 6, 30);

    [Fact]
    public void Read_RevenuePlusTheTaggedCostIsGrossProfit_ReadsAPositiveCost()
    {
        var cost = Fact(Cost, -10_889_000_000m);

        var reading = CostSign.Read(
            [cost],
            [Fact(Revenue, 18_107_000_000m), Fact(GrossProfit, 7_218_000_000m)],
            Evidence
        );

        var read = reading.Facts.Should().ContainSingle().Subject;
        read.Value.Should().Be(10_889_000_000m);
        read.Id.Should().Be(cost.Id);
        reading.Negated.Should().Contain(read);
        reading.Credits.Should().BeEmpty();
        cost.Value.Should().Be(-10_889_000_000m, "the stored fact stays as filed");
    }

    [Fact]
    public void Read_RevenueLessTheTaggedCostIsGrossProfit_KeepsTheCredit()
    {
        var cost = Fact(Cost, -135_000m);

        var reading = CostSign.Read(
            [cost],
            [Fact(Revenue, 330_000m), Fact(GrossProfit, 465_000m)],
            Evidence
        );

        reading.Facts.Should().Equal(cost);
        reading.Credits.Should().Contain(cost);
        reading.Negated.Should().BeEmpty();
    }

    // Afya's year 2021 with a part of its revenue tagged beside the whole: the whole carries the proof.
    [Fact]
    public void Read_APartOfRevenueBesideTheWhole_IsProvenByTheWhole()
    {
        var reading = CostSign.Read(
            [Fact(Cost, -652_300_000m)],
            [
                Fact(OtherRevenue, 1_600_000_000m),
                Fact(Revenue, 1_719_371_000m),
                Fact(GrossProfit, 1_067_071_000m),
            ],
            Evidence
        );

        reading.Facts.Should().ContainSingle().Which.Value.Should().Be(652_300_000m);
    }

    [Theory]
    [InlineData(18_107, null)] // no gross profit
    [InlineData(18_107, 9_999)] // the figures do not add up
    [InlineData(null, 7_218)] // no revenue
    public void Read_NothingInTheFilingProvesTheSign_KeepsTheTaggedFigure(
        int? revenue,
        int? grossProfit
    )
    {
        var cost = Fact(Cost, -10_889m);
        List<FinancialFact> evidence = [];
        if (revenue is { } stated)
            evidence.Add(Fact(Revenue, stated));
        if (grossProfit is { } profit)
            evidence.Add(Fact(GrossProfit, profit));

        var reading = CostSign.Read([cost], evidence, Evidence);

        reading.Facts.Should().Equal(cost);
        reading.Negated.Should().BeEmpty();
        reading.Credits.Should().BeEmpty();
    }

    // Another filing's figures, another currency's or another period's are no evidence.
    [Fact]
    public void Read_EvidenceOfAnotherFilingPeriodOrCurrency_ProvesNothing()
    {
        var cost = Fact(Cost, -10_889m);

        var reading = CostSign.Read(
            [cost],
            [
                Fact(Revenue, 18_107m),
                Fact(GrossProfit, 7_218m, accession: "0000000000-24-000002"),
                Fact(GrossProfit, 7_218m, unit: "BRL"),
                Fact(GrossProfit, 7_218m, start: new DateOnly(2023, 4, 1)),
            ],
            Evidence
        );

        reading.Facts.Should().Equal(cost);
    }

    // One period of a company that prints costs in brackets has no gross profit beside it: read with
    // its minus, a second quarter derived from the two would be far too large.
    [Fact]
    public void Read_AnUncheckedMinusWhereAnotherFilingProvesTheBrackets_Leaves()
    {
        var quarter = Fact(Cost, -5_000m, "0000000000-23-000001", new DateOnly(2023, 3, 31));
        var segment = Fact(Cost, 2_000m, "0000000000-23-000001", new DateOnly(2023, 3, 31));
        segment.DimensionsKey = "srt:ProductOrServiceAxis=x";
        var halfYear = Fact(Cost, -10_889m);
        List<FinancialFact> evidence = [Fact(Revenue, 18_107m), Fact(GrossProfit, 7_218m)];

        var whole = CostSign.Read([quarter, segment, halfYear], evidence, Evidence);
        var onePeriod = CostSign.Read([quarter, segment], evidence, Evidence, [quarter, halfYear]);

        whole.Facts.Should().ContainSingle().Which.Value.Should().Be(10_889m);
        onePeriod.Facts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void Read_RoundRevenueProvingCreditBesideAlternateRevenueProvingCost_KeepsTheTaggedFigure(
        int? decimals
    )
    {
        var cost = Fact(Cost, -50_123m, decimals: decimals);

        var reading = CostSign.Read(
            [cost],
            [
                Fact(Revenue, 1_000_000m, decimals: decimals),
                Fact(OtherRevenue, 1_100_246m, decimals: decimals),
                Fact(GrossProfit, 1_050_123m, decimals: decimals),
            ],
            Evidence
        );

        reading.Facts.Should().Equal(cost);
        reading.Negated.Should().BeEmpty();
        reading.Credits.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 1_050_123, -50_123, true)]
    [InlineData(int.MaxValue, 1_050_123, -50_123, true)]
    [InlineData(0, 949_877, 50_123, false)]
    [InlineData(int.MaxValue, 949_877, 50_123, false)]
    public void Read_ExplicitPrecisionOnRoundRevenue_ProvesCostInsideInferredRounding(
        int decimals,
        int grossProfit,
        int expected,
        bool isCredit
    )
    {
        var cost = Fact(Cost, -50_123m, decimals: decimals);

        var reading = CostSign.Read(
            [cost],
            [
                Fact(Revenue, 1_000_000m, decimals: decimals),
                Fact(GrossProfit, grossProfit, decimals: decimals),
            ],
            Evidence
        );

        var read = reading.Facts.Should().ContainSingle().Subject;
        read.Value.Should().Be(expected);
        reading.Credits.Contains(read).Should().Be(isCredit);
        reading.Negated.Contains(read).Should().Be(!isCredit);
    }

    [Fact]
    public void Read_SupersedingAmendmentRestatesCostWithoutProof_WithholdsThePeriod()
    {
        DateOnly yearStart = new(2023, 1, 1);
        DateOnly yearEnd = new(2023, 12, 31);
        const string originalAccession = "0000000000-24-000001";
        const string amendedAccession = "0000000000-24-000002";
        var originalCost = Fact(
            Cost,
            -4_000_000m,
            originalAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenK,
            filed: new DateOnly(2024, 3, 1)
        );
        var originalSegment = Fact(
            Cost,
            1_500_000m,
            originalAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenK,
            filed: new DateOnly(2024, 3, 1)
        );
        originalSegment.DimensionsKey = "srt:ProductOrServiceAxis=x";
        var amendedCost = Fact(
            Cost,
            -5_000_000m,
            amendedAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenKa,
            filed: new DateOnly(2024, 5, 1)
        );
        List<FinancialFact> evidence =
        [
            Fact(
                Revenue,
                10_000_000m,
                originalAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenK,
                filed: new DateOnly(2024, 3, 1)
            ),
            Fact(
                GrossProfit,
                6_000_000m,
                originalAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenK,
                filed: new DateOnly(2024, 3, 1)
            ),
            Fact(
                Revenue,
                10_000_000m,
                amendedAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenKa,
                filed: new DateOnly(2024, 5, 1)
            ),
        ];

        var reading = CostSign.Read(
            [originalCost, originalSegment, amendedCost],
            evidence,
            Evidence
        );

        reading.Facts.Should().BeEmpty();
        reading.Negated.Should().BeEmpty();
    }

    [Fact]
    public void Read_SupersedingAmendmentProvesCostAfterUncheckedOriginal_ReadsTheAmendment()
    {
        DateOnly yearStart = new(2023, 1, 1);
        DateOnly yearEnd = new(2023, 12, 31);
        const string originalAccession = "0000000000-24-000001";
        const string amendedAccession = "0000000000-24-000002";
        var originalCost = Fact(
            Cost,
            -4_000_000m,
            originalAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenK,
            filed: new DateOnly(2024, 3, 1)
        );
        var amendedCost = Fact(
            Cost,
            -5_000_000m,
            amendedAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenKa,
            filed: new DateOnly(2024, 5, 1)
        );
        List<FinancialFact> evidence =
        [
            Fact(
                Revenue,
                10_000_000m,
                amendedAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenKa,
                filed: new DateOnly(2024, 5, 1)
            ),
            Fact(
                GrossProfit,
                5_000_000m,
                amendedAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenKa,
                filed: new DateOnly(2024, 5, 1)
            ),
        ];

        var reading = CostSign.Read([originalCost, amendedCost], evidence, Evidence);

        var read = reading.Facts.Should().ContainSingle().Subject;
        read.AccessionNumber.Should().Be(amendedAccession);
        read.Value.Should().Be(5_000_000m);
        reading.Negated.Should().ContainSingle().Which.Should().BeSameAs(read);
    }

    [Fact]
    public void Read_LowerRankedFilingWithoutProofAfterProvenAnnualReport_KeepsTheAnnualReport()
    {
        DateOnly yearStart = new(2023, 1, 1);
        DateOnly yearEnd = new(2023, 12, 31);
        const string annualAccession = "0000000000-24-000001";
        const string currentReportAccession = "0000000000-24-000002";
        var annualCost = Fact(
            Cost,
            -4_000_000m,
            annualAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.TenK,
            filed: new DateOnly(2024, 3, 1)
        );
        var currentReportCost = Fact(
            Cost,
            -5_000_000m,
            currentReportAccession,
            yearEnd,
            start: yearStart,
            form: DocumentType.EightK,
            filed: new DateOnly(2024, 5, 1)
        );
        List<FinancialFact> evidence =
        [
            Fact(
                Revenue,
                10_000_000m,
                annualAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenK,
                filed: new DateOnly(2024, 3, 1)
            ),
            Fact(
                GrossProfit,
                6_000_000m,
                annualAccession,
                yearEnd,
                start: yearStart,
                form: DocumentType.TenK,
                filed: new DateOnly(2024, 3, 1)
            ),
        ];

        var reading = CostSign.Read([annualCost, currentReportCost], evidence, Evidence);

        var read = reading.Facts.Should().ContainSingle().Subject;
        read.AccessionNumber.Should().Be(annualAccession);
        read.Value.Should().Be(4_000_000m);
    }

    [Fact]
    public void IncludesNegated_TracesWorkedOutInputsAndPromotedFourthQuartersOnly()
    {
        var q1 = Fact(
            Cost,
            100m,
            "0000000000-23-000001",
            new DateOnly(2023, 3, 31),
            start: new DateOnly(2023, 1, 1),
            period: SecFiscalPeriod.Q1
        );
        var h1 = Fact(
            Cost,
            250m,
            "0000000000-23-000002",
            new DateOnly(2023, 6, 30),
            start: new DateOnly(2023, 1, 1),
            period: SecFiscalPeriod.Q2
        );
        var q3 = Fact(
            Cost,
            -200m,
            "0000000000-23-000003",
            new DateOnly(2023, 9, 30),
            start: new DateOnly(2023, 7, 1),
            period: SecFiscalPeriod.Q3
        );
        var annual = Fact(
            Cost,
            800m,
            "0000000000-24-000004",
            new DateOnly(2023, 12, 31),
            start: new DateOnly(2023, 1, 1),
            period: SecFiscalPeriod.FullYear
        );
        var q4UnderFullYear = Fact(
            Cost,
            -350m,
            "0000000000-24-000004",
            new DateOnly(2023, 12, 31),
            start: new DateOnly(2023, 10, 1),
            period: SecFiscalPeriod.FullYear
        );
        List<FinancialFact> evidence =
        [
            Fact(
                Revenue,
                500m,
                "0000000000-23-000003",
                new DateOnly(2023, 9, 30),
                start: new DateOnly(2023, 7, 1),
                period: SecFiscalPeriod.Q3
            ),
            Fact(
                GrossProfit,
                300m,
                "0000000000-23-000003",
                new DateOnly(2023, 9, 30),
                start: new DateOnly(2023, 7, 1),
                period: SecFiscalPeriod.Q3
            ),
            Fact(
                Revenue,
                900m,
                "0000000000-24-000004",
                new DateOnly(2023, 12, 31),
                start: new DateOnly(2023, 10, 1),
                period: SecFiscalPeriod.FullYear
            ),
            Fact(
                GrossProfit,
                550m,
                "0000000000-24-000004",
                new DateOnly(2023, 12, 31),
                start: new DateOnly(2023, 10, 1),
                period: SecFiscalPeriod.FullYear
            ),
        ];

        var reading = CostSign.Read([q1, h1, q3, annual, q4UnderFullYear], evidence, Evidence);
        var withDerived = StatementQuarterDerivation.AppendDerived(reading.Facts);
        var derivedQ2 = withDerived.Single(fact =>
            fact.FiscalPeriod == SecFiscalPeriod.Q2 && StatementQuarterDerivation.IsDerived(fact)
        );
        var promotedQ4 = ReportedQuarterPromotion
            .PromotedFourthQuartersForYearSlice(reading.Facts)
            .Single();
        var negatedQ3 = reading.Facts.Single(fact => fact.FiscalPeriod == SecFiscalPeriod.Q3);
        var derivedFromNegated = DerivedFourthQuarter
            .Append(
                [q1, derivedQ2, negatedQ3, annual],
                rejectNegative: false,
                stated: [q1, h1, negatedQ3, annual]
            )
            .Single(fact =>
                fact.FiscalPeriod == SecFiscalPeriod.Q4
                && StatementQuarterDerivation.IsDerived(fact)
            );

        derivedFromNegated.Value.Should().Be(350m);
        reading.IncludesNegated(derivedQ2).Should().BeFalse();
        reading.IncludesNegated(promotedQ4).Should().BeTrue();
        reading.IncludesNegated(derivedFromNegated).Should().BeTrue();
    }

    private static FinancialFact Fact(
        Guid concept,
        decimal value,
        string accession = "0001292814-24-003610",
        DateOnly? end = null,
        string unit = "USD",
        DateOnly? start = null,
        int? decimals = null,
        DocumentType form = null,
        DateOnly? filed = null,
        SecFiscalPeriod period = SecFiscalPeriod.Q2
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            FinancialConceptId = concept,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start ?? Start,
            PeriodEnd = end ?? End,
            Value = value,
            Decimals = decimals,
            FiscalYear = 2023,
            FiscalPeriod = period,
            Form = form ?? DocumentType.SixKa,
            FiledDate = filed ?? new DateOnly(2024, 9, 1),
            AccessionNumber = accession,
        };
}
