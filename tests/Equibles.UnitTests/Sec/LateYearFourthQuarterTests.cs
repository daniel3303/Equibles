using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class LateYearFourthQuarterTests
{
    // A year first stated by a report filed long after it, less three quarters. One quarter under another
    // year's label is enough to hold the fourth back; a year stated in time stands with any.
    [Theory]
    [InlineData(600, 2018, 0)]
    [InlineData(600, 2019, 1)]
    [InlineData(400, 2019, 0)]
    public void Withheld_WorkedOutQuarter_OnlyOnALateYearLessAnotherYearsQuarter(
        int yearFiledAfterDays,
        int thirdQuarterLabel,
        int withheld
    )
    {
        List<FinancialFact> shown =
        [
            Fact(2018, SecFiscalPeriod.FullYear, 1, 12, 400m, yearFiledAfterDays),
            Fact(2018, SecFiscalPeriod.Q1, 1, 3, 90m, 40),
            Fact(2018, SecFiscalPeriod.Q2, 4, 6, 95m, 40),
            Fact(2018, SecFiscalPeriod.Q3, 7, 9, 105m, 400, thirdQuarterLabel),
        ];
        var line = DerivedFourthQuarter.Append(shown, rejectNegative: false);

        var held = LateYearFourthQuarter.Withheld(
            line,
            year => FinancialFactSeriesShaper.PickBestFact(year, new Dictionary<Guid, int>())
        );

        line[^1].Value.Should().Be(110m);
        held.Should().HaveCount(withheld);
        held.Should().BeSubsetOf([line[^1]]);
    }

    private static readonly Guid Concept = Guid.NewGuid();

    private static FinancialFact Fact(
        int year,
        SecFiscalPeriod period,
        int firstMonth,
        int lastMonth,
        decimal value,
        int filedAfterDays,
        int? label = null
    )
    {
        var end = new DateOnly(year, lastMonth, DateTime.DaysInMonth(year, lastMonth));
        return new FinancialFact
        {
            FinancialConceptId = Concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, firstMonth, 1),
            PeriodEnd = end,
            Value = value,
            FiscalYear = label ?? year,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = end.AddDays(filedAfterDays),
            AccessionNumber = $"0000000000-19-{firstMonth:000000}",
        };
    }
}
