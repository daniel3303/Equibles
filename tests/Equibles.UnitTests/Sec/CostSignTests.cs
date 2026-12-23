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

    private static FinancialFact Fact(
        Guid concept,
        decimal value,
        string accession = "0001292814-24-003610",
        DateOnly? end = null,
        string unit = "USD",
        DateOnly? start = null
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
            FiscalYear = 2023,
            FiscalPeriod = SecFiscalPeriod.Q2,
            Form = DocumentType.SixKa,
            FiledDate = new DateOnly(2024, 9, 1),
            AccessionNumber = accession,
        };
}
