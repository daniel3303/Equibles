using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class OperatingCashFlowQuarterEvidenceTests
{
    private static readonly DateOnly YearStart = new(2022, 1, 1);
    private static readonly DateOnly March = new(2022, 3, 31);
    private static readonly DateOnly April = new(2022, 4, 1);
    private static readonly DateOnly June = new(2022, 6, 30);
    private static readonly DateOnly MayFiling = new(2022, 5, 2);
    private static readonly DateOnly AugustFiling = new(2022, 8, 2);
    private static readonly DateOnly ComparativeFiling = new(2023, 8, 2);
    private readonly Guid _issuer = Guid.NewGuid();
    private readonly Guid _concept = Guid.NewGuid();

    [Fact]
    public void AppendDerived_ContradictoryContexts_KeepsH1AndWithholdsQ2UntilCorroborated()
    {
        var q1 = Row(YearStart, March, -15_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var q2 = Row(April, June, 44_000m, AugustFiling);
        var comparative = Row(YearStart, June, 44_000m, ComparativeFiling);
        comparative.FiscalYear++;

        Normalize(q1, h1, q2).Should().Equal(q1, h1);
        var current = Normalize(q1, h1, q2, comparative);
        current.Take(3).Should().Equal(q1, h1, comparative);
        var derived = current.Single(f => f.PeriodStart == April);
        (derived.Value, derived.FiscalYear, derived.FiledDate).Should().Be((59_000m, 2022, ComparativeFiling));
        derived.WorkedOutFrom.Should().Equal(comparative, q1);
        q2.Value.Should().Be(44_000m);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("rounded")]
    [InlineData("unit")]
    [InlineData("dimensions")]
    [InlineData("basis")]
    [InlineData("filing")]
    [InlineData("concept")]
    [InlineData("issuer")]
    [InlineData("seam")]
    [InlineData("per share")]
    [InlineData("point")]
    public void AppendDerived_LacksContradictoryEvidence_KeepsReportedContext(string difference)
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var q2 = Row(April, June, 44_000m, AugustFiling);
        switch (difference)
        {
            case "zero": q1.Value = 0m; break;
            case "rounded": q1.Value = 2m; h1.Decimals = q2.Decimals = -3; break;
            case "unit": h1.Unit = "EUR"; break;
            case "dimensions": h1.DimensionsKey = "segment"; break;
            case "basis": h1.Source = FinancialFactSource.ReportedStatement; break;
            case "filing": h1.AccessionNumber = "another-report"; break;
            case "concept": h1.FinancialConceptId = Guid.NewGuid(); break;
            case "issuer": h1.EquityIssuerId = Guid.NewGuid(); break;
            case "seam": q1.PeriodEnd = March.AddDays(-1); break;
            case "per share": q1.Unit = h1.Unit = q2.Unit = "USD/shares"; break;
            case "point": h1.PeriodType = q2.PeriodType = FactPeriodType.Instant; break;
        }

        Normalize(q1, h1, q2).Should().Contain(q2);
    }

    [Fact]
    public void AppendDerived_ChangedCumulativeAndLaterStandalone_KeepsBothSupportedFigures()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var older = Row(April, June, 17_000m, AugustFiling.AddDays(-1));
        var recast = Row(YearStart, June, 31_000m, ComparativeFiling);
        var supported = Row(April, June, 25_000m, ComparativeFiling);
        var proxy = Row(April, June, 27_000m, ComparativeFiling.AddDays(1));
        proxy.Form = DocumentType.Def14A;

        Normalize(q1, h1, echo, older, recast, proxy).Should().Equal(q1, h1, recast);
        Normalize(q1, h1, echo, older, recast, supported, proxy).Should().Equal(q1, h1, recast, supported);
    }

    [Fact]
    public void AppendDerived_FirstQuarterRecastAfterH1Witness_DoesNotMixTheirVintages()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var witness = Row(YearStart, June, 44_000m, AugustFiling);
        var recastQ1 = Row(YearStart, March, 4_000m, MayFiling.AddYears(1));
        var h1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        var q2 = Row(April, June, 44_000m, ComparativeFiling);

        Normalize(q1, witness, recastQ1, h1, q2).Should().Equal(q1, witness, recastQ1, h1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppendDerived_OtherCashFlowScope_CanFillHeldPeriodOnlyWithItsOwnEvidence(bool standalone)
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var otherConcept = Guid.NewGuid();
        var otherQ1 = Row(YearStart, March, 6_000m, ComparativeFiling);
        var otherH1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        otherQ1.FinancialConceptId = otherH1.FinancialConceptId = otherConcept;
        var facts = new List<FinancialFact> { q1, h1, echo, otherQ1, otherH1 };
        if (standalone)
        {
            var otherQ2 = Row(April, June, 38_000m, ComparativeFiling);
            otherQ2.FinancialConceptId = otherConcept;
            facts.Add(otherQ2);
        }

        var normalized = StatementQuarterDerivation.AppendDerived(facts, null, new HashSet<Guid> { _concept, otherConcept });
        decimal[] expected = standalone ? [38_000m] : [];
        normalized.Where(f => f.PeriodStart == April).Select(f => f.Value).Should().Equal(expected);
    }

    [Fact]
    public void AppendDerived_OlderComparative_KeepsItsOwnLabelAndCannotFillTheHeldLabel()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var earlier = Row(April.AddYears(-1), June.AddYears(-1), 18_000m, AugustFiling.AddYears(-1));
        earlier.FiscalYear--;
        var comparative = Row(earlier.PeriodStart, earlier.PeriodEnd, earlier.Value, AugustFiling);

        Normalize(q1, h1, echo, earlier, comparative).Should().Equal(q1, h1, earlier);
    }

    private IReadOnlyList<FinancialFact> Normalize(params FinancialFact[] facts) =>
        StatementQuarterDerivation.AppendDerived(facts, null, new HashSet<Guid> { _concept });

    private FinancialFact Row(DateOnly start, DateOnly end, decimal value, DateOnly filed) => new()
    {
        EquityIssuerId = _issuer,
        FinancialConceptId = _concept,
        FiscalYear = 2022,
        FiscalPeriod = end == March ? SecFiscalPeriod.Q1 : SecFiscalPeriod.Q2,
        PeriodStart = start,
        PeriodEnd = end,
        PeriodType = FactPeriodType.Duration,
        Unit = "USD",
        Value = value,
        Decimals = 0,
        FiledDate = filed,
        Form = DocumentType.TenQ,
        AccessionNumber = filed.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
    };
}
